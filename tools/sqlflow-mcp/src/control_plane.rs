//! HTTP client for the SQLFlow control plane (`/api/v1`).
//!
//! Read tools (catalog, lineage, runs, schedules, search, summary) proxy the control plane's authenticated read
//! surface; the trigger/cancel tools use the operate surface. Over stdio, authentication is an OAuth 2.0
//! device-authorization grant (RFC 8628) against the endpoints in `AuthEndpoints.cs`, with a token paste
//! (`set_access_token` / `SQLFLOW_CONTROL_PLANE_TOKEN`) as a fallback, and the resulting interactive session is kept
//! alive by [`ControlPlane::spawn_session_keeper`], which rolls it at `POST /api/v1/auth/renew` on the GUI's own
//! schedule. Over HTTP this process holds no credential at all: every call runs as the bearer on the inbound request.

use crate::config::{self, SharedCredentials, StateStore, TokenCache};
use anyhow::{anyhow, bail, Context, Result};
use serde::Deserialize;
use serde_json::{json, Value};
use std::sync::{Arc, RwLock};
use std::time::Duration;

tokio::task_local! {
    /// The bearer token of the inbound request when the MCP server runs over HTTP. The HTTP dispatch
    /// (`SqlFlowMcp::call_tool`) scopes it around each tool call, so every control-plane request runs as the
    /// connecting caller. It is never set over stdio, and over HTTP it is the only credential there is: the server
    /// loads no token of its own, so a call without it fails rather than falling back to one.
    pub static HTTP_BEARER: String;

    /// The client surface the inbound HTTP request declared through the MCP URL's query
    /// (`?surface=assistant`), scoped by the HTTP dispatch beside `HTTP_BEARER`. While present it is
    /// sent to the control plane as `SURFACE_HEADER` in place of `MCP_SURFACE`, which then holds the call to the
    /// routes opened to assistant runs and a data-operations task the assistant enqueues to the column guards. It
    /// narrows and never widens, so honouring the query is safe without authentication.
    pub static HTTP_SURFACE: String;
}

/// The control-plane request header carrying the client surface (`AssistantScope.HeaderName`).
pub const SURFACE_HEADER: &str = "X-SqlFlow-Surface";

/// The assistant surface's value, in both the MCP URL query and `SURFACE_HEADER`
/// (`AssistantScope.AssistantValue`, `McpOptions.AssistantSurfaceQuery`).
pub const ASSISTANT_SURFACE: &str = "assistant";

/// The `SURFACE_HEADER` value of every other call this server makes: over stdio, and over HTTP in a session that is not
/// the assistant surface (`AssistantScope.McpValue`). The control plane refuses such a call a run or route that destroys
/// or reverses what earlier runs wrote (`DestructiveOperations`), so a model never starts one of its own choosing; a
/// schedule it fires runs as the schedule defines. The person's credential is otherwise unchanged.
pub const MCP_SURFACE: &str = "mcp";

/// The MCP URL query parameter naming the GUI chat conversation an assistant session answers in
/// (`McpOptions.ConversationQueryName`): render_diagram stores what it draws there, for the chat to draw where the
/// answer places it.
pub const CONVERSATION_QUERY: &str = "conversation";

/// Where render_diagram stores a drawing in a chat conversation (`SaveChatDiagram` in the control plane), with the
/// conversation's id in place of `{conversation}`.
pub const CHAT_DIAGRAMS_ROUTE: &str = "/api/v1/chat/conversations/{conversation}/diagrams";

/// Adds the surface header to a control-plane request: the assistant surface when the current tool call is on it, and
/// `MCP_SURFACE` otherwise. Every call a tool makes carries one, and none is taken from a tool's arguments.
fn with_surface(req: reqwest::RequestBuilder) -> reqwest::RequestBuilder {
    let surface = HTTP_SURFACE.try_with(|surface| surface.clone()).unwrap_or_else(|_| MCP_SURFACE.to_string());
    req.header(SURFACE_HEADER, surface)
}

/// The device-authorization response returned by `POST /api/v1/auth/device`.
#[derive(Debug, Clone, Deserialize)]
pub struct DeviceAuth {
    #[serde(rename = "deviceCode")]
    pub device_code: String,
    #[serde(rename = "userCode")]
    pub user_code: String,
    #[serde(rename = "verificationUri")]
    pub verification_uri: String,
    #[serde(rename = "verificationUriComplete")]
    pub verification_uri_complete: Option<String>,
    #[serde(rename = "expiresIn")]
    pub expires_in: i64,
    #[serde(default = "default_interval")]
    pub interval: i64,
}

fn default_interval() -> i64 {
    5
}

/// Outcome of one device-token poll.
pub enum PollOutcome {
    Approved(TokenCache),
    Pending,
    SlowDown,
    Denied,
    Expired,
}

