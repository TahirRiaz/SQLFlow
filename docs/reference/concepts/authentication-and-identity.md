---
id: concept-authentication-and-identity
title: "Authentication and identity: local login, bootstrap tokens, Entra SSO"
type: concept
summary: How the control plane signs users in (local, Entra SSO, bootstrap secret), issues HS256 tokens with scopes, and administers users and roles.
keywords:
  - jwt
  - login
  - bootstrap secret
  - entra
  - sso
  - msal
  - roles
  - scopes
  - throttle
  - device grant
  - session renewal
  - assistant token
  - delegation
  - mcp surface marker
  - destructive operation
related:
  - concept-control-plane
  - guide-deployment
  - concept-external-triggers
sourceRefs:
  - src/SqlFlow.ControlPlane/Api/AuthEndpoints.cs
  - src/SqlFlow.ControlPlane/Api/UserEndpoints.cs
  - src/SqlFlow.ControlPlane/Api/Contracts.cs
  - src/SqlFlow.ControlPlane/Security/TokenIssuer.cs
  - src/SqlFlow.ControlPlane/Security/AssistantDelegation.cs
  - src/SqlFlow.ControlPlane/Security/NodeCredential.cs
  - src/SqlFlow.ControlPlane/Api/AssistantScope.cs
  - src/SqlFlow.ControlPlane/Security/DestructiveOperations.cs
  - src/SqlFlow.ControlPlane/Security/DeviceCodeStore.cs
  - src/SqlFlow.ControlPlane/Api/ChatEndpoints.cs
  - src/SqlFlow.ControlPlane/Api/MeEndpoints.cs
  - src/SqlFlow.ControlPlane/Security/LoginThrottle.cs
  - src/SqlFlow.ControlPlane/Security/EntraTokenValidator.cs
  - src/SqlFlow.ControlPlane/Background/BootstrapProvisioningService.cs
  - src/SqlFlow.ControlPlane/Configuration/ControlPlaneOptions.cs
  - src/SqlFlow.ControlPlane/Program.cs
  - src/SqlFlow.ControlPlane/Hosting/ControlPlaneHost.cs
  - src/SqlFlow.ControlPlane/Security/ScopeAuthorization.cs
  - src/SqlFlow.Catalog/UserStore.cs
  - src/SqlFlow.Catalog/CatalogEntities.cs
  - src/SqlFlow.ControlPlane/Security/ExternalTriggerCredential.cs
  - gui/src/auth/msal.ts
  - gui/src/auth/entraAccess.ts
  - gui/src/bootstrap.tsx
  - gui/src/api/client.ts
  - gui/src/auth/LoginPage.tsx
---

# Authentication and identity

The control plane offers several ways to sign in and issues one predominant kind of credential out of them: an HS256 SQLFlow bearer token. Because every token-minting path converges on the same token format and the same claims, authorization downstream is identical regardless of how the caller authenticated. Three of the paths are the interactive sign-in surfaces mapped under `/api/v1` (src/SqlFlow.ControlPlane/Api/AuthEndpoints.cs):