/// Outcome of asking the control plane who the stored credential authenticates as.
pub enum WhoAmI {
    Authenticated {
        subject: String,
        role: Option<String>,
        scopes: Vec<String>,
    },
    Unauthenticated,
}

/// `GET /api/v1/me`: the caller's own identity, the cheapest authoritative "whoami" the control plane offers.
#[derive(Deserialize)]
struct IdentityResponse {
    subject: String,
    role: Option<String>,
    #[serde(default)]
    scopes: Vec<String>,
}

#[derive(Deserialize)]
struct TokenResponse {
    access_token: String,
    #[serde(default)]
    scope: String,
    #[serde(default)]
    expires_in: Option<i64>,
}

#[derive(Deserialize)]
struct ErrorResponse {
    error: String,
}

/// The `POST /api/v1/auth/renew` response: the control plane's `SessionResponse`, camelCase on the wire.
#[derive(Deserialize)]
struct RenewedSession {
    #[serde(rename = "accessToken")]
    access_token: String,
    #[serde(rename = "expiresIn")]
    expires_in: i64,
    #[serde(default)]
    scopes: Vec<String>,
}

/// What one pass of [`ControlPlane::renew_if_due`] did.
pub enum RenewOutcome {
    /// Nothing to do: no renewable session, or it is not yet inside the renewal lead.
    NotDue,
    /// The session was rolled onto a fresh token.
    Renewed,
    /// Another process sharing the token file had already rolled the session; its newer token was adopted.
    AdoptedNewer,
    /// The control plane refused to renew (the absolute session cap was reached, or the account was deactivated or
    /// removed). The session was cleared and needs a fresh sign-in; carries the control plane's reason.
    Ended(String),
    /// The control plane says this credential does not renew. It is kept and used until it expires.
    NotRenewable,
    /// The renewal could not complete (network, a server error). The token in hand still works until it expires, so
    /// the next pass retries.
    Failed(anyhow::Error),
}

/// How often the background session keeper checks whether the stored session needs rolling. Matches the GUI's
/// `RENEW_RETRY_MS`: a failed renewal is retried several times inside the renewal lead, and because each pass reads
/// the wall clock afresh, a laptop waking from sleep catches up on its next tick instead of trusting a stale timer.
const SESSION_KEEPER_TICK: Duration = Duration::from_secs(60);

/// How one server names itself to the control plane, and where it keeps its sign-in: the program's
/// name and version (the user agent and the device grant's client id) and its state files. SQLFlow's own server is the default; a host that composes the
/// server under a name of its own passes its own.
#[derive(Debug, Clone)]
pub struct ClientIdentity {
    name: String,
    version: String,
    state: StateStore,
}

impl ClientIdentity {
    pub fn new(name: &str, version: &str, state: StateStore) -> Self {
        ClientIdentity {
            name: name.to_string(),
            version: version.to_string(),
            state,
        }
    }

    /// The program's name, for example `sqlflow-mcp`.
    pub fn name(&self) -> &str {
        &self.name
    }

    pub fn version(&self) -> &str {
        &self.version
    }

    /// Where this program keeps its control-plane URL and its token.
    pub fn state(&self) -> &StateStore {
        &self.state
    }
}

impl Default for ClientIdentity {
    fn default() -> Self {
        ClientIdentity::new("sqlflow-mcp", env!("CARGO_PKG_VERSION"), StateStore::default())
    }
}

pub struct ControlPlane {
    http: reqwest::Client,
    identity: ClientIdentity,
    base_url: RwLock<String>,
    token: RwLock<Option<TokenCache>>,
    /// The device code of an in-flight `login`, so `check_auth_status` can poll without the caller re-supplying it.
    pending_device_code: RwLock<Option<String>>,
    /// Whether this process may hold and present a credential of its own (stdio). False over HTTP, where the only
    /// credential is the one on each inbound request, so a missing bearer can never fall back to a stored one.
    ambient_credentials: bool,
    /// Why the stored session ended, when the control plane refused to renew it, so the next status check or tool
    /// call can say so instead of a bare "not authenticated".
    session_ended: RwLock<Option<String>>,
    /// Single-flights session renewal, so concurrent requests entering the renewal lead roll the session once.
    renew_lock: tokio::sync::Mutex<()>,
    /// The file a sign-in is shared through, with every other client of this control plane. None over HTTP, and for a
    /// process given its credential in the environment, which is that credential whatever anyone else signs in with.
    shared: Option<SharedCredentials>,
    /// When the shared file was last read, so it is read again only once another client has written it.
    shared_seen: RwLock<Option<std::time::SystemTime>>,
    /// When this server last read its config, so a control plane another server of the same prefix names is followed:
    /// one person's servers of one product reach one control plane, as they hold one sign-in.
    config_seen: RwLock<Option<std::time::SystemTime>>,
}

impl ControlPlane {
    /// Build the client from the identity's persisted config (overridden by `SQLFLOW_CONTROL_PLANE_URL`). With
    /// `ambient_credentials` (stdio) the persisted token is loaded too, overridden by a live
    /// `SQLFLOW_CONTROL_PLANE_TOKEN`; without it (HTTP) no token is loaded from anywhere.
    pub fn from_env(identity: &ClientIdentity, ambient_credentials: bool) -> Self {
        let cfg = identity.state.load_config();
        let shared = if ambient_credentials { SharedCredentials::located() } else { None };
        let base_url = std::env::var("SQLFLOW_CONTROL_PLANE_URL")
            .ok()
            .or(cfg.control_plane_url)
            .or_else(|| shared.as_ref().and_then(SharedCredentials::current_url))
            .or_else(|| shared.as_ref().and_then(SharedCredentials::only_url))
            .unwrap_or_else(|| config::DEFAULT_URL.to_string());
        let from_environment = ambient_credentials && std::env::var("SQLFLOW_CONTROL_PLANE_TOKEN").is_ok();
        let token = if ambient_credentials {
            std::env::var("SQLFLOW_CONTROL_PLANE_TOKEN")
                .ok()
                .map(|t| TokenCache {
                    // A session JWT states its own lifetime; read it rather than assuming the credential never
                    // lapses. Never renewed: the environment cannot be rewritten, and persisting a rolled copy would
                    // overwrite whatever sign-in the token file holds.
                    expires_at: config::jwt_expiry(&t),
                    access_token: t,
                    scope: "read operate author".to_string(),
                    renews: false,
                })
                // A lapsed environment credential must not shadow the stored one, or every restart would send the
                // user back to the sign-in they just completed, with no way out but editing the environment.
                .filter(|t| !t.is_expired(config::EXPIRY_FLOOR_SECS))
                .or_else(|| shared.as_ref().and_then(|file| file.load(&base_url)))
                .or_else(|| identity.state.load_token())
        } else {
            None
        };
        let mut client = ControlPlane::new(identity, &base_url, token, ambient_credentials);
        client.shared = shared.filter(|_| !from_environment);
        client
    }

    /// The client for the control plane at `base_url`, holding `token` when the caller has one. With
    /// `ambient_credentials` it presents that token itself (stdio); without it every call needs the bearer of the
    /// inbound request (HTTP). Nothing is read from the environment or from disk; [`from_env`](Self::from_env) is
    /// this with both resolved.
    pub fn new(
        identity: &ClientIdentity,
        base_url: &str,
        token: Option<TokenCache>,
        ambient_credentials: bool,
    ) -> Self {
        ControlPlane {
            http: reqwest::Client::builder()
                .user_agent(format!("{}/{}", identity.name, identity.version))
                .build()
                .expect("failed to build HTTP client"),
            identity: identity.clone(),
            base_url: RwLock::new(normalize_base(base_url)),
            token: RwLock::new(token),
            pending_device_code: RwLock::new(None),
            ambient_credentials,
            session_ended: RwLock::new(None),
            renew_lock: tokio::sync::Mutex::new(()),
            shared: None,
            shared_seen: RwLock::new(None),
            config_seen: RwLock::new(identity.state.config_stamp()),
        }
    }

    /// The program this client names itself as.
    pub fn identity(&self) -> &ClientIdentity {
        &self.identity
    }

    pub fn pending_device_code(&self) -> Option<String> {
        self.pending_device_code.read().unwrap().clone()
    }

    pub fn base_url(&self) -> String {
        self.base_url.read().unwrap().clone()
    }

    pub fn set_base_url(&self, url: &str) {
        *self.base_url.write().unwrap() = normalize_base(url);
        let mut cfg = self.identity.state.load_config();
        let another = cfg.control_plane_url.as_deref().map(normalize_base) != Some(self.base_url());
        cfg.control_plane_url = Some(self.base_url());
        let _ = self.identity.state.save_config(&cfg);
        // This server's own write is nothing for it to follow.
        *self.config_seen.write().unwrap() = self.identity.state.config_stamp();
        if another {
            // Naming another control plane names it for the person's command line too, as `sqlflow use` does; naming the
            // one it already has (an editor saying it again as it starts) leaves a `sqlflow use` of theirs alone.
            self.name_current();
        }
        self.retake_shared_credential();
    }

    /// Names this server's control plane the person's current one (`current-control-plane.json`), so a shell or script
    /// reaches it with no `--url`: done when a person signs in here, or names another control plane, never when a session
    /// renews. A server given its credential in the environment, or serving over HTTP, names nothing.
    pub fn name_current(&self) {
        if let Some(shared) = &self.shared {
            if let Err(e) = shared.set_current(&self.base_url()) {
                tracing::warn!("the current control plane could not be named in the shared folder: {e}");
            }
        }
    }