| Endpoint | Who | Availability |
| --- | --- | --- |
| `POST /api/v1/auth/login` | A local SQLFlow user (username and password held in the catalog); while Entra is on, the break-glass account alone ([Password sign-in is break-glass only with Entra](#password-sign-in-is-break-glass-only-with-entra)) | Always mapped |
| `POST /api/v1/auth/exchange` | Microsoft Entra ID single sign-on (the SPA exchanges an Entra ID token) | Mapped when Entra is enabled (automatic once `AllowedTenantIds` and `ClientId` are set) |
| `POST /api/v1/auth/token` | The break-glass bootstrap secret | Mapped only when `ControlPlane:Jwt:BootstrapSecret` is set |

`GET /api/v1/auth/providers` is anonymous and tells the login page which of these are available. It returns `{ local, bootstrap, entra, localSignIn }`, `localSignIn` saying who signs in with a password (`all`, or `breakGlass`); when Entra is enabled, the `entra` object carries the `clientId` and resolved `authority` (see [More than one tenant](#more-than-one-tenant) for which authority that is) so the login page can configure MSAL without any client-side configuration file. All sign-in responses are sent with `Cache-Control: no-store` and `Pragma: no-cache` so an intermediary can never cache a bearer token.

Two further sign-in surfaces exist for clients that cannot drive an interactive login page:

- **The OAuth 2.0 device-authorization grant (RFC 8628)**, always mapped, is the path for the MCP server and any headless client (src/SqlFlow.ControlPlane/Api/AuthEndpoints.cs). `POST /api/v1/auth/device` mints a device/user code pair and advertises the approval URL; both start and `POST /api/v1/auth/device/token` polling are anonymous, since the opaque `device_code` is the only secret the polling client holds. Approval and denial (`POST /api/v1/auth/device/approve`, `POST /api/v1/auth/device/deny`) run under an authenticated browser session (the `read` scope), so a human binds their own identity to the device. Once approved, the poll mints a normal HS256 token for the approving user, scoped to the granted subset of the device's allowed scopes `read`, `operate`, and `author`: `admin` is deliberately excluded, so a headless client can never obtain account-administration rights this way. The device token inherits the approving session's `auth_time` (src/SqlFlow.ControlPlane/Security/DeviceCodeStore.cs), so the MCP server rolls it at `POST /auth/renew` exactly as the GUI rolls its own session, a few minutes before each token lapses and under the same absolute cap measured from the approver's real sign-in. Approving a device therefore never starts a fresh cap. A device approved by a credential that does not roll itself (a personal access token or the bootstrap token) gets no `auth_time` and lives only as long as its one token.
  A client opens `GET /device`, which goes on to the GUI's `/device` page when the control plane knows the GUI's address
  (`ControlPlane:Notifications:GuiBaseUrl`, else the one origin `ControlPlane:Cors:AllowedOrigins` names). That page sits behind
  the GUI's sign-in, so an account that signs in with Microsoft Entra approves a client as it signs in anywhere, with nothing
  more to register. The page is a device sign-in, not a second login form: one card on the login page's brand field, under
  the product's lockup, showing the client and the product with the link the answer opens or closes, the code in a box per
  character (typed or pasted in any case, with or without its dash), the account the client will act as with a way to use
  another (signing out brings the person back to the same code), and what the client may do. Approving takes a click on a
  code the person compares with the client's. Without a GUI address the control
  plane answers with a page of its own, which takes a local account's password; while password sign-in is break-glass
  only it says so, and shows the control plane's refusal for any other account.
- **Personal access tokens (PATs)** are a distinct, long-lived bearer credential for headless clients (the CLI, the VSCode extension, automation), rather than a short-lived session token. A PAT and an HS256 token share one `Authorization: Bearer` header; a policy scheme (`PersonalAccessTokenDefaults.PolicyScheme`) inspects the presented token and forwards it to the right validator by shape, so authorization downstream sees one authenticated principal type regardless of which credential arrived (src/SqlFlow.ControlPlane/Program.cs:123-140,280). PATs are self-managed: any authenticated user creates, lists, and revokes their own through the `/me` endpoints, with each token's scopes capped server-side to the caller's own and the secret shown exactly once at creation and never retrievable again (src/SqlFlow.ControlPlane/Api/Contracts.cs:103-114). A token lives at most `ControlPlane:Auth:MaxTokenDays` days (default 365): a longer expiry is refused with 400, one asked for with none is given the longest allowed, and only where the setting is 0 may a token never expire (an expiry then stops at 3,650 days). The setting bounds the tokens made from then on; a token made before keeps its expiry, and a token the configuration sets (a node's) is set there. `GET /auth/providers` says it as `maxTokenDays`, so the Access tokens page offers only expiries the control plane accepts, starting at 90 days.

## Tokens, scopes, and roles

`TokenIssuer` (src/SqlFlow.ControlPlane/Security/TokenIssuer.cs) signs tokens with HS256 using `ControlPlane:Jwt:SigningKey`, which must be at least 32 bytes; a shorter or missing key fails startup validation. Every token carries:

- `sub`: the subject (username, or the requested bootstrap subject, default `bootstrap`)
- `jti`: a unique token id
- `scope`: a space-delimited scope list, for example `read operate admin`
- `iss` / `aud`: `ControlPlane:Jwt:Issuer` (default `sqlflow-control-plane`) and `ControlPlane:Jwt:Audience` (default `sqlflow`)

User-backed tokens (local login and Entra exchange) additionally carry `role` (the role name) and `uid` (the catalog user id) so the GUI can shape itself without a second call, plus `auth_time`: when the user actually proved who they are. Bootstrap tokens carry none of these. Expiry is `ControlPlane:Jwt:AccessTokenMinutes` (default 720, valid range 1 to 1440).

## Sessions roll, they do not expire under the user

`AccessTokenMinutes` is one token's life, not the user's. A signed-in GUI trades its token for a fresh one at `POST /auth/renew` before the current one lapses, and again whenever SQLFlow is opened, so the person stays signed in for as long as they keep working while any single issued token (including a leaked one) stays short-lived. Ticking "Keep me signed in on this device" at sign-in puts the session in `localStorage` rather than `sessionStorage`, so it survives a browser restart and can roll on the next visit.

That tick is itself remembered, alongside the subject of the last successful sign-in, under the separate `sqlflow.login` key in `localStorage` (gui/src/auth/loginPrefs.ts). The login page prefills both, and puts the caret on the password when it does. These outlive a sign-out on purpose: a session ending is precisely when someone would otherwise have to retype their own name, and it is what stops the "keep me signed in" choice from silently reverting to unchecked on every visit. No secret is kept there, only the subject and the flag, so the password, the token, and the bootstrap secret remain governed solely by the storage rules above.

`beginSession` records it, from the `subject` the server returned rather than from the typed field, so one line covers local and Entra sign-in alike (the latter types no username at all) and a local sign-in records the account's canonical name rather than whichever casing was typed. Only a renewable (user-backed) session writes a prefill, so the break-glass path leaves no trace, and because `beginSession` only runs once the server has accepted a credential, a failed sign-in never becomes a prefill. Note that the subject deliberately does **not** come from decoding the session token: by the time the login page renders there is no token left to decode, since sign-out, expiry, and a 401 all wipe it, and retaining a dead-but-possibly-still-valid bearer token purely to read a name out of it would be a worse trade than storing the name.

The call is authenticated by the very token it replaces, so there is no second long-lived refresh credential to store or leak. Four things bound it:

- **`auth_time`**: carried unchanged through every roll, so the cap below is measured from the real sign-in and not from the newest token.
- **`ControlPlane:Jwt:SessionMaxDays`** (default 30): past this, renewal is refused and a real sign-in is the only way back.
- **A re-read of the account on every roll**: the new token carries the role the account has now and that role's scopes.
- **`idp_time`**, for a browser's Entra session: one token lifetime past the moment Entra last confirmed the account, the session ends (below).

Between rolls, every request a user-backed token makes (a sign-in session, a device token, an assistant run's token) is
held to its account as it stands, as a personal access token's is (src/SqlFlow.ControlPlane/Security/SessionAccountValidation.cs).
Deactivating or deleting the user, or deleting their role, refuses the token's next request (401 with `The account
behind this session is no longer active.`); changing the role narrows the token at once to the scopes the new role
grants, and a promotion waits for the next roll. A token with no user (the bootstrap token, a worker's or an external
trigger's credential) is taken as issued.

An Entra user's roll may carry a fresh Entra ID token of the same account, `{ "idToken": "..." }`: the control plane validates it as at the exchange, refuses the roll when it does not validate (401 `Invalid identity token`) or belongs to another account (403), and gives the user the role their app roles map to now (see [Roles from Entra app roles](#roles-from-entra-app-roles)). The GUI asks MSAL for one silently before each roll of an Entra session (from the refresh token the tab holds, else from the browser's Microsoft session in a hidden frame); when Microsoft gives none, the roll goes on without it and keeps the role the last sign-in gave. A device token (the MCP server, the CLI) rolls without one, so it holds the role its account's last Entra sign-in or GUI roll gave.

A browser's Entra session ends one token lifetime (`AccessTokenMinutes`) after Entra last confirmed the account, however it rolls. The session token carries that moment as `idp_time` (`TokenIssuer.ConfirmedClaim`): set at the exchange, set again at a roll that brings a fresh ID token, and kept unchanged by a roll without one. A token never runs past `idp_time` plus one lifetime, and a roll without a fresh ID token is refused with 401 `Sign in with Microsoft again` once less than a minute of it is left. So an account blocked or removed in Entra, for which Microsoft gives the GUI no ID token, keeps its browser session at most one token lifetime (12 hours by default), while a roll at which Microsoft gives no ID token for a passing reason (a network blip) still goes on, up to the end of that lifetime. A device token carries no `idp_time`, since its client holds no Microsoft sign-in to ask: it rolls to `SessionMaxDays` as before, and deactivating the account in the product ends it at once, as it does a personal access token.

Renewal is refused outright (403) for any credential with no `auth_time`: a personal access token (which already carries its own lifetime), the break-glass bootstrap token, an assistant run's delegated token (see [Assistant run tokens](#assistant-run-tokens)), and a device token approved by one of those. A device token approved from an interactive session carries that session's `auth_time` and rolls like it.

Every authorization policy is a scope, defined in src/SqlFlow.ControlPlane/Hosting/ControlPlaneHost.cs (`ControlPlanePolicies`, src/SqlFlow.ControlPlane/Security/ScopeAuthorization.cs) and mirrored by the GUI's `hasScope` (gui/src/auth/AuthContext.tsx), which reads the session's own scopes: an action the session's role does not carry is left out of the page rather than offered and refused.

| Policy | Needs | What it covers |
| --- | --- | --- |
| `read` | the `read` scope | Reading the catalog, runs, lineage, search, schedules, nodes, repo sources and everything else the GUI shows, and the caller's own tokens, notifications and chats |
| `operate` | the `operate` scope | Running things and changing what runs: triggering and cancelling runs, managing schedules, syncing a registered repository, compute tasks against a datasource, running a report's query, scaling pools |
| `author` | the `author` scope | Proposing pipelines to a repo source as a pull request |
| `admin` | the `admin` scope | Users and roles, registering, editing and removing repo sources (and deleting a repository), the external triggers, and the estate's settings |
| `trigger-requests` | the `operate` scope, or an external trigger's credential | Making and following trigger requests |
| `node` | the `node` scope | The node protocol under `/api/v1/node` |

The scopes are independent: `operate` does not imply `read`, which is why every built-in role that holds `operate` holds `read` too. A signed-in caller refused for a missing scope gets 403 with the title `Scope required` and a detail naming the scope the route needs and the ones the credential carries (`ScopeDeniedResultHandler`), which the CLI prints.

## Assistant run tokens

The GUI chat assistant's model runs at a third party (Azure AI Foundry, OpenAI, or Anthropic), whose runtime calls the SQLFlow MCP server with whatever bearer the control plane hands it. That bearer is never the user's own session, which could be renewed for up to `SessionMaxDays` or used to mint a never-expiring personal access token. For each question, `POST /api/v1/chat/ask` issues a delegated token instead (`TokenIssuer.IssueAssistantDelegation`; src/SqlFlow.ControlPlane/Security/AssistantDelegation.cs). It carries:

- the caller's `sub`, `role`, and `uid`, and the caller's scopes with `admin` and `node` removed
- `token_use: assistant`, the marker the control plane fences
- no `auth_time`, so `/auth/renew` refuses it
- an expiry of `ControlPlane:Assistant:RunTimeoutSeconds` plus 60 seconds

Cutting `admin` and `node` keeps a delegated token off administration and the fleet, but an operator's run would still carry `operate` and `author`, so the fence is an explicit, default-deny middleware. `AssistantDelegationMiddleware`, registered right after authorization, refuses an assistant run with 403 (`Not available to an assistant run`) on every endpoint that has not opted in with `AllowAssistantRead()` or `AllowAssistantWrite()` metadata. A request is an assistant run when it carries a delegated token, or when the MCP server marked it as the assistant's (`X-SqlFlow-Surface: assistant`, which the server adds to every call of a session opened with `?surface=assistant`), whatever credential it carries: that is how the Slack bot's personal access token is held to the same surface, and the model cannot drop the marker, since the address is the gateway's. The MCP server lists tools by the session's mode, not by who calls, so this fence, not a tool list, is what stops an assistant run from starting work. A new endpoint is therefore closed to the assistant until someone decides otherwise.

- **The read surface** (catalog, runs, lineage, search, schedules, nodes, datasources, insights, dispatch) opts in for safe methods only (GET, HEAD, OPTIONS), so its few writes (repository sync and delete, node pool scaling and restarts) stay closed.
- **The self-service surface** (`/me/tokens`, notification subscriptions, maintenance, chat conversations) does not opt in, apart from `GET /me`, which the MCP server uses to verify a bearer.
- **The only writes open to it** are the ones the assistant's read-only tools make: `POST /datasources/tasks` (every compute operation only reads, and `runQuery` cannot be queued there), `POST /dataops/queries/prepare` and `/dataops/queries/{planId}/run` (a plan is redeemed only after a person saw its SQL), `POST /powerai/questions/{id}/auto-run` (it replays SQL a person already confirmed, checked again against the read-only and column guards) and `POST /powerai/questions/confirm` (it stores the verdict a person gave on an answer and runs nothing).

So a model host holding the token can read what the user may read for one run and nothing else: it cannot renew the token, mint a personal access token, approve a device sign-in, read the user's conversations, trigger or cancel runs, change schedules or repo sources, propose pipelines, or administer users. The MCP server additionally verifies every inbound bearer with `GET /me` before any tool runs.

Roles are catalog rows mapping a name to a scope string. `BootstrapProvisioningService` (src/SqlFlow.ControlPlane/Background/BootstrapProvisioningService.cs) seeds the built-in roles at startup, idempotently and without overwriting operator edits:

| Role | Scopes |
| --- | --- |
| `admin` | `read operate admin author node` |
| `operator` | `read operate author` |
| `viewer` | `read` |

Because `BootstrapProvisioningService` seeds roles without overwriting existing rows, a catalog first provisioned before `author` existed keeps its old scope string; grant `author` to the `operator` / `admin` roles there (a role scope edit) to enable pull-request authoring.

When a session is issued, the user's role row is loaded and its scopes become the token's `scope` claim. If the role row no longer exists, sign-in fails closed with 403 `Role is not provisioned`; a user whose role was deleted never receives a fallback grant.

## AI clients start nothing destructive

A person's own assistant (an editor's agent, a coding assistant) reaches the control plane through the MCP server with
the person's own credential, and keeps what that credential allows, with one exception: it does not start an operation
that destroys or reverses what earlier runs wrote. The MCP server marks every control-plane call it makes with
`X-SqlFlow-Surface`: `assistant` on the assistant surface, and `mcp` on every other call, over stdio (where an editor runs
it) and over HTTP. The value comes from how the session was opened, never from a tool's argument, so the model cannot
drop it. A call carrying either marker, or made with an assistant run's delegated token, is an AI client
(`AssistantScope.IsAiClient`), and the control plane refuses it, with 403 `Not available to an AI client`
(`DestructiveOperations`, src/SqlFlow.ControlPlane/Security/DestructiveOperations.cs):

- a run whose operation is one a registered kind declares destructive (`FlowKindOperation.Destructive`), resolved after
  the kind's default, so a run naming no operation of a kind whose default destroys is refused as one naming it is: a
  single flow's trigger and every member of a node scope
  ([control plane, triggering a run](control-plane.md#triggering-backfilling-and-cancelling-runs));
- any route a module marks as starting a destructive operation (`StartsDestructiveOperation()`), which
  `AssistantDelegationMiddleware` refuses before the endpoint runs.

The refusal says what was refused and that the person starts it in the GUI or with the `sqlflow` CLI, which send no
marker. A schedule is never refused, whoever fires it: what its members run, and with which operation, is its definition,
reviewed where the repository is, and a run-now (`POST /schedules/{id}/run`) decides only when it runs and which batches,
so an AI client fires a schedule that removes records as a person does. `GET /kinds` lists `destructive` beside
each operation, and the MCP server's `list_flow_kinds` passes it on, so a model can tell before it asks.

## Worker credentials the control plane issues

A launcher that starts managed workers on the control plane's own machine (managed workers, [guide-deployment](../guides/deployment.md)) gives each worker a credential from `TokenIssuer.IssueNodeCredential` instead of a personal access token: the `node` scope only, no role, no user, no `auth_time` (so it can never be renewed), valid for the worker's lifetime plus its drain window, marked `token_use: node`, and bound to the worker's name (`node_name`). Its one scope keeps it off every policy but the node protocol's; `NodeCredentialMiddleware` (src/SqlFlow.ControlPlane/Security/NodeCredential.cs), registered after authentication and before authorization, so that its answer says why rather than naming a missing scope, refuses such a credential with 403 (`Not available to a worker's credential`) on every route outside the node protocol (`/api/v1/node`) and when its `X-SqlFlow-Node` header names another node, and the node protocol's endpoint filter refuses it when a request body names another node. It travels only in the started worker's environment, never on a command line, in a log line or in a launch request a platform stores; a worker on another machine takes its node token from its platform's secret store.

Any other token whose scopes are `node` and nothing else is fenced the same way: the fleet's node token (the personal access token `Bootstrap:NodeTokenReference` names, owned by the initial admin and capped to `node`), a node-only token an admin mints, and a bootstrap token that asked for `node` alone. Whatever its owner's role holds, such a token reaches the node protocol under `/api/v1/node` (the autoscaler's `GET /api/v1/node/scale-target` included) and is refused everywhere else with 403 (`Not available to a worker's credential`), saying that a token carrying the node scope alone speaks the node protocol only. It is bound to no node, since one fleet token serves every node, so the node header is not checked for it. A token that carries `node` beside other scopes is a person's or a tool's, and the policies judge it as any other.

## Local login

### Password sign-in is break-glass only with Entra

`ControlPlane:Auth:LocalSignIn` says who signs in with a password: `all` (every local account) or `breakGlass` (the break-glass account alone, the initial admin `ControlPlane:Bootstrap:AdminUsername` names, whose password `AdminPasswordReference` seeds). Unset, it is `breakGlass` while Entra single sign-on is on and `all` otherwise, so a deployment that signs people in with Microsoft needs no setting; any other value fails startup validation (src/SqlFlow.ControlPlane/Configuration/ControlPlaneOptions.cs, `LocalSignInMode`). Under `breakGlass`:

- `POST /auth/login` signs in the break-glass account (its name compared without regard to case). Another local account is refused with 403 `Sign in with Microsoft` once its password is proved, and every refused attempt (401 `Invalid username or password`) carries the same detail, that password sign-in is the administrator's break-glass account only, so a refusal never tells which name is the break-glass account's.
- `GET /auth/providers` answers `localSignIn: "breakGlass"`; the GUI's login page leads with Microsoft's sign-in and keeps the password form behind an expander, **Administrator: break-glass sign-in**.
- `POST /users` and `POST /users/{id}/password` for any account but the break-glass one answer 409 `Password sign-in is break-glass only`: the product creates no other password, and a person has an account from their first Microsoft sign-in. The Users page shows **Create user** disabled, saying why.
- `sqlflow login --username` and the control plane's own device approval page show the refusal and where everyone else signs in.

Everything that signs in as the initial admin keeps working, such as a deployment script or a local development tool that uses the admin's password, and so does the bootstrap secret (`POST /auth/token`), which is not a password sign-in.

### Signing in

`POST /api/v1/auth/login` takes `{ "username": "...", "password": "..." }` and returns a session:

```json
{
  "accessToken": "eyJhbGciOiJIUzI1NiIs...",
  "tokenType": "Bearer",
  "expiresIn": 3600,
  "subject": "ops.lead",
  "role": "admin",
  "scopes": ["read", "operate", "admin"]
}
```

Passwords are hashed with the ASP.NET Identity `PasswordHasher` (PBKDF2). When a login verifies against an older hash format, the hash is transparently upgraded in place (rehash-on-login); a failed rehash is logged and the old, still valid hash remains.

Two defenses protect the endpoint:

- **Timing hardening.** Exactly one password hash is always verified per attempt. When the username does not exist, the account is inactive, or the account is an SSO account with no password, a decoy hash is verified instead, so response time does not reveal whether a username exists. Both outcomes return the same generic 401 `Invalid username or password`.
- **Per-pair throttling.** `LoginThrottle` (src/SqlFlow.ControlPlane/Security/LoginThrottle.cs) tracks consecutive failures per (username, client IP) pair: 5 failures within a 900 second window lock the pair out for 300 seconds, during which login attempts get HTTP 429 `Too many failed sign-in attempts`. A successful sign-in clears the pair's history. The throttle is in-memory per node and complements the global per-IP rate limiter. Behind a reverse proxy, enable `ControlPlane:Proxy` with trusted `KnownNetworks`/`KnownProxies` so the client IP is the real caller rather than the proxy.

## Bootstrap tokens

`POST /api/v1/auth/token` is the break-glass path for a fresh deployment or automation that has no user yet. The endpoint exists only when `ControlPlane:Jwt:BootstrapSecret` is configured (at least 32 UTF-8 bytes, enforced at startup). The caller presents the exact secret, compared in fixed time:

```json
{
  "secret": "the-configured-bootstrap-secret-value",
  "subject": "ci-pipeline",
  "scopes": ["read", "operate"]
}
```

Requested scopes are filtered against the allowed set `read`, `operate`, `author`, `admin`; omitting `scopes` defaults to `["read"]`. If no requested scope is valid, the response is 400 `No valid scope requested` listing the allowed scopes. A wrong secret returns 401 `Invalid bootstrap secret`. The response is `{ accessToken, tokenType, expiresIn }` with no role or uid claim.

## External trigger credentials

A caller outside SQLFlow that syncs a repository and fires its schedules (a GitHub Actions workflow after a merge, or a
system holding a key) is an [external trigger](external-triggers.md), not a user. It exchanges its proof at an anonymous
endpoint, `POST /api/v1/auth/trigger/github` for the OpenID Connect token GitHub mints for a job (checked against GitHub's
published keys and the configured audience, then matched to the trigger that trusts the job's repository, ref, workflow
and environment) or `POST /api/v1/auth/trigger/key` for a key of the form `sqlft_...` (only its hash is stored). Either
answers a token from `TokenIssuer.IssueTriggerCredential`: subject `trigger:<name>`, `token_use: trigger`, the trigger's
id, no scope, no role, no user and no `auth_time` (so `/auth/renew` refuses it), valid for
`ControlPlane:ExternalTriggers:TokenMinutes`. `ExternalTriggerCredentialMiddleware` (src/SqlFlow.ControlPlane/Security/ExternalTriggerCredential.cs),
registered after the worker fence and before authorization, refuses it with 403 (`Not available to an external trigger`) on every endpoint not
opened to it; the trigger request endpoints are, and each reads only the requests the trigger made.

## Microsoft Entra ID single sign-on

Entra single sign-on turns on automatically once `ControlPlane:AzureAd:AllowedTenantIds` (at least one entry) and `ControlPlane:AzureAd:ClientId` are configured: supplying both credentials is the whole switch, with no separate enable flag to remember. (Set `ControlPlane:AzureAd:Enabled` explicitly only to override the default: `true` requires SSO and fails startup if a credential is missing, `false` forces it off even when credentials are present.) Enabling it also makes password sign-in the break-glass account's alone, unless `ControlPlane:Auth:LocalSignIn` is `all` ([Password sign-in is break-glass only with Entra](#password-sign-in-is-break-glass-only-with-entra)). When enabled, the SPA signs the user in against Entra with MSAL (authorization code + PKCE) in the same tab: the page goes to Microsoft's sign-in and Entra answers at the GUI origin, where the login page finishes the sign-in and goes on to the page it was asked for from. When the login form's Username holds an email address, the SPA sends it to Entra as the login hint, so Entra signs that account in without asking which account to use (the form keeps the last sign-in's name, so a returning user signs straight in); without one, Entra asks only when the browser holds more than one Microsoft account. The SPA then posts the resulting ID token to `POST /api/v1/auth/exchange` as `{ "token": "..." }`. The control plane validates the Entra token and issues its own SQLFlow session token, so downstream API calls use one token type regardless of sign-in method.

### Tokens a GUI module asks for on the person's behalf

A module built on the GUI may reach an API of its own with the signed-in person's own rights rather than the control
plane's: a service whose own permissions decide what each person may read, say. The GUI asks Entra for such a token through the same app
registration and the same MSAL instance the sign-in uses (gui/src/auth/entraAccess.ts, gui/src/auth/msal.ts), as the
account the session is signed in as: from the tokens MSAL holds in the tab, else with the refresh token the sign-in left
there, else silently from the browser's Microsoft session in a hidden frame that names the account. When Entra wants the
person in a page of its own (to sign in again, or to consent), the module offers a button that leaves for Microsoft in
the same tab and comes back to the page it left from, with the SQLFlow session untouched: the request's state marks it as
a token's redirect, so the bootstrap holds the answer for the session to finish rather than for the login page.

- The hidden frame loads the GUI's origin (the redirect URI the app registration already names), and that page load
  passes the answer on to the page waiting on it (MSAL's redirect bridge) instead of starting the GUI. So the origin
  must never be served with a header that refuses a frame of its own origin (`X-Frame-Options: DENY`,
  `frame-ancestors 'none'`): `gui/nginx.conf` sends `X-Frame-Options: SAMEORIGIN`, and the Content-Security-Policy the
  GUI's container writes at start (`gui/docker/40-runtime-config.sh`) allows `frame-ancestors 'self'` and the authority
  (`SQLFLOW_ENTRA_AUTHORITY`) as a frame source.
- The app registration must hold the API's delegated permission, with consent (an administrator's, where the tenant
  lets no user consent): Entra issues no token for a scope the registration does not list.
- A page an editor hosts has no Microsoft sign-in of its own, and a session a local account or the bootstrap secret
  began has no account to ask as: a module's ask is refused there, saying so.
- Signing out forgets every account and token MSAL holds in the tab, so the next person signed in there is given none.

The API client carries the token where the module says: a module's request header is read with each call's method and
path, so a header meant for some routes is left off every other call, and a module may answer a refusal of its own
(a problem with its own `type`; the problem's `type` and extension members reach the page on `ApiError`) with headers to
send that call once more with. The second answer stands, whatever it is.

### More than one tenant

`AllowedTenantIds` is a list, not a single value, so an estate can trust users from more than one Entra tenant at once (for example, the app registration's own home tenant plus a customer organization's corporate tenant). Two things have to agree for a foreign tenant to actually work:

- **The app registration itself must be multi-tenant** (`signInAudience: AzureADMultipleOrgs`). With more than one allowed tenant, MSAL authenticates the SPA against the shared `organizations` authority (`ResolveAuthority()`, src/SqlFlow.ControlPlane/Configuration/ControlPlaneOptions.cs), which accepts a sign-in attempt from any Entra work/school tenant; a single-tenant app registration rejects a foreign account at Microsoft's own login page (`AADSTS650059`) before a token is ever issued, regardless of what the control plane is configured to allow.
- **Each additional tenant's own admin must consent to the app once.** Consent is what creates that tenant's own local enterprise-application object; without it, Entra refuses to issue a token for that tenant at all. If the deployment also enforces app-role assignment (see below), that tenant's admin then assigns the role to their own users or groups, entirely within their own directory: this deployment's credentials never reach into a foreign tenant.

The control plane's `AllowedTenantIds` is the actual trust boundary on the backend: a multi-tenant app registration will let *any* consenting tenant obtain a token, but `EntraTokenValidator` only accepts one whose `tid` claim is in this list, so unnamed tenants are rejected token by token even after they've consented to the app.

**Adding a second tenant changes how existing B2B guests sign in, and that is usually the deciding factor.** With exactly one allowed tenant the authority is pinned to it, so an external address (a consultant's `@partner.com`) resolves as a *guest of that tenant*: Entra delegates the password check to their home tenant but issues the token from the pinned one, needing no consent anywhere and no separate credential. Adding a second tenant forces the shared `organizations` authority, and the same address now resolves to the person's *own home tenant*, where this app is unknown; they get an admin-approval wall, and their guest identity no longer applies. So a estate whose external users are guests should stay single-tenant and invite people as guests, which needs no cooperation from any outside directory. Reach for a second tenant only when a whole partner organization should sign in with its own accounts, and accept that each such tenant's admin must consent and assign the app role themselves.

`deploy/bicep/main.bicep` automates this: `provisionEntraApp` (default on) creates the app registration via `entra-app.bicep`, always trusting the deployment's own subscription tenant; `azureAdAdditionalAllowedTenantIds` names further tenants, which automatically flips the registration to multi-tenant and is surfaced back as the `entraForeignTenantReminder` output (the manual consent-then-assign step each named tenant's admin still has to do by hand).

`EntraTokenValidator` (src/SqlFlow.ControlPlane/Security/EntraTokenValidator.cs) reads the token's own `tid` claim first (unvalidated) to pick which allowed tenant to validate against (rejecting outright, before any metadata fetch, if `tid` is not in `AllowedTenantIds`), then pins validation to that tenant specifically:

- **Issuer**: that tenant's own issuer, taken from its OIDC metadata at `{TenantAuthority(tid)}/.well-known/openid-configuration`, so a token asserting any other tenant (even an allowed one, if it lied about `tid`) fails signature/issuer validation against the metadata actually fetched
- **Audience**: `ControlPlane:AzureAd:ClientId`
- **Signature**: that tenant's JWKS, RS256 only, with a single refresh-and-revalidate when the key is unknown (key rollover); a still-unknown key after refresh is an untrusted token. Each allowed tenant gets its own cached metadata manager, refreshed independently.
- **Lifetime**: with 30 seconds of clock skew

Any validation failure returns 401 `Invalid identity token`. An OIDC metadata outage (network failure, misconfigured authority) is logged as an outage and fails closed with the same 401; it never falls back to cached-forever keys or unsigned acceptance.

Users are keyed on the immutable `oid` claim, so a UPN rename never duplicates a user. The sign-in name is taken from `preferred_username`, falling back to `email` then `upn`. First sign-in provisions the user just in time, with the role their app roles map to.

### Roles from Entra app roles

An Entra user's role is decided in Entra, by the app roles assigned to them (or to a group they are in) on the app registration's enterprise application, which the ID token carries in its `roles` claim. `ControlPlane:AzureAd:RoleMapping` maps app role values to roles (src/SqlFlow.ControlPlane/Configuration/ControlPlaneOptions.cs, `AzureAdOptions.RoleFor`):

| App role value | Role |
| --- | --- |
| `SqlFlow.Admin` | `admin` |
| `SqlFlow.Operator` | `operator` |
| `SqlFlow.Viewer` | `viewer` |

The highest mapped role wins (admin, then operator, then viewer), and a user with no mapped app role holds `ControlPlane:AzureAd:DefaultRole` (default `viewer`). Configured entries add to these or remap them (`ControlPlane:AzureAd:RoleMapping:<app role value>`: `admin`, `operator` or `viewer`; anything else fails startup validation). The role is applied at every Entra sign-in and at an Entra session's roll that presents a fresh ID token, so a change in Entra takes effect there, and it is not edited in the product: `POST /users/{id}/role` answers 409 `Role comes from Microsoft Entra ID` for an Entra user. A role change is logged with the app roles behind it. Local accounts keep their roles in the product.

Exchange-specific errors:

| Status | Title | Meaning |
| --- | --- | --- |
| 403 | `Account is deactivated` | The account exists but an administrator deactivated it |
| 409 | `Sign-in name already in use` | A different account already uses this sign-in name; an administrator must resolve it |
| 500 | `Identity is not provisioned` | The role the sign-in maps to does not exist; bootstrap provisioning has not completed |

Because the Entra token already proved who the caller is, these account-state responses are safe to disclose (unlike local login's generic 401).

## User and role administration

The admin surface (src/SqlFlow.ControlPlane/Api/UserEndpoints.cs) requires the `admin` scope:

| Endpoint | Purpose |
| --- | --- |
| `GET /api/v1/users` | Paged list, filterable by `username`, `role`, `provider`, `active` |
| `GET /api/v1/users/{id}` | One user |
| `POST /api/v1/users` | Create a local user (`{ username, password, role, email, displayName }`) |
| `POST /api/v1/users/{id}/role` | Change a local user's role (`{ role }`) |
| `POST /api/v1/users/{id}/activate` | Reactivate |
| `POST /api/v1/users/{id}/deactivate` | Deactivate |
| `POST /api/v1/users/{id}/password` | Reset a local user's password (`{ password }`) |
| `GET /api/v1/roles` | List roles with their scopes |

Rules enforced by the endpoints and the store:

- Local passwords must be at least 12 characters (`UserEndpoints.MinPasswordLength`); shorter ones get 400 `Password too short`. Length is the only composition rule; character-class requirements are deliberately not imposed.
- There is no user delete. Deactivation is the removal, so run history stays attributable.
- The last active admin can never be demoted or deactivated; the attempt gets 409 `Last active admin`, so the catalog cannot be administered into a lockout.
- Setting a password on an SSO account returns 409 `Not a local user`; that credential lives in Entra. Changing an SSO account's role returns 409 `Role comes from Microsoft Entra ID`; its role is the app role Entra assigns it.
- Creating a user with an unknown role returns 400 `Unknown role`; a duplicate username returns 409 `Username already in use`.

SSO users never appear via `POST /users`; they are provisioned by their first sign-in and only governed (profile, active, removal) here.

Every sign-in, refused sign-in and lockout, personal access token created or revoked, device approved or denied, and user change on this surface is kept in the [access audit](access-audit.md), which an admin reads at `GET /api/v1/access-audit`.

## First-run provisioning

`BootstrapProvisioningService` runs at startup and retries with backoff until the catalog database is reachable, so a control plane that starts before its database converges instead of crashing. In order, and all idempotently: it applies pending catalog migrations (unless `ControlPlane:Bootstrap:ApplyMigrations` is false, in which case pending migrations are logged as a warning), seeds the three built-in roles, and creates the initial admin when `ControlPlane:Bootstrap:AdminUsername` and `ControlPlane:Bootstrap:AdminPasswordReference` are configured and the user is absent. The password reference is a secret reference (`${env:...}` or `${keyvault:...}`) resolved through the SqlFlow secret resolver, and it only seeds the first credential; an existing admin's password is never reset by configuration. An admin password shorter than 12 characters or an empty resolved secret aborts admin creation with an error log, and the two bootstrap settings must be set together (startup validation fails otherwise). With no users and no configured admin, a startup warning notes that only the bootstrap secret can access the API.

## Configuration touchpoints

All settings live in the `ControlPlane` configuration section (appsettings or environment variables in the `ControlPlane__Jwt__SigningKey` double-underscore form) and are validated at startup by `ControlPlaneOptions.Validate` (src/SqlFlow.ControlPlane/Configuration/ControlPlaneOptions.cs); a misconfigured deployment never starts serving.

| Setting | Default | Purpose |
| --- | --- | --- |
| `ControlPlane:Jwt:Issuer` | `sqlflow-control-plane` | Token issuer claim |
| `ControlPlane:Jwt:Audience` | `sqlflow` | Token audience claim |
| `ControlPlane:Jwt:SigningKey` | none, required | HS256 key, at least 32 bytes, sourced from a secret |
| `ControlPlane:Jwt:AccessTokenMinutes` | `720` | One token's lifetime, 1 to 1440. Not how long a user stays signed in: the GUI rolls its token at `POST /auth/renew`. It is how long a browser's Entra session outlives the moment Entra last confirmed the account (`idp_time`) |
| `ControlPlane:Jwt:SessionMaxDays` | `30` | Absolute ceiling on a rolling session, measured from the actual sign-in, 1 to 365 |
| `ControlPlane:Jwt:BootstrapSecret` | unset | Enables `POST /auth/token`; at least 32 bytes when set |
| `ControlPlane:AzureAd:Enabled` | unset (auto) | Explicit override. Unset: SSO auto-enables when `AllowedTenantIds` and `ClientId` are both set. `true`: require SSO (startup error if a credential is missing). `false`: force off even with credentials |
| `ControlPlane:AzureAd:AllowedTenantIds` | none | The Entra tenant(s) whose users may sign in (a list; `__0`, `__1`, ... in env-var form). Setting this and `ClientId` auto-enables SSO. More than one entry requires the app registration itself to be multi-tenant |
| `ControlPlane:AzureAd:ClientId` | none | The SPA app registration; the required token audience; setting this and `AllowedTenantIds` auto-enables SSO |
| `ControlPlane:AzureAd:Authority` | `https://login.microsoftonline.com` | The authority host. Override only for sovereign clouds (e.g. `https://login.microsoftonline.us`) |
| `ControlPlane:AzureAd:DefaultRole` | `viewer` | The role of an Entra user none of whose app roles is mapped |
| `ControlPlane:Auth:LocalSignIn` | `breakGlass` with Entra on, `all` otherwise | Who signs in with a password: `all` local accounts, or `breakGlass`, the initial admin alone |
| `ControlPlane:Auth:MaxTokenDays` | `365` | The longest a personal access token lives, in days; `0` lets a token never expire |
| `ControlPlane:AzureAd:RoleMapping:<app role>` | `SqlFlow.Admin` `admin`, `SqlFlow.Operator` `operator`, `SqlFlow.Viewer` `viewer` | Maps an Entra app role value to a role; entries add to the defaults or remap them |
| `ControlPlane:Bootstrap:ApplyMigrations` | `true` | Whether startup applies pending catalog migrations |
| `ControlPlane:Bootstrap:AdminUsername` | unset | Initial admin sign-in name; set with the password reference |
| `ControlPlane:Bootstrap:AdminPasswordReference` | unset | Initial admin password as a `${env:...}` / `${keyvault:...}` reference |
| `ControlPlane:Proxy:Enabled` | `false` | Honor `X-Forwarded-For` from trusted proxies so the throttle keys on real client IPs |

## Example: bootstrap a fresh deployment and create the first users

```bash
# 1. Get a break-glass admin token with the configured bootstrap secret.
curl -s -X POST https://sqlflow.example.com/api/v1/auth/token \
  -H "Content-Type: application/json" \
  -d '{"secret": "'"$SQLFLOW_BOOTSTRAP_SECRET"'", "subject": "setup", "scopes": ["read", "operate", "admin"]}'
# -> { "accessToken": "...", "tokenType": "Bearer", "expiresIn": 3600 }

# 2. Create a local operator (password must be at least 12 characters).
curl -s -X POST https://sqlflow.example.com/api/v1/users \
  -H "Authorization: Bearer $TOKEN" -H "Content-Type: application/json" \
  -d '{"username": "ops.lead", "password": "a-long-strong-passphrase", "role": "operator", "email": null, "displayName": "Ops Lead"}'

# 3. Sign in as that user; the session token carries role and uid claims.
curl -s -X POST https://sqlflow.example.com/api/v1/auth/login \
  -H "Content-Type: application/json" \
  -d '{"username": "ops.lead", "password": "a-long-strong-passphrase"}'
```

The end-to-end behavior of this surface (providers discovery, login success and throttle lockout, Entra exchange with JIT provisioning, the admin API, and role seeding) is exercised in tests/SqlFlow.ControlPlane.Tests/IdentityApiTests.cs and tests/SqlFlow.ControlPlane.Tests/UserStoreTests.cs.

## See also

- [Access audit](./access-audit.md)
- [Control plane](./control-plane.md)
- [Deployment guide](../guides/deployment.md)