    /// Reads the shared sign-in again for the control plane now named: the one held for it, or none, so a token is
    /// never sent to a control plane other than the one it was given by. A credential the environment gave stays.
    fn retake_shared_credential(&self) {
        if self.shared.is_none() {
            return;
        }
        *self.shared_seen.write().unwrap() = None;
        self.adopt_shared_credential();
    }

    /// Follows a control plane another server of this prefix was given since this one last looked (an editor's,
    /// when its person names another): the address moves, and the sign-in held for it is read on the next adoption.
    /// Only a server that shares the sign-in follows; one given its credential in the environment, or over HTTP, keeps
    /// what it was started with.
    fn follow_shared_config(&self) {
        if self.shared.is_none() {
            return;
        }
        let stamp = self.identity.state.config_stamp();
        if *self.config_seen.read().unwrap() == stamp {
            return;
        }
        *self.config_seen.write().unwrap() = stamp;
        let Some(named) = self.identity.state.load_config().control_plane_url else {
            return;
        };
        let named = normalize_base(&named);
        if named != self.base_url() {
            *self.base_url.write().unwrap() = named;
            *self.shared_seen.write().unwrap() = None;
        }
    }

    pub fn is_authenticated(&self) -> bool {
        self.token
            .read()
            .unwrap()
            .as_ref()
            .map(|t| !t.is_expired(config::EXPIRY_FLOOR_SECS))
            .unwrap_or(false)
    }

    /// Whether a credential is stored at all, regardless of its cached expiry. Used to word `check_auth_status`
    /// accurately when [`whoami`](Self::whoami) reports the control plane rejected it.
    pub fn has_token(&self) -> bool {
        self.token.read().unwrap().is_some()
    }

    /// Why the stored session ended, when the control plane refused to renew it.
    pub fn session_ended_reason(&self) -> Option<String> {
        self.session_ended.read().unwrap().clone()
    }

    pub fn set_token(&self, token: TokenCache) {
        let _ = self.identity.state.save_token(&token);
        if let Some(shared) = &self.shared {
            let _ = shared.save(&self.base_url(), &token);
            *self.shared_seen.write().unwrap() = shared.stamp();
        }
        *self.token.write().unwrap() = Some(token);
        *self.session_ended.write().unwrap() = None;
    }

    pub fn clear_token(&self) {
        let _ = self.identity.state.clear_token();
        if let Some(shared) = &self.shared {
            let _ = shared.clear(&self.base_url());
            *self.shared_seen.write().unwrap() = shared.stamp();
        }
        *self.token.write().unwrap() = None;
        *self.session_ended.write().unwrap() = None;
    }

    /// Takes up what another client did to the shared sign-in: `sqlflow login`, an editor signing in or out, another
    /// server renewing. A cheap no-op until the file changes, so it is safe before every request.
    fn adopt_shared_credential(&self) {
        self.follow_shared_config();
        let Some(shared) = &self.shared else {
            return;
        };
        let stamp = shared.stamp();
        if *self.shared_seen.read().unwrap() == stamp {
            return;
        }
        *self.shared_seen.write().unwrap() = stamp;

        let held = shared.load(&self.base_url());
        let current = self.current_token();
        if held.as_ref().map(|t| &t.access_token) != current.as_ref().map(|t| &t.access_token) {
            let signed_in = held.is_some();
            *self.token.write().unwrap() = held;
            if signed_in {
                *self.session_ended.write().unwrap() = None;
            }
        }
    }

    fn current_token(&self) -> Option<TokenCache> {
        self.token.read().unwrap().clone()
    }

    fn url(&self, path: &str) -> String {
        format!("{}{}", self.base_url(), path)
    }

    // --- Health & auth -----------------------------------------------------

    /// Probe `/health/ready`; returns the raw status line.
    pub async fn check_connectivity(&self) -> Result<String> {
        let resp = self
            .http
            .get(self.url("/health/ready"))
            .send()
            .await
            .context("could not reach the control plane")?;
        Ok(format!("{} ({})", resp.status(), self.base_url()))
    }

    /// Ask the control plane whether the stored credential is actually valid, rather than trusting the locally
    /// cached expiry: a token can be revoked, or the catalog row backing it can disappear (a local-dev database
    /// reset), while the cached `expires_at` is still comfortably in the future. Renews first if the session is due,
    /// then calls `GET /api/v1/me`. A 401 is reported as `Unauthenticated`, never as an error, so a stale credential
    /// surfaces as truthful status rather than a failed request.
    pub async fn whoami(&self) -> Result<WhoAmI> {
        self.adopt_shared_credential();
        if let RenewOutcome::Failed(e) = self.renew_if_due().await {
            tracing::warn!("session renewal before whoami failed; checking the current token: {e:#}");
        }
        let Some(token) = self.current_token() else {
            return Ok(WhoAmI::Unauthenticated);
        };
        let resp = self
            .http
            .get(self.url("/api/v1/me"))
            .bearer_auth(&token.access_token)
            .send()
            .await
            .context("could not reach the control plane")?;
        if resp.status() == reqwest::StatusCode::UNAUTHORIZED {
            return Ok(WhoAmI::Unauthenticated);
        }
        if !resp.status().is_success() {
            let status = resp.status();
            let body = resp.text().await.unwrap_or_default();
            bail!("GET /api/v1/me returned {status}: {body}");
        }
        let identity: IdentityResponse = resp.json().await.context("invalid identity response")?;
        Ok(WhoAmI::Authenticated {
            subject: identity.subject,
            role: identity.role,
            scopes: identity.scopes,
        })
    }

    /// Whether the control plane accepts `token` as a bearer (`GET /api/v1/me`). Used by the HTTP transport to turn
    /// away a request whose bearer is invalid, expired, or revoked before any tool runs. A 401 or 403 is a definite
    /// "no"; anything else that is not a success is an error, since it says nothing about the token.
    pub async fn validate_bearer(&self, token: &str) -> Result<bool> {
        let resp = self
            .http
            .get(self.url("/api/v1/me"))
            .bearer_auth(token)
            .send()
            .await
            .context("could not reach the control plane to verify the bearer")?;
        match resp.status() {
            status if status.is_success() => Ok(true),
            reqwest::StatusCode::UNAUTHORIZED | reqwest::StatusCode::FORBIDDEN => Ok(false),
            other => bail!("GET /api/v1/me returned {other} while verifying a bearer"),
        }
    }

    /// Begin a device-authorization grant.
    pub async fn start_device_auth(&self) -> Result<DeviceAuth> {
        let resp = self
            .http
            .post(self.url("/api/v1/auth/device"))
            .json(&json!({ "clientId": self.identity.name, "scope": "read operate author" }))
            .send()
            .await
            .context("could not start device authorization")?;
        if !resp.status().is_success() {
            let status = resp.status();
            let body = resp.text().await.unwrap_or_default();
            bail!("device authorization failed ({status}): {body}");
        }
        let auth = resp
            .json::<DeviceAuth>()
            .await
            .context("invalid device authorization response")?;
        *self.pending_device_code.write().unwrap() = Some(auth.device_code.clone());
        Ok(auth)
    }

    /// Poll once for the device token. An approved token is stored as is: when the approving browser session was an
    /// interactive one, the token carries its `auth_time` and the session keeper rolls it from then on.
    pub async fn poll_device_token(&self, device_code: &str) -> Result<PollOutcome> {
        let resp = self
            .http
            .post(self.url("/api/v1/auth/device/token"))
            .json(&json!({ "deviceCode": device_code }))
            .send()
            .await
            .context("could not poll for the device token")?;
        if resp.status().is_success() {
            let tok: TokenResponse = resp.json().await.context("invalid token response")?;
            let mut cache = TokenCache::from_bearer(tok.access_token, tok.scope);
            if cache.expires_at.is_none() {
                cache.expires_at = tok
                    .expires_in
                    .map(|s| chrono::Utc::now() + chrono::Duration::seconds(s));
            }
            self.set_token(cache.clone());
            self.name_current();
            *self.pending_device_code.write().unwrap() = None;
            return Ok(PollOutcome::Approved(cache));
        }
        // Non-success: interpret the RFC 8628 error code.
        let err: ErrorResponse = resp.json().await.unwrap_or(ErrorResponse {
            error: "unknown".to_string(),
        });
        Ok(match err.error.as_str() {
            "authorization_pending" => PollOutcome::Pending,
            "slow_down" => PollOutcome::SlowDown,
            "access_denied" => PollOutcome::Denied,
            "expired_token" => PollOutcome::Expired,
            other => bail!("device token error: {other}"),
        })
    }

    // --- Session renewal ---------------------------------------------------

    /// Roll the stored session onto a fresh token if it has entered the renewal lead, exactly as the GUI rolls its
    /// own. Cheap and a no-op when nothing is due (the common case), so it is safe to call before every request.
    /// Single-flighted: a caller that waits on an in-flight renewal re-reads the result instead of renewing again.
    pub async fn renew_if_due(&self) -> RenewOutcome {
        if !self.ambient_credentials {
            return RenewOutcome::NotDue;
        }
        let _guard = self.renew_lock.lock().await;
        let now = chrono::Utc::now();
        let Some(current) = self.current_token() else {
            return RenewOutcome::NotDue;
        };
        if !current.renewal_due(now) {
            return RenewOutcome::NotDue;
        }

        // Another sqlflow-mcp process (a second editor window) shares the token file and may already have rolled the
        // session. Renewing the older token again would work, but adopting the newer one keeps the processes on one
        // token instead of each holding its own.
        if let Some(disk) = self.identity.state.load_token() {
            if disk.renews && disk.access_token != current.access_token && disk.expires_at > current.expires_at {
                let still_due = disk.renewal_due(now);
                *self.token.write().unwrap() = Some(disk);
                if !still_due {
                    return RenewOutcome::AdoptedNewer;
                }
            }
        }
        let Some(current) = self.current_token() else {
            return RenewOutcome::NotDue;
        };

        let resp = match self
            .http
            .post(self.url("/api/v1/auth/renew"))
            .bearer_auth(&current.access_token)
            .send()
            .await
        {
            Ok(resp) => resp,
            Err(e) => {
                return RenewOutcome::Failed(
                    anyhow!(e).context("could not reach the control plane to renew the session"),
                )
            }
        };

        let status = resp.status();
        if status.is_success() {
            return match resp.json::<RenewedSession>().await {
                Ok(session) => {
                    let scope = if session.scopes.is_empty() {
                        current.scope
                    } else {
                        session.scopes.join(" ")
                    };
                    self.set_token(TokenCache {
                        expires_at: Some(chrono::Utc::now() + chrono::Duration::seconds(session.expires_in)),
                        access_token: session.access_token,
                        scope,
                        renews: true,
                    });
                    RenewOutcome::Renewed
                }
                Err(e) => RenewOutcome::Failed(anyhow!(e).context("invalid session renewal response")),
            };
        }

        let body = resp.text().await.unwrap_or_default();
        match status {
            reqwest::StatusCode::UNAUTHORIZED => {
                let reason =
                    problem_detail(&body).unwrap_or_else(|| "the control plane refused to renew the session".to_string());
                self.clear_token();
                *self.session_ended.write().unwrap() = Some(reason.clone());
                RenewOutcome::Ended(reason)
            }
            reqwest::StatusCode::FORBIDDEN => {
                self.set_token(TokenCache { renews: false, ..current });
                RenewOutcome::NotRenewable
            }
            other => RenewOutcome::Failed(anyhow!("session renewal returned {other}: {body}")),
        }
    }

    /// Start the background task that keeps the stored session alive for as long as this process runs: every
    /// [`SESSION_KEEPER_TICK`] it renews the session if it is due and logs what happened. Deliberately detached, not
    /// awaited: it has no end state of its own and lives exactly as long as the stdio server, whose runtime shutdown
    /// cancels it. Requests renew on demand as well, so a tick that fires late never lets a token lapse mid-call.
    pub fn spawn_session_keeper(self: Arc<Self>) {
        tokio::spawn(async move {
            loop {
                match self.renew_if_due().await {
                    RenewOutcome::NotDue => {}
                    RenewOutcome::Renewed => tracing::info!("renewed the stored control-plane session"),
                    RenewOutcome::AdoptedNewer => {
                        tracing::info!("adopted the session another sqlflow-mcp process had already renewed")
                    }
                    RenewOutcome::Ended(reason) => tracing::warn!(
                        "the stored control-plane session ended ({reason}); sign in again with the login tool"
                    ),
                    RenewOutcome::NotRenewable => tracing::warn!(
                        "the control plane does not renew the stored credential; it is used until it expires"
                    ),
                    RenewOutcome::Failed(e) => tracing::warn!(
                        "session renewal failed, retrying in {}s: {e:#}",
                        SESSION_KEEPER_TICK.as_secs()
                    ),
                }
                tokio::time::sleep(SESSION_KEEPER_TICK).await;
            }
        });
    }

    // --- Generic verbs -----------------------------------------------------

    /// The credential for one authenticated request: the inbound HTTP caller's bearer when serving over HTTP (the
    /// only credential there is in that mode), otherwise the stored stdio-mode session, renewed first if it is due.
    async fn acquire_bearer(&self) -> Result<String> {
        if let Ok(token) = HTTP_BEARER.try_with(|t| t.clone()) {
            return Ok(token);
        }
        if !self.ambient_credentials {
            bail!("no bearer on this request: over HTTP every call must carry the caller's own Authorization header");
        }
        self.adopt_shared_credential();
        if let RenewOutcome::Failed(e) = self.renew_if_due().await {
            tracing::warn!("session renewal before a request failed; using the current token: {e:#}");
        }
        let Some(token) = self.current_token() else {
            return Err(match self.session_ended_reason() {
                Some(reason) => anyhow!("the stored session ended ({reason}); run the `login` tool to sign in again"),
                None => anyhow!("not authenticated: run the `login` tool or set an access token"),
            });
        };
        if token.is_expired(0) {
            let when = token.expires_at.map(|e| format!(" at {e}")).unwrap_or_default();
            bail!("the stored credential expired{when}; run the `login` tool to sign in again");
        }
        Ok(token.access_token)
    }

    /// Authenticated `GET` returning parsed JSON.
    pub async fn get(&self, path: &str, query: &[(&str, String)]) -> Result<Value> {
        let bearer = self.acquire_bearer().await?;
        let mut req = with_surface(self.http.get(self.url(path)).bearer_auth(bearer));
        let filtered: Vec<&(&str, String)> = query.iter().filter(|(_, v)| !v.is_empty()).collect();
        if !filtered.is_empty() {
            req = req.query(&filtered);
        }
        let resp = req.send().await.with_context(|| format!("GET {path} failed"))?;
        self.read_json(resp, path).await
    }

    /// Authenticated `POST` returning parsed JSON (empty body → JSON null).
    pub async fn post(&self, path: &str, body: Value) -> Result<Value> {
        let bearer = self.acquire_bearer().await?;
        let resp = with_surface(self.http.post(self.url(path)).bearer_auth(bearer))
            .json(&body)
            .send()
            .await
            .with_context(|| format!("POST {path} failed"))?;
        self.read_json(resp, path).await
    }

    async fn read_json(&self, resp: reqwest::Response, path: &str) -> Result<Value> {
        let status = resp.status();
        if status == reqwest::StatusCode::UNAUTHORIZED {
            bail!("control plane rejected the token (401): the credential is invalid or expired");
        }
        if status == reqwest::StatusCode::FORBIDDEN {
            let body = resp.text().await.unwrap_or_default();
            let detail = problem_detail(&body).unwrap_or_else(|| "this credential is not permitted to use it".to_string());
            bail!("the control plane refused {path} (403): {detail}");
        }
        if !status.is_success() {
            let body = resp.text().await.unwrap_or_default();
            bail!("{path} returned {status}: {body}");
        }
        let text = resp.text().await.unwrap_or_default();
        if text.trim().is_empty() {
            return Ok(Value::Null);
        }
        serde_json::from_str(&text).with_context(|| format!("{path} returned non-JSON body"))
    }
}

/// The human-readable `detail` (or, failing that, `title`) of an RFC 7807 problem-details body, when the body is one.
fn problem_detail(body: &str) -> Option<String> {
    let problem: Value = serde_json::from_str(body).ok()?;
    ["detail", "title"]
        .iter()
        .find_map(|field| problem.get(field)?.as_str().map(str::trim).filter(|s| !s.is_empty()))
        .map(str::to_string)
}

/// Strip a trailing slash so `url()` concatenation is well-formed.
fn normalize_base(url: &str) -> String {
    url.trim_end_matches('/').to_string()
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn a_call_inside_an_assistant_surface_scope_carries_its_marker_and_every_other_call_the_mcp_marker() {
        let client = reqwest::Client::new();
        let inside = HTTP_SURFACE.sync_scope(ASSISTANT_SURFACE.to_string(), || {
            with_surface(client.get("http://127.0.0.1:9/api/v1/pipelines")).build().expect("a request")
        });
        let marked = |request: &reqwest::Request| {
            request.headers().get_all(SURFACE_HEADER).iter().filter_map(|v| v.to_str().ok().map(str::to_string)).collect::<Vec<_>>()
        };
        assert_eq!(marked(&inside), [ASSISTANT_SURFACE]);

        // Outside the assistant surface (over stdio, or an HTTP session that did not open on it) a call is the MCP
        // server's own, which the control plane refuses a destructive operation.
        let outside = with_surface(client.post("http://127.0.0.1:9/api/v1/runs")).build().expect("a request");
        assert_eq!(marked(&outside), [MCP_SURFACE]);
    }

    #[test]
    fn reads_the_reason_a_problem_details_body_gives() {
        let body = r#"{"type":"about:blank","title":"Session has reached its maximum age","status":401,
            "detail":"A session renews for at most 30 days after signing in; sign in again to continue."}"#;
        assert_eq!(
            problem_detail(body).as_deref(),
            Some("A session renews for at most 30 days after signing in; sign in again to continue.")
        );
    }

    #[test]
    fn falls_back_to_the_title_and_ignores_non_problem_bodies() {
        assert_eq!(problem_detail(r#"{"title":"Account is no longer active","detail":"  "}"#).as_deref(),
            Some("Account is no longer active"));
        assert!(problem_detail("").is_none());
        assert!(problem_detail("<html>bad gateway</html>").is_none());
        assert!(problem_detail(r#"{"status":401}"#).is_none());
    }

    #[tokio::test]
    async fn an_http_mode_client_holds_no_credential_and_refuses_a_call_without_a_bearer() {
        let cp = ControlPlane::from_env(&ClientIdentity::default(), false);
        assert!(!cp.has_token());
        let err = cp.get("/api/v1/repos", &[]).await.unwrap_err();
        assert!(err.to_string().contains("no bearer on this request"), "{err:#}");
    }

    /// A client sharing a sign-in through a credential file of its own, with its config in a folder of its own.
    fn sharing(name: &str) -> (ControlPlane, SharedCredentials, StateStore) {
        let folder = std::env::temp_dir().join(format!("sqlflow-mcp-cp-{}-{name}", std::process::id()));
        let _ = std::fs::remove_dir_all(&folder);
        std::fs::create_dir_all(&folder).expect("a scratch folder");
        let state = StateStore::in_folder("probe", folder.clone());
        let identity = ClientIdentity { state: state.clone(), ..ClientIdentity::default() };
        let mut cp = ControlPlane::new(&identity, "http://localhost:8080", None, true);
        cp.shared = Some(SharedCredentials::at(folder.join("credentials.json")));
        (cp, SharedCredentials::at(folder.join("credentials.json")), state)
    }

    fn session(token: &str) -> TokenCache {
        TokenCache { access_token: token.to_string(), scope: "read operate author".to_string(), expires_at: None, renews: true }
    }

    #[test]
    fn naming_a_control_plane_takes_the_sign_in_held_for_it_and_never_another() {
        let (cp, shared, _) = sharing("named");
        shared.save("https://estate.example.com", &session("estate-session")).expect("a credential");
        cp.adopt_shared_credential();
        assert!(!cp.has_token(), "nothing is held for the address the client started with");

        cp.set_base_url("https://estate.example.com/");
        assert_eq!(cp.current_token().map(|t| t.access_token).as_deref(), Some("estate-session"));

        cp.set_base_url("https://elsewhere.example.com");
        assert!(!cp.has_token(), "a token is not taken to a control plane it was not given by");
    }

    #[test]
    fn a_control_plane_another_server_names_is_followed_with_its_sign_in() {
        let (cp, shared, state) = sharing("followed");
        shared.save("https://estate.example.com", &session("estate-session")).expect("a credential");
        // Another server of the same prefix (an editor's, when its person names the control plane) writes the config.
        std::thread::sleep(std::time::Duration::from_millis(20));
        state.save_config(&config::McpConfig { control_plane_url: Some("https://estate.example.com".into()) }).expect("a config");

        cp.adopt_shared_credential();
        assert_eq!(cp.base_url(), "https://estate.example.com");
        assert_eq!(cp.current_token().map(|t| t.access_token).as_deref(), Some("estate-session"));
    }

    #[test]
    fn naming_another_control_plane_names_it_for_the_command_line_and_naming_it_again_does_not() {
        let (cp, shared, state) = sharing("current");
        cp.set_base_url("https://estate.example.com/");
        assert_eq!(shared.current_url().as_deref(), Some("https://estate.example.com"));

        // The person names another with `sqlflow use`; the editor saying its own again as it starts leaves that alone.
        shared.set_current("https://other.example.com").expect("named");
        cp.set_base_url("https://estate.example.com");
        assert_eq!(shared.current_url().as_deref(), Some("https://other.example.com"));

        state.save_config(&config::McpConfig { control_plane_url: Some("https://estate.example.com".into()) }).expect("a config");
        cp.set_base_url("https://third.example.com");
        assert_eq!(shared.current_url().as_deref(), Some("https://third.example.com"));
    }

    #[test]
    fn a_client_given_its_credential_in_the_environment_follows_nothing() {
        let folder = std::env::temp_dir().join(format!("sqlflow-mcp-cp-{}-environment", std::process::id()));
        let _ = std::fs::remove_dir_all(&folder);
        std::fs::create_dir_all(&folder).expect("a scratch folder");
        let state = StateStore::in_folder("probe", folder);
        let identity = ClientIdentity { state: state.clone(), ..ClientIdentity::default() };
        let cp = ControlPlane::new(&identity, "http://localhost:8080", Some(session("from-the-environment")), true);
        std::thread::sleep(std::time::Duration::from_millis(20));
        state.save_config(&config::McpConfig { control_plane_url: Some("https://estate.example.com".into()) }).expect("a config");

        cp.adopt_shared_credential();
        assert_eq!(cp.base_url(), "http://localhost:8080");
        assert_eq!(cp.current_token().map(|t| t.access_token).as_deref(), Some("from-the-environment"));
    }

    #[test]
    fn the_default_identity_is_sqlflows_own() {
        let identity = ClientIdentity::default();
        assert_eq!(identity.name(), "sqlflow-mcp");
        assert_eq!(identity.version(), env!("CARGO_PKG_VERSION"));
        assert_eq!(identity.state, StateStore::default());
    }
}
