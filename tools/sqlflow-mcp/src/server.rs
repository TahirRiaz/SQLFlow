//! The SQLFlow MCP server: tool definitions and dispatch.
//!
//! Two capability tiers, mirroring DeltaForge's design:
//!   * **Offline**: the embedded reference corpus (doc tools) and the
//!     `.flow.yaml` analysis engine (`validate_flow`, key lookup). No network.
//!   * **Online**: a proxy over the control plane's `/api/v1` read surface
//!     (catalog, lineage, runs, schedules, search, summary) plus the operate
//!     surface (trigger/cancel), gated by device-flow authentication.
//!
//! A host composes the server with modules of its own (`crate::module`): their tools are listed
//! beside the ones defined here and called through the same dispatch, and their instructions follow
//! this server's own.

use std::collections::HashMap;
use std::sync::Arc;

use rmcp::handler::server::router::tool::ToolRouter;
use rmcp::handler::server::wrapper::Parameters;
use rmcp::model::{ProtocolVersion, ServerCapabilities, ServerConfig};
use rmcp::{schemars, tool, tool_handler, tool_router, ServerHandler};
use schemars::JsonSchema;
use serde::Deserialize;
use serde_json::{json, Value};

use crate::control_plane::{ControlPlane, PollOutcome, WhoAmI};
use crate::diagram::{self, DiagramFiles};
use crate::docs::{DocMeta, DocsIndex, KeyContext, QueryIntent};
use crate::links::GuiLinks;
use crate::modes::{self, Mode};
use crate::module::{McpContext, ModuleSet, TASK_TEXT_LIMIT};
use crate::sql_format;
use sqlflow_lang::census::Census;

#[derive(Clone)]
pub struct SqlFlowMcp {
    docs: Arc<DocsIndex>,
    cp: Arc<ControlPlane>,
    /// The GUI routes every online result is decorated with, so an answer can hand the reader a way
    /// to open the thing it is about.
    links: GuiLinks,
    /// True when serving over HTTP: every request carries the caller's own bearer
    /// (scoped around dispatch in `call_tool`), so the server-side sign-in tools are
    /// inert, the control-plane URL is operator-fixed, and tools that read files on
    /// the server host are disabled.
    http_mode: bool,
    /// The same control plane, links and transport as one value: what the shared GET-and-render and
    /// the task poll run through, here and in a host module's tools alike.
    ctx: McpContext,
    /// What the host's modules add to dispatch and to the instructions; empty for SQLFlow's own server.
    modules: Arc<ModuleSet>,
    tool_router: ToolRouter<Self>,
    /// The mode the person's last command set in a session that names no mode, relayed by the model with
    /// start_data_mode or end_data_mode and read by the server from the person's message (`crate::modes`): from then on
    /// the session's mode, the one it answers calls in. One cell per session: an HTTP session gets its own from
    /// `for_session`.
    mode: Arc<std::sync::Mutex<Option<Mode>>>,
    /// Whether the host has data mode at all: it does while find_similar_questions, where a data question starts, is
    /// offered. Without it nothing is filtered by mode and the mode tools are not listed.
    has_data_mode: bool,
    /// The mode an editor registered this stdio server in (`--mode`), which every session of it lists and stays in;
    /// none for a server started without one, and always none over HTTP, where the address names the mode.
    registered: Option<Mode>,
    /// Where a stdio server saves the diagrams render_diagram draws, on the person's own machine (`crate::diagram`);
    /// none over HTTP, where a file on the server's host reaches nobody, and none without a home folder.
    diagrams: Option<DiagramFiles>,
}

/// Which tools a session lists, and so which instructions it is given.
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
enum Listing {
    /// Every tool: a session that names no mode, which the person's commands switch (answering calls only in the mode
    /// it is in), or any session of a host without data mode.
    Every,
    /// One mode's tools and no switch, in a session its client opened in that mode from the person's command.
    Named(Mode),
    /// One mode's tools and the setup tools, in a session of a server registered in that mode, which stays in it.
    Registered(Mode),
}

impl Listing {
    /// Whether a session of this listing lists `tool`.
    fn lists(self, tool: &str) -> bool {
        match self {
            Listing::Every => true,
            Listing::Named(mode) => modes::named_lists(mode, tool),
            Listing::Registered(mode) => modes::lists_registered(mode, tool),
        }
    }

    /// The mode the listing is of, when it is of one.
    fn mode(self) -> Option<Mode> {
        match self {
            Listing::Every => None,
            Listing::Named(mode) | Listing::Registered(mode) => Some(mode),
        }
    }
}

/// The tools that sign in, keep a token, or point the server at another control plane: a stdio session's own. Over
/// HTTP every call carries the caller's bearer and the operator fixes the control plane, so they are not listed there.
const STDIO_SESSION_TOOLS: &[&str] =
    &["login", "check_auth_status", "set_access_token", "logout", "set_control_plane_url"];

impl SqlFlowMcp {
    /// A stdio-mode server: credentials are managed locally (device flow / pasted
    /// token) and host-local tools are available.
    pub fn new(docs: Arc<DocsIndex>, cp: Arc<ControlPlane>) -> Self {
        Self::with_mode(docs, cp, false)
    }

    /// An HTTP-mode server instance, created per session by the HTTP transport.
    pub fn new_http(docs: Arc<DocsIndex>, cp: Arc<ControlPlane>) -> Self {
        Self::with_mode(docs, cp, true)
    }

    fn with_mode(docs: Arc<DocsIndex>, cp: Arc<ControlPlane>, http_mode: bool) -> Self {
        Self::composed(docs, cp, GuiLinks::from_env(), Arc::new(ModuleSet::default()), http_mode)
    }

    /// The server a host composed: its docs index (the host's modules' pages included), its links
    /// (their rules included), and what the modules add to dispatch. It reports itself as the program
    /// the control-plane client names.
    pub fn composed(
        docs: Arc<DocsIndex>,
        cp: Arc<ControlPlane>,
        links: GuiLinks,
        modules: Arc<ModuleSet>,
        http_mode: bool,
    ) -> Self {
        // A tool the host leaves out is neither listed nor callable: a call of it is answered as an unknown tool.
        let mut tool_router = Self::tool_router();
        for name in modules.withheld() {
            tool_router.disable_route(name.clone());
        }
        if http_mode {
            for name in STDIO_SESSION_TOOLS {
                tool_router.disable_route(*name);
            }
        }
        let has_data_mode = !modules.withholds("find_similar_questions");
        if !has_data_mode {
            for name in [modes::START_DATA_MODE, modes::END_DATA_MODE, modes::GET_MODE] {
                tool_router.disable_route(name);
            }
        }
        let diagrams = if http_mode { None } else { cp.identity().state().diagrams_folder().map(DiagramFiles::new) };
        SqlFlowMcp {
            docs,
            ctx: McpContext::new(cp.clone(), links.clone(), http_mode),
            cp,
            links,
            http_mode,
            modules,
            tool_router,
            mode: Arc::new(std::sync::Mutex::new(None)),
            has_data_mode,
            registered: None,
            diagrams,
        }
    }

    /// Stores a drawn diagram in the GUI chat conversation `conversation` through the control plane, as the caller, and
    /// answers with the block the answer places it with. A drawing the control plane does not take is the tool's error,
    /// so the model answers in words rather than naming a block the chat cannot draw.
    async fn store_in_chat(&self, drawn: &diagram::Diagram, conversation: &str) -> rmcp::model::CallToolResult {
        let path = crate::control_plane::CHAT_DIAGRAMS_ROUTE.replace("{conversation}", conversation);
        let stored = self.cp.post(&path, diagram::chat_body(drawn)).await;
        match stored.map(|saved| saved["diagramId"].as_str().and_then(diagram::conversation_id)) {
            Ok(Some(diagram_id)) => diagram::chat_answer(drawn, &diagram_id),
            Ok(None) => {
                tracing::error!(path = %path, "the control plane stored a diagram but answered no diagramId");
                rmcp::model::CallToolResult::error(vec![rmcp::model::ContentBlock::text(
                    "The diagram was drawn, but the control plane answered no id for it, so the chat cannot show it. \
                     Answer in words.",
                )])
            }
            Err(error) => {
                tracing::warn!(path = %path, error = %error, "a drawn diagram could not be stored in its chat conversation");
                rmcp::model::CallToolResult::error(vec![rmcp::model::ContentBlock::text(format!(
                    "The diagram was drawn, but the chat could not keep it ({error}), so it cannot show it. Answer in words."
                ))])
            }
        }
    }

    /// How a diagram render_diagram draws in this session reaches the person (`diagram::Reach`): over stdio a saved file,
    /// and the view when the client shows MCP Apps views; on the assistant surface the GUI chat conversation the address
    /// names; over HTTP elsewhere the view. None when it would reach nobody, and the session is then not offered the
    /// tool: the Slack bot's sessions name no conversation, and a provider's own views are not the person's.
    fn diagram_reach(&self, context: &rmcp::service::RequestContext<rmcp::RoleServer>) -> Option<diagram::Reach> {
        let query = context.extensions.get::<http::request::Parts>().and_then(|parts| parts.uri.query());
        diagram::Reach::of(
            self.http_mode,
            request_surface(query).is_some(),
            request_conversation(query),
            diagram::shows_views(context.client_capabilities().as_ref()),
        )
    }

    /// The same server registered in `mode` for an editor (`--mode`): its session lists that mode's tools and the setup
    /// tools, gets that mode's instructions, and stays in the mode (`crate::modes`). Refused over HTTP, where a session's
    /// address names its mode, and for a host without data mode, which has no modes.
    pub fn registered_in(mut self, mode: Mode) -> anyhow::Result<Self> {
        anyhow::ensure!(
            !self.http_mode,
            "an HTTP session names its mode on the MCP address (`?mode={}`), not on the command line",
            mode.name()
        );
        anyhow::ensure!(
            self.has_data_mode,
            "this server does not offer find_similar_questions, so it has no data mode and no mode to register in"
        );
        self.registered = Some(mode);
        Ok(self)
    }

    /// The end of the performance bullet and the operate line, naming only the tools this host offers.
    fn operate_section(&self) -> String {
        let health = if self.modules.withholds("analyze_warehouse_health") { "" } else { WAREHOUSE_HEALTH };
        let operate: Vec<&str> =
            OPERATE_TOOLS.iter().copied().filter(|tool| !self.modules.withholds(tool)).collect();
        let line = if operate.is_empty() {
            String::new()
        } else {
            format!("\n- Operate (privileged): {}.", operate.join(", "))
        };
        format!("{health}{SUGGESTED_SQL}{line}")
    }

    /// The same server for a new HTTP session, with a mode of its own, so a switch in one session never moves another.
    pub fn for_session(&self) -> Self {
        let mut session = self.clone();
        session.mode = Arc::new(std::sync::Mutex::new(None));
        session
    }

    /// The mode the request's MCP address names (`mode=data`, `mode=estate`), when its client opened the session in
    /// one. A host without data mode has no modes at all.
    fn named_mode(&self, parts: Option<&http::request::Parts>) -> Option<Mode> {
        if !self.has_data_mode {
            return None;
        }
        parts.and_then(|parts| modes::requested(parts.uri.query()))
    }

    /// The mode the person's last command set in this session, if one did.
    fn switched_mode(&self) -> Option<Mode> {
        *self.mode.lock().unwrap_or_else(std::sync::PoisonError::into_inner)
    }

    /// The session's mode: the one its registration fixes, else the one its client named, else the one the person's
    /// last command set, else estate mode, the default.
    fn current_mode(&self, parts: Option<&http::request::Parts>) -> Mode {
        self.registered
            .or_else(|| self.named_mode(parts))
            .or_else(|| self.switched_mode())
            .unwrap_or(Mode::Estate)
    }

    /// Which tools the session lists: a registered session its mode's, a session opened in a named mode that mode's,
    /// and one opened in none every tool, since its client may not refresh its list after a switch.
    fn listing(&self, parts: Option<&http::request::Parts>) -> Listing {
        if let Some(mode) = self.registered {
            return Listing::Registered(mode);
        }
        match self.named_mode(parts) {
            Some(mode) => Listing::Named(mode),
            None => Listing::Every,
        }
    }

    /// Whether the session answers a call of `tool` now. A session in a fixed mode answers the tools it lists and the
    /// mode tools; a session that switches answers the tools of the mode it is in, whatever it lists, so data and estate
    /// questions never mix in it; a host without data mode answers every tool it offers.
    fn answers(&self, listing: Listing, tool: &str) -> bool {
        match listing {
            Listing::Every if !self.has_data_mode => true,
            Listing::Every => modes::answers_in(self.switched_mode().unwrap_or(Mode::Estate), tool),
            Listing::Named(_) | Listing::Registered(_) => modes::is_mode_tool(tool) || listing.lists(tool),
        }
    }

    /// Moves the session to `target` when the person's `message` carries the command for it (`modes::command_of`),
    /// and answers with the mode and the question after the command. A session in a fixed mode stays in it: asked for
    /// the mode it is in, it says so; asked for the other, it refuses with what answers it. A message without the
    /// command, or with the other mode's, is refused and switches nothing, so the mode follows only the person.
    fn switch_to(&self, target: Mode, message: &str, parts: Option<&http::request::Parts>) -> Result<String, String> {
        let fixed = match self.listing(parts) {
            Listing::Registered(mode) => Some((mode, registered_elsewhere(mode))),
            Listing::Named(mode) => Some((mode, named_elsewhere(mode))),
            Listing::Every => None,
        };
        if let Some((mode, note)) = fixed {
            return if mode == target {
                Ok(json_str(&json!({ "mode": mode.name(), "switched": false, "note": note })))
            } else {
                Err(note.to_string())
            };
        }

        let Some(command) = modes::command_of(message) else {
            return Err(not_a_command(target));
        };
        if command.mode != target {
            return Err(format!(
                "Not switched: the person's message asks for {} mode. Call {} with it instead.",
                command.mode.name(),
                switch_tool(command.mode)
            ));
        }
        let was = {
            let mut cell = self.mode.lock().unwrap_or_else(std::sync::PoisonError::into_inner);
            cell.replace(target).unwrap_or(Mode::Estate)
        };
        Ok(json_str(&json!({
            "mode": target.name(),
            "switched": was != target,
            "question": command.question,
        })))
    }

    /// The names of the tools this server defines itself, which a host module's tools may not take.
    pub fn tool_names() -> std::collections::HashSet<String> {
        Self::tool_router()
            .list_all()
            .into_iter()
            .map(|tool| tool.name.to_string())
            .collect()
    }

    /// The name of the program this server reports itself as.
    pub fn name(&self) -> &str {
        self.cp.identity().name()
    }

    /// The control-plane client every tool call goes through; the HTTP transport verifies inbound bearers with it.
    pub(crate) fn control_plane(&self) -> Arc<ControlPlane> {
        self.cp.clone()
    }
}

// How a tool description uses CAPITALS, enforced by `capitals_are_rationed_to_routing_and_safety`.
//
// Capitals are a routing signal, and a signal only works while it is scarce. The descriptions had drifted
// to 222 capitalised words across the surface, at which point START HERE appeared on two tools answering
// different questions, USE THIS on three that overlap, and the emphasis had stopped carrying information:
// a model reading everything shouted reads nothing as urgent.
//
// So capitals are rationed to two jobs:
//
// 1. Routing, in the opening words, naming the one question this tool is the right answer to when a
//    neighbouring tool would otherwise be picked. `START HERE` marks the entry point of a family and
//    belongs to exactly one tool (asserted).
// 2. Safety, for a constraint whose breach causes real harm: an approval that must precede execution, a
//    call that must not be made on the model's own judgement.
//
// Everything else is lowercase prose. A contrast between two tools ("columns sees only synced objects,
// flowColumns sees pipeline-only columns") is carried by the sentence, not by shouting one word of it.
// Acronyms (SQL, YAML, DDL) are not emphasis and do not count against the budget.
/// The rule every answer follows: the model may state only what a tool returned. A missing fact is reported as
/// missing, never filled in from what a flow or a run of that kind usually looks like. It is stated once, in every
/// session's instructions, which every client reads (the GUI chat and the Slack bot as their system prompt), rather
/// than at the end of each of a hundred tool descriptions, where a session paid for it a hundred times on every turn.
const GROUNDING_RULE: &str = "- Grounding: state only values a tool's result contains. A null or an empty list is the
  answer (nothing declared, never happened), not a gap to fill. If a fact is in no result, say so and name the tool
  that holds it; never fill a gap with what a flow or a run of that kind usually does, and never invent rows,
  counts, SQL, or watermarks.";

#[cfg(test)]
mod grounding_tests {
    use super::*;

    /// The rule is stated once per session, in its instructions, whatever the session lists; no description repeats
    /// it. Read off a CONSTRUCTED server through ServerHandler, which serves `self.tool_router` (the router with the
    /// host's withheld routes disabled), so the check is of what a client is actually given.
    #[test]
    fn the_grounding_rule_is_in_every_sessions_instructions_and_in_no_description() {
        let server = SqlFlowMcp::new(Arc::new(DocsIndex::load()), Arc::new(ControlPlane::from_env(&crate::control_plane::ClientIdentity::default(), true)));
        for listing in [
            Listing::Every,
            Listing::Named(Mode::Data),
            Listing::Named(Mode::Estate),
            Listing::Registered(Mode::Data),
            Listing::Registered(Mode::Estate),
        ] {
            let instructions = server.instructions_for(listing);
            assert_eq!(instructions.matches(GROUNDING_RULE).count(), 1, "{listing:?}: {instructions}");
        }

        let served = ServerHandler::get_tool(&server, "find_similar_questions").expect("find_similar_questions is served");
        assert!(!served.description.as_deref().unwrap_or("").contains("Grounding: state only"));
        let tools = server.tool_router.list_all();
        assert!(tools.len() > 50, "expected the full tool set, got {}", tools.len());
        for tool in tools {
            let description = tool.description.as_deref().unwrap_or("");
            assert!(!description.contains("Grounding: state only"), "tool '{}' repeats the grounding rule", tool.name);
            assert!(description.len() > 10, "tool '{}' has no description of its own", tool.name);
        }
    }
}

/// Replies for tools that do not apply when serving over HTTP.
const HTTP_MODE_DISCOVER_NOTE: &str = "discover_source is disabled over HTTP because it reads \
sample files on the server host, not on yours. Run sqlflow-mcp locally over stdio to use it.";
const HTTP_MODE_SCAFFOLD_NOTE: &str = "scaffold_ingestion_flow is disabled over HTTP because it \
runs the local `sqlflow` CLI and resolves the connection reference on the server host, not on \
yours. Run sqlflow-mcp locally over stdio to use it, or run `sqlflow catalog scaffold` yourself.";

// --- Parameter structs -----------------------------------------------------

#[derive(Debug, Deserialize, JsonSchema)]
pub struct SearchDocsInput {
    /// The question, or its keywords, matched against each page's title, keywords, summary and text. Prime the
    /// query with SQLFlow terms: "job/trigger" → schedule; "folder" → repo;
    /// "upsert" → ingestion load; "wave" → lineage execution plan.
    pub query: String,
    /// The kind of answer the person asked for, judged from their question; it weighs the pages and never filters
    /// them. explain: how something works. reference: exactly what a verb, key, option or table takes. howto: a task
    /// walked through, or an example. troubleshoot: something fails. rationale: why it is this way. general: none of
    /// these. Without it the question's own words decide.
    pub intent: Option<String>,
    /// Optional type filter: cli-command, flow-reference, source-type, concept, guide, table, or a wiki type
    /// (decision, narrative, pattern, incident, map). Table pages (a database table each) are searched only when this
    /// is table.
    #[serde(rename = "type")]
    pub doc_type: Option<String>,
    /// Maximum results (default 15, max 50).
    pub limit: Option<usize>,
}

#[derive(Debug, Deserialize, JsonSchema)]
pub struct IdInput {
    /// The doc id from the manifest (e.g. "cli-run", "flow-source", "concept-lineage").
    pub id: String,
}

#[derive(Debug, Deserialize, JsonSchema)]
pub struct YamlPathInput {
    /// A `.flow.yaml` dot-path, e.g. "source.options.header" or "load.mode".
    #[serde(rename = "yamlPath")]
    pub yaml_path: String,
    /// The `flowType` of the document the key is in, when it has one: a key several kinds share leads to its own
    /// kind's page.
    #[serde(rename = "flowType")]
    pub flow_type: Option<String>,
    /// The `documentType` of the document the key is in, for a document that is not a flow.
    #[serde(rename = "documentType")]
    pub document_type: Option<String>,
    /// A file flow's `source.type` (csv, json, xml, ...), for a key under `source.options`.
    #[serde(rename = "sourceType")]
    pub source_type: Option<String>,
}

#[derive(Debug, Deserialize, JsonSchema)]
pub struct CliCommandInput {
    /// A top-level CLI command, e.g. "run", "validate", "lineage", "catalog".
    pub command: String,
}

#[derive(Debug, Deserialize, JsonSchema)]
pub struct ListDocsInput {
    /// Optional type filter: cli-command, flow-reference, source-type, concept, guide, table.
    #[serde(rename = "type")]
    pub doc_type: Option<String>,
}

#[derive(Debug, Deserialize, JsonSchema)]
pub struct ValidateFlowInput {
    /// The full `.flow.yaml` document text to validate.
    pub yaml: String,
    /// Where the document lives, or will: the loader resolves what the document names beside it (a batch's members, a
    /// module's companion documents) from this file's folder, and reads a schedule library or an AI context file by its
    /// name. Omitted, a file in the server's working folder named for the document's kind.
    #[serde(default)]
    pub path: Option<String>,
}

#[derive(Debug, Deserialize, JsonSchema)]
pub struct RenderDiagramInput {
    /// The whole diagram in Mermaid, its type on the first line (`flowchart LR`, `sequenceDiagram`, `erDiagram`, ...).
    /// At most 50,000 characters.
    pub mermaid: String,
    /// A short title the person sees above the diagram, which also names its saved file. Optional.
    #[serde(default)]
    pub title: Option<String>,
    /// `dark`, the default, or `light` when the person asks for a light diagram.
    #[serde(default)]
    pub appearance: Option<diagram::Appearance>,
    /// How it is laid out: `shoal`, the default (layered, crossings reduced, groups kept together, edges at right
    /// angles); `elk` for a large flowchart of nested groups, or when the person asks for it; `dagre`, Mermaid's classic
    /// layout, when asked for. A `layout:` the Mermaid names in its own frontmatter wins.
    #[serde(default)]
    pub layout: Option<diagram::Layout>,
    /// `true` keeps a flowchart in the direction its Mermaid names. Leave it out: a flowchart far wider (or taller) than
    /// a chat column is drawn the other way round so it is shown larger, and the answer says so. Set it only when the
    /// person asked for that direction.
    #[serde(default)]
    pub keep_direction: Option<bool>,
}

#[derive(Debug, Deserialize, JsonSchema)]
pub struct FlowTypeInput {
    /// The flow kind: omit for the file flow, or one of ing, exp, sp, inv, hc, scm, sch, batch, api, cpy, sftp, cal, trl, lin, rpt.
    #[serde(rename = "flowType")]
    pub flow_type: Option<String>,
    /// A document that is not a flow, instead of a flow kind: "schedules", "subscribers", "ai-context", or a
    /// documentType a module registers (list_flow_kinds names them).
    #[serde(rename = "documentType")]
    pub document_type: Option<String>,
}

#[derive(Debug, Deserialize, JsonSchema)]
pub struct DescribeKeyInput {
    /// The census path, e.g. "source.type" or "load.mode".
    pub path: String,
    /// The flow kind selecting which census applies (see list_flow_keys).
    #[serde(rename = "flowType")]
    pub flow_type: Option<String>,
    /// A document that is not a flow, instead of a flow kind (see list_flow_keys).
    #[serde(rename = "documentType")]
    pub document_type: Option<String>,
}

#[derive(Debug, Deserialize, JsonSchema)]
pub struct UrlInput {
    /// The control-plane base URL, e.g. "https://sqlflow.example.com".
    pub url: String,
}

#[derive(Debug, Deserialize, JsonSchema)]
pub struct TokenInput {
    /// A bearer access token issued by the control plane.
    pub token: String,
    /// Space-delimited scopes the token carries (default "read operate").
    pub scope: Option<String>,
}

#[derive(Debug, Deserialize, JsonSchema)]
pub struct CheckAuthInput {
    /// The device code from `login`; omit to use the in-flight login.
    #[serde(rename = "deviceCode")]
    pub device_code: Option<String>,
}

#[derive(Debug, Deserialize, JsonSchema)]
pub struct GuidInput {
    /// A catalog entity id (GUID).
    pub id: String,
}

#[derive(Debug, Deserialize, JsonSchema)]
pub struct RepoIdInput {
    /// A repository id (GUID).
    #[serde(rename = "repoId")]
    pub repo_id: String,
}

#[derive(Debug, Deserialize, JsonSchema)]
pub struct RunIdInput {
    /// A run id (GUID).
    #[serde(rename = "runId")]
    pub run_id: String,
}

#[derive(Debug, Deserialize, JsonSchema)]
pub struct RunTraceInput {
    /// The run to read (GUID). Give this or pipelineId.
    #[serde(rename = "runId")]
    pub run_id: Option<String>,
    /// A flow's pipeline id (GUID): reads its latest run, for "what did its last run do". Give this or runId.
    #[serde(rename = "pipelineId")]
    pub pipeline_id: Option<String>,
    pub page: Option<i64>,
    /// Entries a page, oldest first. The answer's `total` says how many there are, so the last page holds how it ended.
    #[serde(rename = "pageSize")]
    pub page_size: Option<i64>,
}

#[derive(Debug, Deserialize, JsonSchema)]
pub struct ListPipelinesInput {
    #[serde(rename = "repoId")]
    pub repo_id: Option<String>,
    /// Flow kind filter (e.g. ing, exp, sp). Lineage descriptions (kind lin) and reports (kind rpt) are documents
    /// that never run as a flow and are listed only when this names them; list_lineage_descriptions is the tool for
    /// lineage descriptions.
    pub kind: Option<String>,
    /// Filter by active state.
    pub active: Option<bool>,
    /// Substring name filter.
    pub name: Option<String>,
    /// Batch (source-system grouping) filter; "default" also matches flows that declare no batch.
    pub batch: Option<String>,
    pub page: Option<i64>,
    #[serde(rename = "pageSize")]
    pub page_size: Option<i64>,
}

#[derive(Debug, Deserialize, JsonSchema)]
pub struct ListBatchesInput {
    /// Repository id (GUID) filter (optional).
    #[serde(rename = "repoId")]
    pub repo_id: Option<String>,
    /// Filter by active state (optional).
    pub active: Option<bool>,
}

#[derive(Debug, Deserialize, JsonSchema)]
pub struct DependenciesInput {
    /// A repository id (GUID).
    #[serde(rename = "repoId")]
    pub repo_id: String,
    /// Keep only the dependency edges touching this flow, in either direction (optional).
    #[serde(rename = "pipelineId")]
    pub pipeline_id: Option<String>,
}

#[derive(Debug, Deserialize, JsonSchema)]
pub struct CatalogTreeInput {
    /// Server reference: give it to browse below one server.
    #[serde(rename = "serverRef")]
    pub server_ref: Option<String>,
    /// Database: give it (with serverRef) to browse below one database.
    pub database: Option<String>,
    /// Schema: give it to get the schema's object-kind groups with counts.
    pub schema: Option<String>,
    /// Object kind (Table, View, Procedure, Function, Trigger, Synonym, File): give it to list that
    /// kind's objects in the schema, paged.
    pub kind: Option<String>,
    pub page: Option<i64>,
    #[serde(rename = "pageSize")]
    pub page_size: Option<i64>,
}

#[derive(Debug, Deserialize, JsonSchema)]
pub struct PipelineColumnsInput {
    /// The pipeline id (GUID).
    pub id: String,
    /// Column set: "declared" or "detected".
    pub kind: Option<String>,
}

#[derive(Debug, Deserialize, JsonSchema)]
pub struct InferColumnTypesInput {
    /// The table's or view's catalog key (from search_all, lineage_objects or describe_object).
    pub key: String,
    /// The columns to profile; omit for every column.
    pub columns: Option<Vec<String>>,
    /// Rows to profile: omit for 100,000, 0 for every row, or 1,000 to 10,000,000.
    #[serde(rename = "sampleSize")]
    pub sample_size: Option<i64>,
}

#[derive(Debug, Deserialize, JsonSchema)]
pub struct SourceColumnsInput {
    /// The file flow's pipeline id (from list_pipelines, search_all or get_pipeline).
    #[serde(rename = "pipelineId")]
    pub pipeline_id: String,
    /// How many of the newest files to read, 1 to 200 (default 20).
    pub files: Option<i64>,
    /// Column names to check against each file, as the file writes them or as the load names them.
    pub expect: Option<Vec<String>>,
    /// The pool of nodes to read the files from, when the flow's runs run in a pool of their own (default: the
    /// default pool).
    pub pool: Option<String>,
}

#[derive(Debug, Deserialize, JsonSchema)]
pub struct ListRunsInput {
    #[serde(rename = "repoId")]
    pub repo_id: Option<String>,
    #[serde(rename = "pipelineId")]
    pub pipeline_id: Option<String>,
    /// Run status filter (queued, running, succeeded, failed, cancelled).
    pub status: Option<String>,
    #[serde(rename = "flowName")]
    pub flow_name: Option<String>,
    /// Grouping-label (source system) filter.
    pub batch: Option<String>,
    /// Only the latest run per pipeline.
    pub latest: Option<bool>,
    /// Only the runs started this way: schedule (a schedule on its own clock), chain (a schedule after its parents),
    /// user (a person or API client), trigger (an external trigger), cli (the command line), or unknown.
    #[serde(rename = "startedBy")]
    pub started_by: Option<String>,
    pub page: Option<i64>,
    #[serde(rename = "pageSize")]
    pub page_size: Option<i64>,
}

#[derive(Debug, Deserialize, JsonSchema)]
pub struct LineageObjectsInput {
    /// Substring name filter.
    pub name: Option<String>,
    /// Server reference filter.
    #[serde(rename = "serverRef")]
    pub server_ref: Option<String>,
    /// Database filter (exact).
    pub database: Option<String>,
    /// Schema filter (exact, e.g. "dbo").
    pub schema: Option<String>,
    /// Object kind filter (table, view, proc, function, file).
    pub kind: Option<String>,
    pub page: Option<i64>,
    #[serde(rename = "pageSize")]
    pub page_size: Option<i64>,
}

#[derive(Debug, Deserialize, JsonSchema)]
pub struct ListSchemasInput {
    /// Server reference filter (optional).
    #[serde(rename = "serverRef")]
    pub server_ref: Option<String>,
    /// Database filter (optional).
    pub database: Option<String>,
}

#[derive(Debug, Deserialize, JsonSchema)]
pub struct KeyInput {
    /// The catalog object key (serverRef+db+schema+name composite).
    pub key: String,
}

#[derive(Debug, Deserialize, JsonSchema)]
pub struct DescribeSemanticTableInput {
    /// The catalog object key (serverRef+db+schema+name composite), from search_semantic_layer or
    /// list_semantic_tables.
    pub key: String,
    /// The person's question, as asked (without the leading `!`). The example questions served are then the
    /// ones closest to it rather than the newest, so the SQL you mirror is the nearest precedent there is.
    pub question: Option<String>,
}

/// The query string for `GET /semantic-layer/tables/describe`: the key, and the question only when one was given.
fn describe_semantic_table_query(input: DescribeSemanticTableInput) -> Vec<(&'static str, String)> {
    let mut query = vec![("key", input.key)];
    if let Some(question) = input.question.map(|q| q.trim().to_string()).filter(|q| !q.is_empty()) {
        query.push(("question", question));
    }
    query
}

#[derive(Debug, Deserialize, JsonSchema)]
pub struct SemanticSearchInput {
    /// One or more words: a table or column name, or a business term (a synonym such as "turnover" finds
    /// the column an admin tagged with it). Every word must match somewhere on the same table.
    pub q: String,
    pub page: Option<i64>,
    #[serde(rename = "pageSize")]
    pub page_size: Option<i64>,
}

#[derive(Debug, Deserialize, JsonSchema)]
pub struct SemanticTablesInput {
    /// Database filter (exact), as get_semantic_layer lists it.
    pub database: Option<String>,
    /// Schema filter (exact, e.g. "dbo"), as get_semantic_layer lists it.
    pub schema: Option<String>,
    pub page: Option<i64>,
    #[serde(rename = "pageSize")]
    pub page_size: Option<i64>,
}

#[derive(Debug, Deserialize, JsonSchema)]
pub struct SimilarQuestionsInput {
    /// The question to answer from warehouse data, in the user's own words, with the leading `!` (and a `data`
    /// right after it) stripped. It need not be about business: an operational or data-quality question asked
    /// with `!` belongs here too. Pass the
    /// rest exactly as they typed it: the match is on meaning, so rewording it into schema terms first
    /// throws away the signal this searches on. For a later message that carries such a question on ("and by
    /// region?"), pass the question it amounts to in their words, written out in full from the conversation.
    pub question: String,
    /// The business vocabulary to search for, expanded by YOU from the question: its own meaningful words
    /// first, then the synonyms and closely related business terms a dashboard might have used for the
    /// same thing, each also in its common grammatical forms (e.g. for "what drives our turnover":
    /// turnover, revenue, sales, income, drive, drives, driver, drivers). Single words or short phrases,
    /// lowercase, no stop words; at most 48 are used. Stored questions are ranked by how many of these they
    /// contain, so a term that is only loosely related adds noise. Omit it and the server searches the
    /// typed words alone (or expands them itself, where it is configured to).
    pub expanded_terms: Option<Vec<String>>,
    /// How many matches to return (default 3, max 20).
    pub top_k: Option<u32>,
    /// Restrict to one repo by id. Omit to search the whole estate, which is usually right: a question
    /// about revenue is worth answering from whichever repo's report first asked it.
    pub repo_id: Option<String>,
}

/// The query string for `GET /lineage/subscribers/similar-questions`: every expanded term travels as its own
/// repeated `expandedTerms` key, which the control plane binds to its term list. Blank terms are dropped here
/// so an empty list sends none and the server falls back to its own term source.
fn similar_questions_query(input: SimilarQuestionsInput) -> Vec<(&'static str, String)> {
    let mut query: Vec<(&'static str, String)> = vec![("question", input.question)];
    for term in input.expanded_terms.unwrap_or_default() {
        let term = term.trim();
        if !term.is_empty() {
            query.push(("expandedTerms", term.to_string()));
        }
    }
    if let Some(top_k) = input.top_k {
        query.push(("topK", top_k.to_string()));
    }
    if let Some(repo_id) = input.repo_id {
        query.push(("repoId", repo_id));
    }
    query
}

#[derive(Debug, Deserialize, JsonSchema)]
pub struct ConfirmQuestionInput {
    /// The question that was asked, in the user's own words, exactly as they typed it, or the wording they
    /// gave you when you showed them what would be saved. This is the text later questions are matched
    /// against, so rewriting it into schema terms would store something nobody will ever ask again. Do not
    /// tidy it on your own judgement either, not even an obvious typo: show the person what you are about to
    /// save and change it only if they ask, since the stored question is theirs, not yours.
    pub question: String,
    /// The query that answers it. On outcome="corrected" this is the CORRECTED SQL, not what was first
    /// proposed: the store holds what worked, never what was fixed. Must be a single read-only SELECT; it is
    /// parsed and refused otherwise.
    pub sql: String,
    /// What the person decided about the RESULT: "accepted" (they explicitly said the answer is right, or asked
    /// to save it), "corrected" (it answered it after being edited), or "rejected" (it did not). Approving a
    /// run is none of these. A rejection stores nothing and says so.
    pub outcome: String,
    /// The warehouse object keys the query reads, when you resolved them (from describe_object or the match
    /// you adapted). Omit rather than guessing: an example is still worth keeping without them.
    pub object_keys: Option<Vec<String>>,
    /// The find_similar_questions `score` this answer was built from, when it was built from a match. Omit
    /// when the query was composed from the schema instead. Never your own estimate of your correctness.
    pub confidence: Option<i32>,
    /// The repo to attribute the example to. Omit to keep it estate-wide, which is usually right.
    pub repo_id: Option<String>,
    /// The datasource this sql runs against: a whole ${env:...} / ${keyvault:...} reference or an @alias,
    /// matching a datasource the catalog already declares (the same reference prepare_query takes). Pass it
    /// when the person told you, or picked, which datasource this answer is for; omit it when none was
    /// established. Without it a later trusted match to this example still stands as precedent but cannot be
    /// auto-run, since nothing would tell prepare_query which connection to use. Ignored for outcome="rejected",
    /// which is never stored at all.
    #[serde(rename = "sourceRef")]
    pub source_ref: Option<String>,
}

#[derive(Debug, Deserialize, JsonSchema)]
pub struct AutoRunQuestionInput {
    /// The `exampleId` a TRUSTED find_similar_questions match carried. Only present on a user-confirmed match
    /// that also carries a `sourceRef`; a match with no exampleId (a PowerBI-derived question) or no sourceRef
    /// cannot be auto-run, and must go through prepare_query/run_query instead.
    #[serde(rename = "exampleId")]
    pub example_id: i64,
}

#[derive(Debug, Deserialize, JsonSchema)]
pub struct ObjectLineageInput {
    /// The object key (from search_all, describe_object, or lineage_objects).
    pub key: String,
    /// Which way to walk: "upstream" (where the data comes from), "downstream" (where it goes), or
    /// "both" (default).
    pub direction: Option<String>,
    /// How many hops to walk (default 3, max 8). One hop is one flow/module crossing: source table ->
    /// landing table is depth 1.
    pub depth: Option<i64>,
    /// true to also follow the DESCRIBED lineage: what lineage descriptions (flowType: lin) say of steps other
    /// systems run, before a file the estate lands or after a table it writes. Off by default, so the walk is the
    /// lineage SQLFlow computed from the flows it runs. Ask for it when the answer shows `describedAvailable: true`,
    /// or when the question is about where data comes from before it reaches the estate.
    pub described: Option<bool>,
}

#[derive(Debug, Deserialize, JsonSchema)]
pub struct LineageDescriptionsInput {
    /// Restrict to one repository (its id from list_repos). Omit for every repository.
    #[serde(rename = "repoId")]
    pub repo_id: Option<String>,
    /// A word of the description's name or of its document: a system, an object, a job name.
    pub search: Option<String>,
    /// Page number, from 1.
    pub page: Option<i64>,
    /// Rows per page.
    #[serde(rename = "pageSize")]
    pub page_size: Option<i64>,
}

#[derive(Debug, Deserialize, JsonSchema)]
pub struct ColumnMappingInput {
    /// The key of the object whose columns are asked about (the target): from object_lineage with described: true,
    /// or from list_lineage_descriptions. Needed unless `pipelineId` is given.
    pub to: Option<String>,
    /// The key of an object the columns come from (the source). With it, only what comes from that object is
    /// returned, followed through as many described steps as lie between the two. Omit for the direct sources.
    pub from: Option<String>,
    /// One column of the target, to ask where that column alone comes from.
    pub column: Option<String>,
    /// The id of one lineage description, to list everything it maps. Used instead of `to`.
    #[serde(rename = "pipelineId")]
    pub pipeline_id: Option<String>,
    /// How many described steps a column is followed through when `from` is given (default 8, max 12).
    pub depth: Option<i64>,
}

#[derive(Debug, Deserialize, JsonSchema)]
pub struct TraceColumnInput {
    /// The key of the object the column belongs to: from search_all, describe_object, lineage_objects or a lineage
    /// walk. An object only lineage descriptions name may be traced too.
    pub key: String,
    /// The column to trace, by its name in that object.
    pub column: String,
    /// How many steps the column is followed through (default 12, max 24).
    pub depth: Option<i64>,
}

#[derive(Debug, Deserialize, JsonSchema)]
pub struct SubscribersInput {
    /// The consuming tool, exact: "PowerBI", "Tableau", "Excel", ... Omit for every type.
    /// Free text by design, so read the types back from an unfiltered call rather than guessing.
    #[serde(rename = "type")]
    pub subscriber_type: Option<String>,
    /// Substring filter over the subscriber's name, owner, description, and notes. Searching
    /// "Incomplete dataset" is the estate-wide audit of reports whose lineage is only partial.
    pub search: Option<String>,
}

#[derive(Debug, Deserialize, JsonSchema)]
pub struct SearchInput {
    /// Which surface to page. `search`: flows, files, statements. `search_schema`: objects, columns,
    /// definitions, flowColumns. Call search_all first when you do not yet know which one holds the term.
    pub surface: String,
    /// The search term. Prefer ONE identifier token ("SourceRank", "FerryPassengers") over an English
    /// phrase: a multi-word query must match EVERY word (in any field of a row), so a stray word empties
    /// the result. Matching is case-insensitive substring, so a fragment works.
    pub query: String,
    /// How many days back to search, for surface=statements only (default 90). Pass 0 for all retained
    /// history: statements are pruned by the estate's trace retention, so "all history" still means "as far
    /// back as retention kept". Ignored on every other surface.
    pub days: Option<i64>,
    pub page: Option<i64>,
    #[serde(rename = "pageSize")]
    pub page_size: Option<i64>,
}

/// How one search surface reaches the control plane: its endpoint, the query-string key that carries the
/// term (the search endpoints are split between `name` and `q`), and whether it honours `days`.
struct SearchSurfaceSpec {
    path: &'static str,
    query_param: &'static str,
    takes_days: bool,
}

/// Resolves a `search` surface: the ETL-side ones, which carry no warehouse schema. Kept separate from
/// [`schema_surface_spec`], so the ETL side and the warehouse schema stay two tools a host can offer apart: a
/// name-level allowlist can only express that as two tools.
fn search_surface_spec(surface: &str) -> Option<SearchSurfaceSpec> {
    let (path, query_param, takes_days) = match surface {
        "flows" => ("/api/v1/search/flows", "q", false),
        "files" => ("/api/v1/search/files", "name", false),
        "statements" => ("/api/v1/search/statements", "q", true),
        _ => return None,
    };
    Some(SearchSurfaceSpec { path, query_param, takes_days })
}

/// Resolves a `search_schema` surface: the four that read the warehouse schema itself, every catalogued table
/// and column, whatever the approved AI contexts open.
fn schema_surface_spec(surface: &str) -> Option<SearchSurfaceSpec> {
    let (path, query_param) = match surface {
        "objects" => ("/api/v1/search/objects", "name"),
        "columns" => ("/api/v1/search/columns", "name"),
        "definitions" => ("/api/v1/search/definitions", "q"),
        "flowColumns" => ("/api/v1/search/flow-columns", "name"),
        _ => return None,
    };
    Some(SearchSurfaceSpec { path, query_param, takes_days: false })
}

#[derive(Debug, Deserialize, JsonSchema)]
pub struct SearchAllInput {
    /// The term to look for. Prefer ONE identifier token ("SourceRank", "FerryPassengers") over an English
    /// phrase: a multi-word query must match EVERY word, so a stray word empties the result. The reply
    /// echoes back the tokens it actually searched for, so check them when a result looks wrong.
    pub query: String,
}

#[derive(Debug, Deserialize, JsonSchema)]
pub struct InsightsWindowInput {
    /// The analysis window in days (1-90; default 7).
    pub days: Option<i64>,
    /// Restrict to one repository (GUID, optional).
    #[serde(rename = "repoId")]
    pub repo_id: Option<String>,
    /// Restrict to one batch (source-system grouping, optional).
    pub batch: Option<String>,
    /// Most advisories to return (default 20; the counts in the answer cover everything found).
    pub limit: Option<i64>,
    /// Set true to include ready-to-review SQL suggestions inline. Default false: items report
    /// hasSuggestedSql instead, keeping the briefing small; re-ask with includeSql for the ones you act on.
    #[serde(rename = "includeSql")]
    pub include_sql: Option<bool>,
}

#[derive(Debug, Deserialize, JsonSchema)]
pub struct StreamAnomalyInput {
    /// The analysis window in days (1-180; default 60). Longer is better here than for the insights
    /// endpoints: the detectors need a baseline BEHIND the recent slice they are judging.
    pub days: Option<i64>,
    /// Restrict to one repository (GUID, optional).
    #[serde(rename = "repoId")]
    pub repo_id: Option<String>,
    /// Restrict to one batch (source-system grouping, optional).
    pub batch: Option<String>,
    /// Restrict to one verdict: "stalled", "degraded", "watch", "healthy", or "insufficient-history".
    /// Omit for everything, ranked most urgent first.
    pub status: Option<String>,
    /// Which side of the estate to look at, and the most important parameter here. "source" (the DEFAULT)
    /// is vendor deliveries: data arriving from outside, so a finding means the vendor did not deliver or we
    /// failed to take in what they sent. "internal" is our own processing: tables derived from the archive
    /// onwards, so a finding is ours. "all" mixes both, which is usually the wrong way to read the board,
    /// because one quiet upstream lights up its whole downstream chain as separate findings.
    pub scope: Option<String>,
    /// Count backfills and other operator-driven reprocessing as normal traffic. Default false, which is
    /// what stops a replay of three years of history from redefining a stream's normal and making every
    /// ordinary day after it look like a collapse. Set true only to ask what the raw numbers did.
    #[serde(rename = "includeBackfills")]
    pub include_backfills: Option<bool>,
    /// Analyse streams that join no ENABLED schedule too. Default false, and the default is the point: a flow
    /// nothing schedules has no say in whether data is delivered, so holding it to a delivery expectation
    /// invents an incident about a promise nobody made. Schedule membership is what defines the population
    /// this board is about.
    #[serde(rename = "includeUnscheduled")]
    pub include_unscheduled: Option<bool>,
    /// Most streams to return (default 25; the counts in the answer cover every stream analysed).
    pub limit: Option<i64>,
    /// A pipeline id (GUID) to drill into instead of listing the board: returns that one stream with its
    /// full day-by-day series and every detector's reasoning.
    #[serde(rename = "pipelineId")]
    pub pipeline_id: Option<String>,
    /// The flow's NAME (for example "apc_norgesbuss_calls_02_ing") to drill into, for when the question names
    /// the flow rather than its id: resolved to the pipeline server-side, so "why is this flow flagged" is
    /// one call. Ignored when pipelineId is given.
    #[serde(rename = "flowName")]
    pub flow_name: Option<String>,
}

#[derive(Debug, Deserialize, JsonSchema)]
pub struct InsightsFlowsInput {
    /// The analysis window in days (1-90; default 7).
    pub days: Option<i64>,
    #[serde(rename = "repoId")]
    pub repo_id: Option<String>,
    pub batch: Option<String>,
    /// Most flows to return, ordered by total processing time (default 100, max 500).
    pub limit: Option<i64>,
}

#[derive(Debug, Deserialize, JsonSchema)]
pub struct InsightsStepsInput {
    /// The pipeline id (GUID) to drill into.
    #[serde(rename = "pipelineId")]
    pub pipeline_id: String,
    /// The analysis window in days (1-90; default 30).
    pub days: Option<i64>,
    /// Set true to include one sample SQL statement per step (can be large). Default false: timings only.
    #[serde(rename = "includeSql")]
    pub include_sql: Option<bool>,
}

#[derive(Debug, Deserialize, JsonSchema)]
pub struct WarehouseHealthInput {
    /// Which DMV probe to run: missingIndexes, statisticsHealth, indexUsage, or topQueries.
    pub operation: String,
    /// The datasource connection reference (a whole ${env:...} / ${keyvault:...} token the estate's pipelines
    /// declare, or an @alias). Omit to probe the estate's busiest target datasource (the warehouse).
    pub reference: Option<String>,
    /// The database to scope the probe to; omit for the connection's default database.
    pub database: Option<String>,
    /// Most rows to return (default 20, max 1000). The full row set persists on the compute task either way;
    /// the GUI's warehouse panel shows it, so ask for more rows only when you will read them.
    pub limit: Option<i64>,
    /// Route the probe to a worker pool that can reach the source (optional).
    pub pool: Option<String>,
}

#[derive(Debug, Deserialize, JsonSchema)]
pub struct TableKeyInput {
    /// The object key, as lineage_objects / search_objects report it.
    pub key: String,
}

#[derive(Debug, Deserialize, JsonSchema)]
pub struct TableJoinsInput {
    /// The object key to get join paths for, as lineage_objects / search_objects report it.
    pub key: String,
    /// Narrow to the routes reaching ONE other table, matched on its name or key (case-insensitive,
    /// substring). Use this to answer "how do I join A to B" in a single call, including through a bridge
    /// table when the two are not joined directly.
    pub other: Option<String>,
    /// How many joins a route may chain (default 2, max 4). 1 restricts the answer to tables joined DIRECTLY
    /// to this one; raise it to find a route through a bridge or dimension table.
    #[serde(rename = "maxHops")]
    pub max_hops: Option<i64>,
}

#[derive(Debug, Deserialize, JsonSchema)]
pub struct DetectUniqueKeyInput {
    /// The schema of the table to profile.
    pub schema: String,
    /// The table or view to profile.
    #[serde(rename = "objectName")]
    pub object_name: String,
    /// The datasource connection reference. Omit to use the estate's busiest target datasource.
    pub reference: Option<String>,
    /// The database holding the table; omit for the connection's default database.
    pub database: Option<String>,
    /// Rows to sample: omit to auto-sample by table size, 0 to force a full scan, or an explicit count
    /// between 1000 and 10,000,000. A sampled candidate is still verified against the whole table unless
    /// verifyCandidates is false, so sampling costs accuracy only when verification is also turned off.
    #[serde(rename = "sampleSize")]
    pub sample_size: Option<i64>,
    /// The widest composite key to consider (default 4, max 8). Raising it grows the search combinatorially.
    #[serde(rename = "maxKeyColumns")]
    pub max_key_columns: Option<i64>,
    /// How many candidate keys to report (default 5).
    #[serde(rename = "maxCandidates")]
    pub max_candidates: Option<i64>,
    /// Confirm each sampled candidate against the WHOLE table before reporting it (default true). Leave it
    /// on: a candidate that is unique in a sample and not in the table is exactly the wrong answer.
    #[serde(rename = "verifyCandidates")]
    pub verify_candidates: Option<bool>,
    /// Answer straight from an enforced unique index or constraint without reading rows, when one exists
    /// (default true). Set false to profile the data regardless of what the table declares.
    #[serde(rename = "trustDeclaredKeys")]
    pub trust_declared_keys: Option<bool>,
    /// Route the task to a worker pool that can reach the source (optional).
    pub pool: Option<String>,
}

/// What start_data_mode and end_data_mode are given: the person's message, from which the server reads the command.
#[derive(Debug, Deserialize, JsonSchema)]
pub struct SwitchModeInput {
    /// The person's message exactly as they typed it, from its first character, the command included (`!data which
    /// customers bought a bike`, `!exit`). Never a message you wrote: the mode follows only the person's command.
    pub message: String,
}

#[derive(Debug, Deserialize, JsonSchema)]
pub struct PrepareQueryInput {
    /// The single read-only SELECT to prepare. Compose it from real metadata (get_table_key,
    /// get_table_joins, describe_object), never from guessed column or join names.
    pub sql: String,
    /// The datasource connection reference. Omit it: the control plane works out the datasource from the tables
    /// the query reads, and answers naming the candidates when it cannot tell. Pass one only then, or when the
    /// person named it.
    pub reference: Option<String>,
    /// The database to run in; omit for the connection's default.
    pub database: Option<String>,
    /// Most rows the result carries (default 200, max 5000). Beyond it the result is marked truncated.
    #[serde(rename = "maxRows")]
    pub max_rows: Option<i64>,
    /// Command timeout in seconds (default 120, max 600).
    #[serde(rename = "timeoutSeconds")]
    pub timeout_seconds: Option<i64>,
    /// Route the run to a worker pool that can reach the source (optional).
    pub pool: Option<String>,
}

#[derive(Debug, Deserialize, JsonSchema)]
pub struct RunQueryInput {
    /// The planId returned by prepare_query. Single-use and short-lived.
    #[serde(rename = "planId")]
    pub plan_id: String,
}

#[derive(Debug, Deserialize, JsonSchema)]
pub struct DuplicateKeysInput {
    /// The schema of the table to check.
    pub schema: String,
    /// The table to check.
    #[serde(rename = "objectName")]
    pub object_name: String,
    /// The datasource connection reference. Omit to use the estate's busiest target datasource.
    pub reference: Option<String>,
    /// The database holding the table; omit for the connection's default database.
    pub database: Option<String>,
    /// The columns that identify one real row. LEAVE THIS EMPTY on the first call: the check uses the key the
    /// table itself declares (SQLFlow's NCI_KeyColumn business-key index first, then a natural primary key,
    /// then any other unique index). Supply it only to answer the question the check asks back when the table
    /// declares no usable key, and ask the USER for those columns rather than guessing them.
    pub columns: Option<Vec<String>>,
    /// How many of the worst duplicate groups to return (default 20).
    pub limit: Option<i64>,
    /// Route the task to a worker pool that can reach the source (optional).
    pub pool: Option<String>,
}

#[derive(Debug, Deserialize, JsonSchema)]
pub struct CompareBaselineInput {
    /// What to compare: "inventory" (every table in a schema, both sides, with row counts), "schema" (one
    /// object's columns position by position), or "data" (one object's rows: count decomposition,
    /// bidirectional key anti-join, and value parity). Climb the ladder in that order.
    pub mode: String,
    /// The schema on the CURRENT (V3) estate.
    pub schema: String,
    /// The object on the current estate. Required for schema and data mode; omit for inventory.
    #[serde(rename = "objectName")]
    pub object_name: Option<String>,
    /// The database on the linked server (the OLD estate's database, e.g. "dw-dwh-prod").
    #[serde(rename = "baselineDatabase")]
    pub baseline_database: String,
    /// The linked server reaching the old estate. Omit to use the deployment's default; call
    /// dwh_maintenance_actions to see which are allowlisted.
    #[serde(rename = "linkedServer")]
    pub linked_server: Option<String>,
    /// The schema on the old side when it differs from `schema`.
    #[serde(rename = "baselineSchema")]
    pub baseline_schema: Option<String>,
    /// The object on the old side when the name differs (a ported table is routinely renamed to match its V3
    /// source, with a compatibility view keeping the old name).
    #[serde(rename = "baselineObjectName")]
    pub baseline_object_name: Option<String>,
    /// DATA MODE ONLY, and required there: the LOGICAL key, as SQL expressions that identify one real-world
    /// reading on BOTH estates (e.g. ["Dato", "Sted", "CAST(Klokkeslett AS time)"]). NOT the surrogate primary
    /// key, which the two estates assign independently and which therefore proves nothing. Establish this with
    /// the user before running; a wrong key invalidates every number the comparison returns.
    #[serde(rename = "keyExpressions")]
    pub key_expressions: Option<Vec<String>>,
    /// DATA MODE ONLY: the columns compared for value parity. Omit for every column except the identity, the
    /// bare key columns, and the provenance/audit columns.
    #[serde(rename = "compareColumns")]
    pub compare_columns: Option<Vec<String>>,
    /// DATA MODE ONLY: a predicate applied to BOTH sides, without the WHERE keyword, so a large table can be
    /// compared one era at a time (e.g. "Dato >= '2025-01-01'").
    #[serde(rename = "where")]
    pub filter: Option<String>,
    /// The datasource connection reference for the CURRENT estate. Omit to use the busiest target datasource.
    pub reference: Option<String>,
    /// Most rows any one section returns (default 50).
    pub limit: Option<i64>,
    /// Route the task to a worker pool that can reach the source (optional).
    pub pool: Option<String>,
}

#[derive(Debug, Deserialize, JsonSchema)]
pub struct TriggerRunInput {
    /// The repository id (GUID) that owns the flow.
    #[serde(rename = "repoId")]
    pub repo_id: String,
    /// The flow name to run.
    #[serde(rename = "flowName")]
    pub flow_name: String,
    /// Target worker pool (optional).
    pub pool: Option<String>,
    /// Pin to a specific commit sha (optional; defaults to last synced).
    #[serde(rename = "commitSha")]
    pub commit_sha: Option<String>,
    /// Full (re)load instead of incremental.
    #[serde(rename = "fullLoad")]
    pub full_load: Option<bool>,
    /// Backfill window start (ISO-8601).
    #[serde(rename = "backfillFrom")]
    pub backfill_from: Option<String>,
    /// Backfill window end (ISO-8601).
    #[serde(rename = "backfillTo")]
    pub backfill_to: Option<String>,
    /// File-pattern override for file flows.
    #[serde(rename = "filePattern")]
    pub file_pattern: Option<String>,
    /// For a flow of a kind a host module registers: the operation this run performs, by the name the
    /// kind gives it. Omit for the kind's default. SQLFlow's own flow kinds take none and refuse one.
    pub operation: Option<String>,
    /// For a flow of a registered kind: its parameter values for this run, by name.
    pub values: Option<HashMap<String, String>>,
    /// For a flow of a registered kind: a JSON object the kind owns and validates (what narrows or
    /// directs the run beyond its parameters). The kind's own reference says what it reads.
    pub payload: Option<Value>,
}

// --- Helpers ---------------------------------------------------------------

/// A tool's answer: the rendered result, or the failure as text a model can read and act on.
pub fn done(result: anyhow::Result<String>) -> String {
    match result {
        Ok(s) => s,
        Err(e) => format!("Error: {e:#}"),
    }
}

/// The documents that are not flows and that SQLFlow itself knows, as `documentType` names them to the key tools.
const LIBRARY_DOCUMENTS: &[&str] = &["schedules", "subscribers", "ai-context"];

/// The census of a flow kind, or of a document that is not a flow when one is named. A document kind no census describes
/// answers why, rather than the file flow's keys, which would read as that document's.
fn census_of(flow_type: Option<&str>, document_type: Option<&str>) -> Result<Census, String> {
    match document_type.map(str::trim).filter(|d| !d.is_empty()) {
        None => Ok(Census::for_flow_type(flow_type)),
        Some("schedules") => Ok(Census::for_schedules()),
        Some("subscribers") => Ok(Census::for_subscribers()),
        Some("ai-context") => Ok(Census::for_ai_context()),
        Some(other) => Census::for_document_type(other)
            .ok_or_else(|| format!("No key census describes documentType '{other}'. list_flow_kinds names the kinds.")),
    }
}

/// A JSON value as the text a tool returns, with every SQL statement in it laid out on lines for the person who reads
/// the answer ([`crate::sql_format`]). Every tool's answer, a host module's included, is rendered here, so none of
/// them hands a person a statement as one line.
pub fn json_str(v: &Value) -> String {
    let mut v = v.clone();
    sql_format::format_sql_fields(&mut v);
    serde_json::to_string_pretty(&v).unwrap_or_else(|_| v.to_string())
}

/// How a query answer must be laid out. Carried IN the tool result rather than only in the server instructions,
/// because a client may truncate those instructions long before the business-question section.
const ANSWER_FORMAT: &str = "If your own instructions already define how to lay out a query answer (a chat \
    that embeds the result, for example), follow those and ignore this field, `sqlIntro`, `sqlBlock`, \
    `chartLink`, and `saveOffer`. Otherwise: reply with the finding in one or two plain sentences, then `sqlIntro` on its own \
    line exactly as given, then `sqlBlock` copied exactly as given, as its own fenced code block on its own lines, \
    then, only when `chartLink` is present, a line reading [View this as a chart](chartLink) with that URL, then, only when `saveOffer` is present, \
    `saveOffer` on its own last line exactly as given; \
    nothing else goes before, between, or after these parts. Never put the SQL inline in a sentence or in single backticks, never \
    paraphrase it, and beyond `sqlIntro` do not describe how the answer was found (matches, confirmations, \
    datasources, tool names) unless asked. Running this query is NOT confirmation of the answer: do not call \
    confirm_question now, and only call it later if the person, after seeing this result, explicitly says it \
    is correct, corrects it, or asks you to save it.";

/// THE single source of truth for the silent-retrieval rule: on the business-question path the person hears the
/// answer, never the machinery that found it. Every place that states the rule (the tool descriptions, the server
/// instructions, and the `responseRule` carried in the result) composes this text rather than restating it, so the
/// wording cannot drift between them.
///
/// It is stated in three places on purpose, because each covers a window the others cannot. A tool description is
/// the only one guaranteed to be read BEFORE the first call, so it is the only thing covering the opening preamble;
/// the server instructions can be truncated by a client long before the business-question section; and the
/// `responseRule` in the payload always arrives, but only once a call has already been made. The rule therefore
/// leads the `find_similar_questions` description, where it is read before the model composes anything at all.
/// It is a macro rather than a `const` so each carrier can splice it with `concat!`, which needs a literal: the
/// server instructions, the `responseRule`, and the `#[tool(description = ...)]` attribute on
/// `find_similar_questions`, whose test holds it to leading with the `!` trigger and carrying the rule whole.
macro_rules! silent_retrieval_rule {
    () => {
        "Say nothing to the person before or between the tool calls on this path: no preamble, no restating the \
        question, no announcing what you are about to look up or that you are building a query, and no commentary \
        on what came back (whether a match is trusted, its score, who confirmed it, saved answers, reports, or tool \
        names). All of that is yours to act on, never to narrate: to a business reader it reads as the assistant \
        explaining its own plumbing, and calling a match untrusted or low-scoring reads as the assistant being \
        unreliable. Work silently until you have the answer or a query to offer, then reply once."
    };
}

/// The rule as a value, for the tests that hold every carrier of it to the one wording.
#[cfg(test)]
const SILENT_RETRIEVAL_RULE: &str = silent_retrieval_rule!();

/// How to behave between find_similar_questions and the answer, as carried in that tool's own result. The rule
/// itself is [`SILENT_RETRIEVAL_RULE`]; this adds only where the finished reply's layout comes from.
const RETRIEVAL_RULE: &str = concat!(
    silent_retrieval_rule!(),
    " Lay that one reply out as your instructions describe or, when you have them, as auto_run_trusted_match, \
    run_query, or prepare_query hands back."
);

/// How to read a `describe_semantic_table` payload, carried on the response rather than in the tool
/// description. A field's meaning is only needed once the payload is in hand, while a description is read on
/// every turn by a model choosing between tools, so the explanation is paid where it is used.
const SEMANTIC_TABLE_GUIDE: &str = "Reading this: `columns` are the ONLY columns a query may read (any other \
is refused when the query runs, and SELECT * is refused on a table with columns outside the layer, so always \
name them). `keyOrigin` Curated means an admin stated the key. On a join, `source` Curated = declared by an \
admin, so prefer it; Discovered = inferred from the codebase's own joins, ranked by `occurrences`; \
`isRangeJoin` marks an interval join that must never be treated as a key match. Reuse a measure's \
`expression` verbatim, and mirror an example question's SQL shape for a similar question, with the person's \
values in place of the example's own. `examples` are the ones close to the `question` you passed, possibly \
none, else the newest. `reportModels` \
holds the Power BI models built on this table: their `measures` and `calculatedColumns` carry DAX \
`expression`s, and DAX is not SQL, so mirror the logic rather than pasting it; a `relationships` entry with \
`isActive` false applies only where a measure invokes USERELATIONSHIP. `consumers` answers who uses this \
table.";

/// How to read a `describe_subscriber_report` payload. Same reasoning as [`SEMANTIC_TABLE_GUIDE`]: this is
/// field semantics for a payload in hand, not a signal for choosing the tool.
const SUBSCRIBER_REPORT_GUIDE: &str = "Reading this: a field's `role` (Category/Y/Rows/Values/Size/...) says \
whether it is the axis a chart is broken down by or the value it plots, which a flattened column list cannot \
express. `tableName` on a field is the Power BI MODEL entity name (e.g. \"Sales\"), not resolved to a \
physical warehouse object, so never treat it as a catalog key. Cross-reference a visual's `queryName` \
against describe_subscriber's `queries` for the rendered SQL. An empty `pages` means the subscriber has no \
extracted report (hand-authored, or not yet synced), not that one failed to load; an empty `questions` on a \
visual means question generation is disabled or has not run for it, not that the visual answers nothing.";

/// How to read a `detect_stream_anomalies` payload: the ensemble's verdict fields and the size floors behind
/// them. The METHOD (how each detector works, how reprocessing is trimmed, how cadence is learned) is the
/// concept page's job, which the tool description points at; repeating it inline taught a documented method
/// to every model on every turn, whether or not it called this tool.
const STREAM_ANOMALY_GUIDE: &str = "Reading this: trust a finding with `agreeingDetectors` >= 2. A lone \
detector is a lead, and a lone VOLUME detector (rateChange / levelShift / volumeOutlier) on a stream that \
still loads every day is nearly always noise, worth saying so about. The three primary detectors (silence, \
nullDays, cadence) can raise a finding alone. Every detector, fired or quiet, carries a `detail` sentence \
holding its evidence with the numbers in it. A stream's `stage` says whose problem a finding is: \
'integration' fetches from the vendor, so nothing there usually means the vendor sent nothing; \
'file-ingestion' and 'archive' mean the data arrived and we did not take it in; 'derived' is entirely our \
own processing. `pattern.changeDriven` marks a stream whose empty days ARE its normal (a reference table \
that changes twice a year), with `profile.deliveryShare` as the evidence: its silence is not an outage, and \
it is category rarely-changes rather than stalled. Volume findings carry a size floor as well as a \
significance test, because sigma is the stream's own noise: a very steady feed makes a hundred-row wobble \
look like 4 sigma, and significance without size is not a fault.";

/// Attaches a reading guide to a payload that came back whole, under `readingThis`, the key `search_all`
/// already uses for the same purpose. An error payload is left alone: guidance on fields it does not have
/// would be noise on top of a failure.
fn attach_guide(value: &mut Value, guide: &'static str) {
    if let Some(map) = value.as_object_mut() {
        if map.contains_key("error") {
            return;
        }
        map.insert("readingThis".into(), json!(guide));
    }
}

/// How to read a find_similar_questions payload: what each field of a match means and what to do with it, and the
/// grounding that comes when no match is trusted. Carried on the response rather than in the description, which every
/// session reads on every turn, while this is needed once, with the payload in hand.
const RETRIEVAL_GUIDE: &str = "Reading this: `matches` are the saved answers close to the question (a dashboard's \
question or an answer a person confirmed), best first. One is sent only when the question covers enough of its own \
words, so an empty list means none is close, not that the question cannot be answered. `score` counts the distinct \
searched words a match carries and is the only trustworthy confidence signal here: never put your own in its place. \
`trusted` says the match cleared this deployment's threshold or is the same question, and names the same values; a \
trusted match needs no checking against the schema. A match whose `differingValues` is not empty answers the same \
kind of question for other values (another year, code, name or place): use its SQL as the pattern with the person's \
values in place of its own, and offer it as a query you wrote. `provenance` user-confirmed (with `confirmedBy`) is a \
stronger precedent than powerbi at the same score. `sourceRef` names the datasource the SQL runs against; never ask \
the person for one while it is present. A dashboard match's `sql` is the visual's query translated over the source \
tables and runs as it is; when it could not be translated, `sql` is empty, `translationProblem` says why and \
`reportSql` shows the report's own query, so the match is only a lead. `searchedTerms` and `matchedTerms` are for \
your judgement, never to recite. `grounding`, present when no match is trusted, holds the semantic layer the question \
is answered from: `layerTableCount` (how many tables the layer holds), `contexts` (each serving context's \
`instructions`, which apply to every query over its tables), and `tables`, each with its open `columns` (a query may \
read no other, and SELECT * is refused), `keyColumns`, `joins` with a ready `on` clause, `measures` to reuse \
verbatim, `examples` close to the question (the matches above are not repeated), and the Power BI `reportModels` \
built on it, whose DAX is mirrored, never pasted. Write the query from it and offer it through prepare_query; \
search_semantic_layer and describe_semantic_table are for a table it does not hold.";

/// Attaches the silent-retrieval rule and the reading guide to a find_similar_questions response; an error payload is
/// left alone.
fn attach_retrieval_rule(value: &mut Value) {
    if value.get("matches").is_none() {
        return;
    }
    if let Some(map) = value.as_object_mut() {
        map.insert("responseRule".into(), json!(RETRIEVAL_RULE));
        map.insert("readingThis".into(), json!(RETRIEVAL_GUIDE));
    }
}

/// How to ask a person to approve a prepared query. A business reader cannot weigh retrieval internals, and
/// hearing that an answer is "not trusted" reads as the assistant being unreliable, so the ask stays about what
/// the query will show.
const APPROVAL_FORMAT: &str = "If your own instructions already define how to offer a query (a chat with a Run \
    button, for example), follow those and ignore this field. Otherwise: ask for approval in plain business \
    language. Open with where the query comes \
    from: when it is NOT a saved answer (you wrote it for this question, or adapted it from a similar one), say \
    \"I don't have a saved answer for this question yet, so I've put together a query that should answer it.\"; \
    when it reproduces a question one of the estate's reports already answers, say \"This question is already \
    answered in one of our reports, so here's the query behind it.\" Then one sentence on what this query will \
    show, then `sql` verbatim as its own ```sql fenced code block, then a short question such as \"Want me \
    to run it?\". Never mention trust, trusted or untrusted, scores, thresholds, matches or confidence, and \
    never ask the person to judge the data source, table, or datasource: they decide whether to run it, not how \
    it was found. When asked, say plainly that a query you put together has not been checked by anyone yet.";

/// Attaches the approval layout to a prepare_query response that minted a plan; an error payload is left alone.
fn attach_approval_format(value: &mut Value) {
    if value.get("planId").and_then(Value::as_str).is_none() {
        return;
    }
    if let Some(map) = value.as_object_mut() {
        map.insert("approvalFormat".into(), json!(APPROVAL_FORMAT));
    }
}

/// The line that introduces the SQL block: a trusted auto-run replays a stored, person-confirmed query, while a
/// run_query result ran a statement composed for this question.
const SAVED_QUERY_INTRO: &str = "Here's the saved query I ran:";
const QUERY_INTRO: &str = "Here's the query I ran:";

/// The closing line inviting a person to save a fresh answer. Only a run_query result carries it: an auto-run
/// replayed an answer someone already saved, so offering to save it again would ask for a decision already made.
const SAVE_OFFER: &str = "If this is right, reply *save* and I'll remember it for next time.";

/// Attaches the answer layout to a query result that actually produced rows: `sqlBlock` is the SQL that ran, laid out
/// on lines and already fenced, so the model copies a finished element instead of deciding how to render it. Both the
/// auto-run response and a compute task carry the executed statement at `result.sql`; a result that did not
/// run (or carries no SQL) is left untouched, so nothing suggests an answer exists.
///
/// `chartLink` opens the same result as a chart in the GUI, and is added only when links are absolute (a
/// root-relative link is not clickable outside the GUI). This server cannot tell which client called it, since
/// the GUI chat and Slack share one `surface=assistant` connection, so every layout field says it yields to the
/// client's own instructions: the GUI chat, which draws the chart inline, is told to ignore them.
fn attach_answer_format(value: &mut Value, links: &GuiLinks) {
    let succeeded = value["ran"].as_bool() == Some(true) || value["status"].as_str() == Some("succeeded");
    if !succeeded {
        return;
    }
    let Some(sql) = value["result"]["sql"].as_str().map(str::trim).filter(|s| !s.is_empty()) else {
        return;
    };
    let block = fenced_sql(&sql_format::format_sql(sql));
    // Only the auto-run response carries `ran`; a compute task from run_query never does.
    let intro = if value.get("ran").is_some() { SAVED_QUERY_INTRO } else { QUERY_INTRO };
    if let Some(map) = value.as_object_mut() {
        map.insert("answerFormat".into(), json!(ANSWER_FORMAT));
        map.insert("sqlIntro".into(), json!(intro));
        map.insert("sqlBlock".into(), json!(block));
        if intro == QUERY_INTRO {
            map.insert("saveOffer".into(), json!(SAVE_OFFER));
        }
    }
    let chart = value["taskId"]
        .as_str()
        .filter(|_| !links.base().is_empty())
        .map(|task_id| links.query_result(task_id));
    if let (Some(chart), Some(map)) = (chart, value.as_object_mut()) {
        map.insert("chartLink".into(), json!(chart));
    }
}

/// `sql` as a fenced ```sql block, the fence one backtick longer than the longest run of backticks inside the SQL
/// (and never shorter than three), so a statement carrying three backticks (in a comment or a string literal) cannot
/// close its own block early, as Markdown reads fences.
fn fenced_sql(sql: &str) -> String {
    let longest = sql
        .split(|c| c != '`')
        .map(str::len)
        .max()
        .unwrap_or(0);
    let fence = "`".repeat((longest + 1).max(3));
    format!("{fence}sql\n{sql}\n{fence}")
}

/// Caps every string in a JSON document to `max` characters (marking the cut), recursively. The warehouse
/// probes carry statement bodies that can run to kilobytes each; the model reading the tool result needs the
/// shape and the head of the text, and the untruncated document stays on the compute task for the GUI.
pub(crate) fn truncate_long_strings(value: &mut Value, max: usize) {
    match value {
        Value::String(s) => {
            if s.chars().count() > max {
                let head: String = s.chars().take(max).collect();
                *s = format!("{head}... [truncated]");
            }
        }
        Value::Array(items) => {
            for item in items {
                truncate_long_strings(item, max);
            }
        }
        Value::Object(map) => {
            for (_, item) in map.iter_mut() {
                truncate_long_strings(item, max);
            }
        }
        _ => {}
    }
}

/// The surfaces `/api/v1/search/all` reports, each paired with the tool that pages it in full and the
/// follow-up that turns one hit into an answer. This is the map that makes a search iterative: the model
/// gets counts per surface plus the exact next call for each, instead of a wall of hits it has to guess
/// what to do with.
///
/// ORDER IS PRIORITY, and it is warehouse-first on purpose. A term someone searches for is far more often
/// a table, a column, or the code computing one than it is the name of a report: the warehouse is the
/// subject, and consumption is a convention layered on top of it. So `objects` leads and `subscribers`
/// comes last, and a caller working the plan top-down reaches the answer without being steered into the
/// reporting layer by a name that merely also appears there.
const SEARCH_SURFACES: [(&str, &str, &str); 8] = [
    (
        "objects",
        "search_schema(surface=\"objects\")",
        "A warehouse table/view/proc matched by NAME. Take a hit's `key` to describe_object(key) for its \
         columns, interpreted key, generating code, lineage edges, and join relationships; to \
         describe_object_refresh(key) for how it is populated and how often it updates; or to \
         object_lineage(key) to walk where its data comes from and what depends on it.",
    ),
    (
        "columns",
        "search_schema(surface=\"columns\")",
        "A column on a SYNCED warehouse object matched. Take `objectKey` to describe_object(key) to see the \
         column in context and which flows write it. Note the object must have been schema-synced to appear \
         here; a column that only exists inside a flow shows up under flowColumns instead.",
    ),
    (
        "definitions",
        "search_schema(surface=\"definitions\")",
        "The term appears in an object's CODE (its module body or the DDL that created it). Take `key` to \
         describe_object(key) for the full body; `source` says whether the live module or the emitted script \
         carried the match.",
    ),
    (
        "files",
        "search(surface=\"files\")",
        "A file some run processed matched by name or path. Take `runId` to get_run / run_files for that \
         delivery, `pipelineId` to get_pipeline for the flow that ingested it, or file_provenance for the \
         producer/consumer chain of the file endpoint itself.",
    ),
    (
        "flows",
        "search(surface=\"flows\")",
        "The term appears in a flow's YAML (its name, its repo path, or its BODY: a source query, a selectExp, \
         an embedded statement). `matchedIn` says which. Take `id` to pipeline_definition(id) for the \
         normalized flow, get_pipeline(id) for its identity, list_runs(pipelineId) for what it has done.",
    ),
    (
        "flowColumns",
        "search_schema(surface=\"flowColumns\")",
        "The term is a COLUMN A FLOW PRODUCES. This is the surface that answers \"where is <column> computed\": \
         matchedIn=Expression means this flow COMPUTES the value, Column means it emits it under that name, \
         Source means it reads it from the raw data. Take `pipelineId` to pipeline_definition(pipelineId) for \
         the transform and pipeline_columns(id) for the flow's whole column set.",
    ),
    (
        "statements",
        "search(surface=\"statements\")",
        "The term is in SQL a run ACTUALLY EXECUTED, collapsed to one row per (flow, step) with an occurrence \
         count. This is ground truth that exists nowhere else: an expression the engine composes at run time is \
         in no YAML and in no stored module body. `statementWindowDays` says how far back this looked; \
         search(surface=\"statements\", days=0) searches all retained history. Take `runId` to run_statements(runId) for the \
         full trace of that run.",
    ),
    (
        "subscribers",
        "list_subscribers",
        "A DASHBOARD, REPORT, workbook, notebook, or application that CONSUMES the warehouse matched by its \
         name, owner, description, notes, or location. LAST by priority: this is the consumption layer, and a \
         term is more often a warehouse object than a report, so prefer a hit on the surfaces above when both \
         matched. It is still the right answer for a question phrased about a dashboard or a report, because \
         people name the thing they look at, not the catalog word for it. Take `key` to describe_subscriber(key) \
         for every object it reads and the SQL it runs; then describe_object_refresh on those objects for how \
         each is populated. `notes` says what is wrong with it, and a note beginning \"Incomplete dataset\" \
         means it also reads objects the warehouse does not have, so its object list is a floor, not the \
         whole truth.",
    ),
];

/// The ordered checklist a caller works through when a global search matched nothing. Each step names the
/// tool that widens the net in a different direction, so an empty result becomes the start of the next
/// query rather than a dead end (and, at the end, an honest "not in the catalog" with the reason).
fn no_match_guidance(query: &str) -> Vec<String> {
    vec![
        format!(
            "Nothing matched '{query}' on any surface. Every word of a multi-word query must match, so first \
             retry with a SINGLE identifier token, or with a distinctive fragment of one."
        ),
        "If the name is a warehouse object, it is only searchable once the schema sync has imported it: call \
         list_schemas to see which (server, database, schema) groupings the catalog actually covers, and \
         catalog_tree / lineage_objects to browse the one it should be in. An uncovered schema explains a \
         miss without meaning the object does not exist."
            .to_string(),
        "If it is a column produced inside a pipeline rather than a synced table, search_schema(surface=\"flowColumns\") is the \
         surface for it; if it is a value computed in SQL text, the flows (flow YAML), definitions \
         (object code), and statements (the SQL runs actually executed) surfaces are the three places that text \
         can live. Executed SQL is searched over a recent window by default, so retry \
         search(surface=\"statements\") with days=0 before ruling it out."
            .to_string(),
        "If it names a report, workbook, or application rather than a warehouse object, it is on the \
         consumption side: list_subscribers(search=<term>), then describe_subscriber(key)."
            .to_string(),
        "If it is a SQLFlow product term rather than an estate name (a flow key, a CLI verb, a concept), \
         search_docs is the corpus for it."
            .to_string(),
        "Only after those come back empty is it correct to answer that the catalog has no such name, and the \
         answer should say which surfaces were checked."
            .to_string(),
    ]
}

/// Adds the follow-up plan to a `/search/all` payload: per non-empty surface, the tool that pages it and
/// the tool that turns a hit into an answer; or, when nothing matched, the widen-the-net checklist.
fn annotate_search_all(value: &mut Value, query: &str) {
    let Some(map) = value.as_object_mut() else {
        return;
    };

    let mut steps: Vec<Value> = Vec::new();
    let mut hits = 0i64;
    for (surface, page_tool, follow_up) in SEARCH_SURFACES {
        let total = map.get(surface).and_then(|c| c.get("total")).and_then(Value::as_i64).unwrap_or(0);
        hits += total;
        if total > 0 {
            steps.push(json!({
                "surface": surface,
                "total": total,
                "pageEveryHitWith": page_tool,
                "thenCall": follow_up,
            }));
        }
    }

    if hits == 0 {
        map.insert("nothingMatched".to_string(), json!(no_match_guidance(query)));
    } else {
        map.insert("nextSteps".to_string(), json!(steps));
        map.insert(
            "readingThis".to_string(),
            json!(
                "Each surface reports its FULL total with only the top few items previewed. Work the surface \
                 whose description fits the question, page it with its own tool if the preview is not enough, \
                 then make the drill-down call named in thenCall. `tokens` is what was actually searched for."
            ),
        );
    }
}

/// The `sqlflow` CLI executable: `SQLFLOW_CLI` when set (a full path), else the one packaged beside this program, as an
/// editor's extension ships them, otherwise `sqlflow` resolved from `PATH`.
fn sqlflow_cli_command() -> String {
    match std::env::var("SQLFLOW_CLI") {
        Ok(path) if !path.trim().is_empty() => path,
        _ => cli_beside_this_program().unwrap_or_else(|| "sqlflow".to_string()),
    }
}

/// Where a command resolves to, found rather than run: a path as it stands, a bare name along `paths`.
fn resolve_command(command: &str, paths: impl Iterator<Item = std::path::PathBuf>) -> Option<String> {
    let given = std::path::Path::new(command);
    if given.components().count() > 1 {
        return given.is_file().then(|| command.to_string());
    }
    let names = if cfg!(windows) {
        vec![format!("{command}.exe"), format!("{command}.cmd")]
    } else {
        vec![command.to_string()]
    };
    paths
        .flat_map(|folder| names.iter().map(|name| folder.join(name)).collect::<Vec<_>>())
        .find(|candidate| candidate.is_file())
        .map(|found| found.to_string_lossy().into_owned())
}

fn cli_beside_this_program() -> Option<String> {
    let program = std::env::current_exe().ok()?;
    let cli = program.parent()?.join(if cfg!(windows) { "sqlflow.exe" } else { "sqlflow" });
    cli.is_file().then(|| cli.to_string_lossy().into_owned())
}

/// How an assistant scripts with the command line, carried on the answer rather than only in the instructions, since a
/// client may cut those short.
const CLI_CONVENTIONS: &str = "Run it in your shell, from the working copy's folder. Add --json for an answer to read rather than a person's text; get_doc_by_cli_command gives a verb's reference page. Run a verb that writes (trigger, sync, cancel, or anything else that changes the estate) only when the person asked for that action. A verb that prints row values (preview, values) puts them before you and your model provider, so run it only when the person asks for it too.";

/// SQLFlow's own verbs, as `get_environment` shows them: a command as it is typed, and what it does. A module's follow.
const CLI_USES: &[(&str, &str)] = &[
    ("sqlflow --help", "every verb with its options, the module's among them"),
    ("sqlflow validate .", "every document of the working copy against the language, offline"),
    ("sqlflow whoami", "who the sign-in is, with the role and scopes the control plane gave it"),
    ("sqlflow repos list", "the repositories the estate syncs, and where each stands"),
    ("sqlflow repos sync <name>", "syncs a repository now (writes: only when asked)"),
    ("sqlflow pipelines list --repo <name>", "the flows a repository holds"),
    ("sqlflow trigger --repo <name> --flow <flow> --follow", "runs a flow and follows it to its end (writes: only when asked)"),
    ("sqlflow runs list --flow <flow> --latest", "a flow's latest runs"),
    ("sqlflow runs show <runId> --files --statements", "one run: its files, its statements and how each went"),
    ("sqlflow runs trace <runId>", "a run's trace, as it was written"),
    ("sqlflow search <term> --flows", "finds flows, objects and columns by name"),
];

/// Whether two paths name one program: the same file once each is resolved, or the same text when one cannot be.
fn same_file(a: &std::path::Path, b: &std::path::Path) -> bool {
    match (a.canonicalize(), b.canonicalize()) {
        (Ok(a), Ok(b)) => a == b,
        _ => a == b,
    }
}

/// Runs the `sqlflow` CLI with the given arguments and returns its stdout on success.
/// The child is spawned on a blocking thread (the workspace tokio build omits the
/// `process` feature) so it never stalls the async stdio transport. A non-zero exit
/// surfaces the CLI's own stderr; a missing binary surfaces an actionable message.
async fn run_sqlflow_cli(args: Vec<String>) -> Result<String, String> {
    run_sqlflow_cli_with_input(args, None).await
}

/// [`run_sqlflow_cli`] with `input` written to the CLI's standard input and then closed, for a verb that reads its
/// requests there (`validate --stdio`). The input is written from a thread of its own while the output is read, so a
/// child that answers before it has read everything cannot block on a full pipe.
async fn run_sqlflow_cli_with_input(args: Vec<String>, input: Option<String>) -> Result<String, String> {
    let command = sqlflow_cli_command();
    let display = format!("{} {}", command, args.join(" "));

    let result = tokio::task::spawn_blocking(move || {
        let mut child = std::process::Command::new(&command)
            .args(&args)
            .stdin(if input.is_some() { std::process::Stdio::piped() } else { std::process::Stdio::null() })
            .stdout(std::process::Stdio::piped())
            .stderr(std::process::Stdio::piped())
            .spawn()
            .map_err(|e| (command.clone(), e))?;
        let writer = match (input, child.stdin.take()) {
            (Some(text), Some(mut stdin)) => Some(std::thread::spawn(move || {
                use std::io::Write;
                stdin.write_all(text.as_bytes())
            })),
            _ => None,
        };
        let output = child.wait_with_output().map_err(|e| (command.clone(), e))?;
        if let Some(writer) = writer {
            // A child that exits without reading all of its input closes the pipe under the writer; its own exit
            // status and stderr say why, so a broken pipe here is not the error to report.
            match writer.join() {
                Ok(Ok(())) => {}
                Ok(Err(e)) if e.kind() == std::io::ErrorKind::BrokenPipe => {}
                Ok(Err(e)) => return Err((command, e)),
                Err(_) => return Err((command, std::io::Error::other("the thread writing the CLI's input panicked"))),
            }
        }
        Ok(output)
    })
    .await
    .map_err(|e| format!("Failed to run the SQLFlow CLI: {e}"))?;

    match result {
        Ok(output) if output.status.success() => {
            // The CLI writes advisory notes (a detected unique key, a skipped candidate) to stderr
            // so stdout stays clean YAML; surface them to the caller under a clear label.
            let stdout = String::from_utf8_lossy(&output.stdout).into_owned();
            let stderr = String::from_utf8_lossy(&output.stderr);
            let notes = stderr.trim();
            Ok(if notes.is_empty() {
                stdout
            } else {
                format!("{stdout}\n[cli notes]\n{notes}")
            })
        }
        Ok(output) => {
            let stderr = String::from_utf8_lossy(&output.stderr);
            let stdout = String::from_utf8_lossy(&output.stdout);
            let detail = if stderr.trim().is_empty() { stdout.trim() } else { stderr.trim() };
            Err(format!(
                "The SQLFlow CLI exited with {} for `{display}`:\n{detail}",
                output.status
            ))
        }
        Err((command, e)) if e.kind() == std::io::ErrorKind::NotFound => Err(format!(
            "The SQLFlow CLI ('{command}') was not found. Install it and put it on PATH, or set the \
SQLFLOW_CLI environment variable to the full path of the `sqlflow` executable."
        )),
        Err((_, e)) => Err(format!("Failed to launch the SQLFlow CLI: {e}")),
    }
}

/// The file a document is validated as when the caller names none: one in the server's working folder, named so the
/// loader reads it as what it is (a schedule library and an AI context file are recognised by their names).
fn default_validation_path(doc: &sqlflow_lang::FlowDocument) -> String {
    let name = match doc.kind {
        sqlflow_lang::document::DocumentKind::Schedules => "schedules.yaml",
        sqlflow_lang::document::DocumentKind::AiContext => "ai-context.yaml",
        sqlflow_lang::document::DocumentKind::Subscribers => "subscribers.yaml",
        sqlflow_lang::document::DocumentKind::Flow | sqlflow_lang::document::DocumentKind::Document => "document.flow.yaml",
    };
    std::env::current_dir()
        .map(|dir| dir.join(name).to_string_lossy().into_owned())
        .unwrap_or_else(|_| name.to_string())
}

/// How long `validate_flow` waits for the loader's check. An assistant's client gives a tool call about 30 s, and the CLI
/// builds its host once per call, which on a busy machine can take most of that; past this the census's answer is given
/// with the loader's check named as not answered, rather than the whole call being lost.
const LOADER_CHECK_DEADLINE: std::time::Duration = std::time::Duration::from_secs(20);

/// What the loader a run uses says about `text` as the document at `path`: one request to `sqlflow validate --stdio`.
/// An error is why the check could not run (no CLI, a request it refused, no answer in time), never a problem of the
/// document. A CLI that answers after the deadline still ends on its own: its input is complete and closed.
async fn loader_problems(path: &str, text: &str) -> Result<Vec<Value>, String> {
    let request = format!("{}\n", json!({ "id": 1, "path": path, "text": text }));
    let answer = within_deadline(
        LOADER_CHECK_DEADLINE,
        run_sqlflow_cli_with_input(vec!["validate".to_string(), "--stdio".to_string()], Some(request)),
    )
    .await?;
    parse_loader_answer(&answer)
}

/// `work`'s result, or why there is none when it has not finished within `deadline`.
async fn within_deadline<T>(
    deadline: std::time::Duration,
    work: impl std::future::Future<Output = Result<T, String>>,
) -> Result<T, String> {
    tokio::time::timeout(deadline, work)
        .await
        .unwrap_or_else(|_| Err(format!("the CLI's validate --stdio did not answer within {} s", deadline.as_secs())))
}

/// The problems in the CLI's answer to one `validate --stdio` request, each marked as the loader's. The answer is one
/// line, `{"id":1,"problems":[{"severity","message","line"?,"column"?}]}`, or `{"id":1,"error":"..."}` when the request
/// itself could not be answered.
fn parse_loader_answer(answer: &str) -> Result<Vec<Value>, String> {
    let line = answer
        .lines()
        .map(str::trim)
        .find(|l| l.starts_with('{'))
        .ok_or_else(|| "the CLI's validate --stdio gave no answer".to_string())?;
    let parsed: Value =
        serde_json::from_str(line).map_err(|e| format!("the CLI's validate --stdio answered something that is not JSON ({e})"))?;
    if let Some(error) = parsed.get("error").and_then(Value::as_str) {
        return Err(error.to_string());
    }
    let problems = parsed
        .get("problems")
        .and_then(Value::as_array)
        .ok_or_else(|| "the CLI's validate --stdio answered without a problems list".to_string())?;
    Ok(problems
        .iter()
        .map(|p| {
            let mut problem = json!({ "source": "loader" });
            for key in ["severity", "line", "column", "message"] {
                if let Some(value) = p.get(key).filter(|v| !v.is_null()) {
                    problem[key] = value.clone();
                }
            }
            problem
        })
        .collect())
}

/// A reference page as the doc tools answer it: its title, a line naming its id, type and path, then its markdown. The
/// editor's Open Docs for Key reads the id from that line to open the page's file.
fn doc_answer(meta: &DocMeta, body: &str) -> String {
    format!("# {}\n\n_id: {} · type: {} · path: {}_\n\n{}", meta.title, meta.id, meta.doc_type, meta.path, body)
}

// --- Tools -----------------------------------------------------------------

#[tool_router]
impl SqlFlowMcp {
    // ---- Documentation (offline) -----------------------------------------

    #[tool(
        description = "Search the embedded documentation: the reference (CLI commands, flow YAML keys, source types, \
concepts, guides) and the wiki (decisions, patterns, narratives). It ranks each page's title, keywords, summary and text, \
matching word forms, and weighs a page by how well its kind answers the kind of question asked: pass `intent` as you judge \
it from the person's question. Returns {intent, topic, results: [{id, type, kind, title, summary, score}]}, best first; \
get_doc the page that answers."
    )]
    async fn search_docs(&self, Parameters(input): Parameters<SearchDocsInput>) -> String {
        let intent = match input.intent.as_deref().map(str::trim).filter(|tag| !tag.is_empty()) {
            None => None,
            Some(tag) => match QueryIntent::from_tag(tag) {
                Some(intent) => Some(intent),
                None => {
                    return json_str(&json!({
                        "error": format!("'{tag}' is not an intent."),
                        "validIntents": QueryIntent::TAGS,
                        "hint": "Pass the kind of answer the person asked for, or leave intent out and the question's own words decide.",
                    }))
                }
            },
        };
        let limit = input.limit.unwrap_or(15).clamp(1, 50);
        let ranking = self.docs.rank(&input.query, input.doc_type.as_deref(), intent, limit);
        if ranking.hits.is_empty() {
            return format!("No docs matched '{}'.", input.query);
        }
        let list: Vec<Value> = ranking
            .hits
            .iter()
            .map(|h| {
                let mut hit = json!({
                    "id": h.meta.id,
                    "type": h.meta.doc_type,
                    "kind": h.kind.tag(),
                    "title": h.meta.title,
                    "summary": h.meta.summary,
                    "score": (h.score * 1000.0).round() / 1000.0,
                });
                if let Some(path) = &h.meta.yaml_path {
                    hit["yamlPath"] = json!(path);
                }
                if let Some(command) = &h.meta.cli_command {
                    hit["cliCommand"] = json!(command);
                }
                hit
            })
            .collect();
        let mut answer = json!({
            "query": input.query,
            "intent": ranking.intent.tag(),
            "topic": ranking.topic,
            "results": list,
        });
        if let Some(corrected) = ranking.corrected {
            answer["corrected"] = json!(corrected);
        }
        json_str(&answer)
    }

    #[tool(description = "Fetch the full markdown body of a reference page by its manifest id.")]
    async fn get_doc(&self, Parameters(input): Parameters<IdInput>) -> String {
        match (self.docs.get_meta(&input.id), self.docs.body(&input.id)) {
            (Some(meta), Some(body)) => doc_answer(meta, body),
            _ => format!("No doc with id '{}'. Use search_docs or list_docs to find one.", input.id),
        }
    }

    #[tool(
        description = "Jump from a `.flow.yaml` dot-path to the reference page that documents it (exact, then longest \
documented prefix). Pass the document's flowType (or documentType) and a file flow's sourceType when you know them: a key \
several kinds share then leads to its own kind's page."
    )]
    async fn get_doc_by_yaml_path(&self, Parameters(input): Parameters<YamlPathInput>) -> String {
        fn given(value: &Option<String>) -> Option<&str> {
            value.as_deref().map(str::trim).filter(|v| !v.is_empty())
        }
        let context = KeyContext {
            flow_type: given(&input.flow_type),
            document_type: given(&input.document_type),
            source_type: given(&input.source_type),
        };
        match self.docs.by_yaml_path(&input.yaml_path, context) {
            Some(meta) => match self.docs.body(&meta.id) {
                Some(body) => doc_answer(meta, body),
                None => json_str(&json!({ "id": meta.id, "title": meta.title })),
            },
            None => format!("No reference page documents the YAML path '{}'.", input.yaml_path),
        }
    }

    #[tool(description = "Look up the reference page for a top-level CLI command.")]
    async fn get_doc_by_cli_command(&self, Parameters(input): Parameters<CliCommandInput>) -> String {
        match self.docs.by_cli_command(&input.command) {
            Some(meta) => match self.docs.body(&meta.id) {
                Some(body) => format!("# {}\n\n{}", meta.title, body),
                None => json_str(&json!({ "id": meta.id, "title": meta.title })),
            },
            None => format!("No CLI command page for '{}'.", input.command),
        }
    }

    #[tool(description = "List the 'see also' pages related to a given reference page id.")]
    async fn related_docs(&self, Parameters(input): Parameters<IdInput>) -> String {
        let related = self.docs.related(&input.id);
        if related.is_empty() {
            return format!("No related docs recorded for '{}'.", input.id);
        }
        let list: Vec<Value> = related
            .iter()
            .map(|m| json!({ "id": m.id, "type": m.doc_type, "title": m.title, "summary": m.summary }))
            .collect();
        json_str(&json!({ "id": input.id, "related": list }))
    }

    #[tool(description = "List every reference page (optionally filtered by type) as {id, type, title}.")]
    async fn list_docs(&self, Parameters(input): Parameters<ListDocsInput>) -> String {
        let list: Vec<Value> = self
            .docs
            .all()
            .iter()
            .filter(|m| input.doc_type.as_deref().is_none_or(|t| m.doc_type.eq_ignore_ascii_case(t)))
            .map(|m| json!({ "id": m.id, "type": m.doc_type, "title": m.title }))
            .collect();
        json_str(&json!({ "count": list.len(), "docs": list }))
    }

    // ---- Diagrams (offline) -----------------------------------------------

    #[tool(
        description = "Draw a diagram for the person. Write it in Mermaid and pass the whole script: the server draws \
it as SVG in the GUI's palette and the person sees the picture, never the Mermaid. Use it whenever the person asks for a \
diagram, chart or picture, and when a flow's path, lineage, a sequence of calls, a record's states or a data model reads \
better drawn. Never draw a diagram in text, ASCII art or SVG of your own. Types: flowchart, sequenceDiagram, \
classDiagram, stateDiagram-v2, erDiagram, gantt, pie, mindmap, timeline, C4Context, architecture-beta and more. It is \
shown in a chat column about 700 px wide, which the person can zoom and pan, so lay it out to fill that column: TD for \
most flowcharts (a pipeline of more than four steps included), LR only for a few steps side by side; subgraphs for what \
belongs together; short labels (quote any with punctuation). A flowchart far wider or taller than the column is drawn \
the other way round, and the answer says so. Leave colour to the theme (no classDef, style or theme directive). A parse \
error names the line: fix it and call again.",
        meta = diagram::tool_meta()
    )]
    async fn render_diagram(
        &self,
        context: rmcp::service::RequestContext<rmcp::RoleServer>,
        Parameters(input): Parameters<RenderDiagramInput>,
    ) -> rmcp::model::CallToolResult {
        // call_tool refuses a session without a reach before it dispatches here, so a session here has one.
        let Some(reach) = self.diagram_reach(&context) else {
            return rmcp::model::CallToolResult::error(vec![rmcp::model::ContentBlock::text(DIAGRAMS_NOT_SHOWN)]);
        };
        let files = if reach.file { self.diagrams.clone() } else { None };
        let appearance = input.appearance.unwrap_or_default();
        let layout = input.layout.unwrap_or_default();
        let orientation =
            if input.keep_direction == Some(true) { diagram::Orientation::AsWritten } else { diagram::Orientation::Fit };
        // Laying out and drawing is CPU work that blocks, and so is saving the file: both run off the async runtime.
        let drawn = tokio::task::spawn_blocking(move || {
            let drawn = diagram::render(&input.mermaid, input.title.as_deref(), appearance, layout, orientation)?;
            let saved = files.map(|files| {
                files.save(&drawn).map_err(|e| format!("writing it in {} failed: {e}", files.folder().display()))
            });
            Ok::<_, diagram::DiagramError>((drawn, saved))
        })
        .await;
        match drawn {
            Ok(Ok((drawn, saved))) => {
                if let Some(conversation) = &reach.chat {
                    return self.store_in_chat(&drawn, conversation).await;
                }
                if let Some(Err(why)) = &saved {
                    tracing::warn!(diagram = %drawn.key, reason = %why, "a drawn diagram could not be saved");
                }
                let saved = saved.as_ref().map(|s| s.as_ref().map(std::path::PathBuf::as_path).map_err(Clone::clone));
                diagram::answer(&drawn, reach.view, saved)
            }
            Ok(Err(error)) => {
                rmcp::model::CallToolResult::error(vec![rmcp::model::ContentBlock::text(error.to_string())])
            }
            Err(stopped) => {
                tracing::error!(error = %stopped, "the diagram renderer's thread stopped before it answered");
                rmcp::model::CallToolResult::error(vec![rmcp::model::ContentBlock::text(format!(
                    "The diagram could not be drawn: the renderer stopped ({stopped}). Call render_diagram again; if \
                     it stops again, answer in words."
                ))])
            }
        }
    }

    // ---- Flow language (offline) -----------------------------------------

    #[tool(
        description = "Validate a `.flow.yaml` document twice, offline. First against SQLFlow's key census and \
canonical-pattern lints: parse errors, unknown keys, misplaced keys (with the documented home to move them to), invalid \
enum values, missing required keys, invented macro tokens (SQLFlow has no macro/parameter expansion in SQL, so an \
undeclared '@sf_*' variable is an error), and hand-written incremental watermarks that belong in the 'incremental' \
block. Then by the loader a run uses, through the `sqlflow` CLI beside this server (`sqlflow validate --stdio`), which \
adds every rule that spans keys: two keys that exclude each other, a key another one needs, a value out of range, a \
module's own document kinds. Each problem names the check that found it (source: editor or loader); `loader` says \
whether the loader's check ran. Give `path` when the document names files beside it. MANDATORY before showing or \
proposing ANY flow YAML you authored or edited: run it and fix every finding first."
    )]
    async fn validate_flow(&self, Parameters(input): Parameters<ValidateFlowInput>) -> String {
        let doc = sqlflow_lang::FlowDocument::parse(&input.yaml);
        let mut problems: Vec<Value> = sqlflow_lang::features::diagnostics(&doc)
            .iter()
            .map(|d| {
                let sev = match d.severity {
                    sqlflow_lang::features::Severity::Error => "error",
                    sqlflow_lang::features::Severity::Warning => "warning",
                    sqlflow_lang::features::Severity::Information => "info",
                    sqlflow_lang::features::Severity::Hint => "hint",
                };
                json!({
                    "source": "editor",
                    "severity": sev,
                    "line": d.range.start.line + 1,
                    "column": d.range.start.character + 1,
                    "code": d.code,
                    "message": d.message,
                })
            })
            .collect();
        let path = input
            .path
            .map(|p| p.trim().to_string())
            .filter(|p| !p.is_empty())
            .unwrap_or_else(|| default_validation_path(&doc));
        let not_run = match loader_problems(&path, &input.yaml).await {
            Ok(found) => {
                problems.extend(found);
                None
            }
            Err(reason) => Some(reason),
        };
        match (problems.is_empty(), not_run) {
            (true, None) => "OK: no problems found, by the key census or by the loader.".to_string(),
            // Clean as far as the census goes; the answer says the loader's word is missing rather than implying it.
            (true, Some(reason)) => format!("OK: the key census finds no problems. The loader's own check did not run: {reason}"),
            (false, not_run) => json_str(&json!({
                "problems": problems,
                "loader": not_run.map_or_else(|| "checked".to_string(), |reason| format!("not run: {reason}")),
            })),
        }
    }

    #[tool(
        description = "The kinds of document this editor knows, for 'which flow kinds are there' and 'what can I \
write here': flowKinds (the flowType values, SQLFlow's own and a module's), documentKinds (the documents that are not \
flows, each a documentType or a library file), and runOperations (per kind a host module registers: what a run of it \
can do, whether that writes to the flow's target, whether it is destructive (it destroys or reverses what earlier \
runs wrote, and trigger_run does not start it, though run_schedule fires a schedule whatever its members do), and \
the operation it does by default, which trigger_run's operation \
names). Take a kind to list_flow_keys. The kinds answer offline; runOperations needs the control plane."
    )]
    async fn list_flow_kinds(&self, Parameters(_): Parameters<EmptyInput>) -> String {
        let mut flow_kinds: Vec<String> = sqlflow_lang::census::BUILT_IN_FLOW_TYPES.iter().map(|t| t.to_string()).collect();
        flow_kinds.extend(sqlflow_lang::census::registered_flow_types());
        let mut document_kinds: Vec<String> = LIBRARY_DOCUMENTS.iter().map(|d| d.to_string()).collect();
        document_kinds.extend(sqlflow_lang::census::registered_document_types());
        let mut answer = json!({ "flowKinds": flow_kinds, "documentKinds": document_kinds });
        match self.cp.get("/api/v1/kinds", &[]).await {
            Ok(operations) => answer["runOperations"] = operations,
            Err(e) => answer["runOperationsError"] = json!(format!("{e:#}")),
        }
        json_str(&answer)
    }

    #[tool(
        description = "List every documented attribute for a flow kind, or with documentType for a document that is \
not a flow (a mapping, a schedule library): {path, type, required}. list_flow_kinds names both."
    )]
    async fn list_flow_keys(&self, Parameters(input): Parameters<FlowTypeInput>) -> String {
        let census = match census_of(input.flow_type.as_deref(), input.document_type.as_deref()) {
            Ok(census) => census,
            Err(refused) => return refused,
        };
        let list: Vec<Value> = census
            .entries
            .iter()
            .map(|e| json!({ "path": e.path, "type": e.ty, "required": e.required }))
            .collect();
        json_str(&json!({
            "flowType": input.flow_type,
            "documentType": input.document_type,
            "count": list.len(),
            "keys": list,
        }))
    }

    #[tool(description = "Describe one `.flow.yaml` attribute: type, required, default, allowed values, and the full description with validation notes.")]
    async fn describe_flow_key(&self, Parameters(input): Parameters<DescribeKeyInput>) -> String {
        let census = match census_of(input.flow_type.as_deref(), input.document_type.as_deref()) {
            Ok(census) => census,
            Err(refused) => return refused,
        };
        let target = sqlflow_lang::census::parse_path(&input.path);
        let entry = census.entries.iter().find(|e| e.segs == target || e.path == input.path);
        match entry {
            Some(e) => json_str(&json!({
                "path": e.path,
                "type": e.ty,
                "required": e.required,
                "default": e.default,
                "enumValues": e.enum_values,
                "appliesWhen": e.applies_when,
                "definedIn": e.defined_in,
                "validation": e.validation,
                "description": e.description,
            })),
            None => format!("No attribute '{}' for this flow kind. Use list_flow_keys to browse.", input.path),
        }
    }

    // ---- Modes ------------------------------------------------------------

    #[tool(
        description = "Which mode this conversation is in: data mode, answering questions from warehouse data through the \
            semantic layer, saved answers and the query tools, or estate mode, questions about flows, runs, lineage, the \
            catalog and the docs. Call it when the person asks which mode they are in. The answer says what set the mode \
            and whether this session lists every tool."
    )]
    async fn get_mode(
        &self,
        context: rmcp::service::RequestContext<rmcp::RoleServer>,
        Parameters(_): Parameters<EmptyInput>,
    ) -> String {
        let parts = context.extensions.get::<http::request::Parts>();
        let listing = self.listing(parts);
        let (set_by, commands) = match listing {
            Listing::Registered(mode) => {
                (format!("this server's registration (`--mode {}`)", mode.name()), registered_elsewhere(mode).to_string())
            }
            Listing::Named(mode) => (
                "the client, which read the person's command and opened this session in it".to_string(),
                named_elsewhere(mode).to_string(),
            ),
            Listing::Every => (
                if self.switched_mode().is_some() {
                    "the person's last command, relayed with start_data_mode or end_data_mode".to_string()
                } else {
                    "nothing yet: estate mode is the default".to_string()
                },
                SWITCHED_COMMANDS.to_string(),
            ),
        };
        json_str(&json!({
            "mode": self.current_mode(parts).name(),
            "setBy": set_by,
            "switches": listing == Listing::Every,
            "listsEveryTool": listing == Listing::Every,
            "commands": commands,
        }))
    }

    #[tool(
        description = "Start data mode: answering questions from warehouse data. Call it FIRST, before any other tool, \
            when the person's message begins with `!data` or a bare `!`, passing their message exactly as they typed it. \
            The server reads the command there and switches only on it; the answer's `question` is the question after the \
            command. Never call it for a question's wording, for a request in words, or with a message you wrote."
    )]
    async fn start_data_mode(
        &self,
        context: rmcp::service::RequestContext<rmcp::RoleServer>,
        Parameters(input): Parameters<SwitchModeInput>,
    ) -> Result<String, String> {
        self.switch_to(Mode::Data, &input.message, context.extensions.get::<http::request::Parts>())
    }

    #[tool(
        description = "End data mode and return to questions about the estate. Call it FIRST, before any other tool, when \
            the person's message begins with `!exit` or `!estate`, passing their message exactly as they typed it. The \
            server reads the command there and switches only on it; the answer's `question` is what follows the command. \
            Never call it because a follow-up turns to the estate, for a request in words, or with a message you wrote."
    )]
    async fn end_data_mode(
        &self,
        context: rmcp::service::RequestContext<rmcp::RoleServer>,
        Parameters(input): Parameters<SwitchModeInput>,
    ) -> Result<String, String> {
        self.switch_to(Mode::Estate, &input.message, context.extensions.get::<http::request::Parts>())
    }

    // ---- Control-plane setup & auth --------------------------------------

    #[tool(description = "Report the configured control-plane URL and whether the server is authenticated.")]
    async fn get_control_plane_url(&self, Parameters(_): Parameters<EmptyInput>) -> String {
        if self.http_mode {
            return json_str(&json!({
                "url": self.cp.base_url(),
                "authMode": "per-request: each call runs as the bearer on the inbound Authorization header",
            }));
        }
        json_str(&json!({
            "url": self.cp.base_url(),
            "authenticated": self.cp.is_authenticated(),
        }))
    }

    #[tool(description = "Set (and persist) the control-plane base URL.")]
    async fn set_control_plane_url(&self, Parameters(input): Parameters<UrlInput>) -> String {
        self.cp.set_base_url(&input.url);
        format!("Control-plane URL set to {}", self.cp.base_url())
    }

    #[tool(description = "Check connectivity to the control plane (its readiness probe).")]
    async fn check_connectivity(&self, Parameters(_): Parameters<EmptyInput>) -> String {
        done(self.cp.check_connectivity().await.map(|s| format!("Reachable: {s}")))
    }

    #[tool(
        description = "Begin device-flow sign-in. Returns a URL and user code to approve in a browser; then call check_auth_status to complete."
    )]
    async fn login(&self, Parameters(_): Parameters<EmptyInput>) -> String {
        match self.cp.start_device_auth().await {
            Ok(auth) => {
                let complete = auth
                    .verification_uri_complete
                    .clone()
                    .unwrap_or_else(|| auth.verification_uri.clone());
                format!(
                    "To sign in, open:\n  {}\nand enter the code:\n  {}\n\n(Direct link: {})\nThe code expires in {}s. After approving, call check_auth_status (poll about every {}s).",
                    auth.verification_uri, auth.user_code, complete, auth.expires_in, auth.interval
                )
            }
            Err(e) => format!("Error starting sign-in: {e:#}. Alternatively, paste a token with set_access_token."),
        }
    }

    #[tool(
        description = "Poll the pending device-flow sign-in (or report current auth state). With no sign-in \
            in progress, this asks the control plane who the stored credential actually authenticates as \
            (`GET /api/v1/me`) rather than trusting the locally cached expiry, so it never reports \
            \"Authenticated\" for a credential the server has since revoked or lost (a revoked token, a session \
            past its maximum age, or a local-dev catalog reset). A rejected credential is cleared automatically; \
            call login again."
    )]
    async fn check_auth_status(&self, Parameters(input): Parameters<CheckAuthInput>) -> String {
        let code = input.device_code.or_else(|| self.cp.pending_device_code());
        let Some(code) = code else {
            return match self.cp.whoami().await {
                Ok(WhoAmI::Authenticated { subject, role, scopes }) => {
                    let role = role.map(|r| format!(", role {r}")).unwrap_or_default();
                    let scopes = if scopes.is_empty() {
                        String::new()
                    } else {
                        format!(", scopes: {}", scopes.join(" "))
                    };
                    format!("Authenticated as {subject}{role}{scopes}.")
                }
                Ok(WhoAmI::Unauthenticated) => {
                    if let Some(reason) = self.cp.session_ended_reason() {
                        format!("The stored session ended: {reason} Call login to sign in again.")
                    } else if self.cp.has_token() {
                        self.cp.clear_token();
                        "The stored credential was rejected by the control plane (expired, revoked, or the \
                            catalog it lived in was reset). It has been cleared; call login again."
                            .to_string()
                    } else {
                        "Not authenticated and no sign-in in progress. Call login first.".to_string()
                    }
                }
                Err(e) => format!(
                    "Could not verify authentication with the control plane: {e:#}. Check \
                        check_connectivity, then try again."
                ),
            };
        };
        match self.cp.poll_device_token(&code).await {
            Ok(PollOutcome::Approved(t)) => {
                // The device grant hands back a session token with the same lifetime and the same absolute cap as the
                // approving browser session. It is kept as is and rolled on the GUI's schedule; no longer-lived
                // credential is minted in its place.
                let scopes = if t.scope.is_empty() { "(none reported)".to_string() } else { t.scope.clone() };
                if t.renews {
                    format!(
                        "Signed in. Scopes: {scopes}. The session renews itself a few minutes before each token \
                         expires, for as long as the control plane's session limit allows (measured from your \
                         browser sign-in, 30 days by default); after that, call login again."
                    )
                } else {
                    format!(
                        "Signed in. Scopes: {scopes}. This credential does not renew (it was approved from a \
                         personal access token or bootstrap session), so call login again when it expires."
                    )
                }
            }
            Ok(PollOutcome::Pending) => "Still waiting for approval. Approve in the browser, then check again.".to_string(),
            Ok(PollOutcome::SlowDown) => "Polling too fast; wait a few seconds and check again.".to_string(),
            Ok(PollOutcome::Denied) => "Sign-in was denied.".to_string(),
            Ok(PollOutcome::Expired) => "The sign-in code expired. Call login again.".to_string(),
            Err(e) => format!("Error: {e:#}"),
        }
    }

    #[tool(description = "Store a bearer access token directly (alternative to device-flow login).")]
    async fn set_access_token(&self, Parameters(input): Parameters<TokenInput>) -> String {
        // A pasted token is dated from its own exp claim and renews exactly when it is an interactive session (it
        // carries auth_time); a personal access token keeps the lifetime its owner gave it.
        let cache = crate::config::TokenCache::from_bearer(
            input.token.trim().to_string(),
            input.scope.unwrap_or_else(|| "read operate".to_string()),
        );
        let reply = match (cache.renews, cache.expires_at) {
            (true, _) => "Access token stored. It is an interactive session, so it renews itself before each token \
                expires, up to the control plane's session limit; after that, call login again."
                .to_string(),
            (false, Some(exp)) => format!("Access token stored. It does not renew and expires at {exp}."),
            (false, None) => "Access token stored.".to_string(),
        };
        self.cp.set_token(cache);
        self.cp.name_current();
        reply
    }

    #[tool(description = "Forget the stored access token.")]
    async fn logout(&self, Parameters(_): Parameters<EmptyInput>) -> String {
        self.cp.clear_token();
        "Signed out.".to_string()
    }

    // ---- Catalog (read) --------------------------------------------------

    #[tool(description = "List the synced repositories in the catalog.")]
    async fn list_repos(&self, Parameters(_): Parameters<EmptyInput>) -> String {
        self.get("/api/v1/repos", &[]).await
    }

    #[tool(description = "Get one repository by id.")]
    async fn get_repo(&self, Parameters(input): Parameters<GuidInput>) -> String {
        self.get(&format!("/api/v1/repos/{}", input.id), &[]).await
    }

    #[tool(description = "List pipelines (flows), filterable by repo, kind, active state, name, and batch.")]
    async fn list_pipelines(&self, Parameters(i): Parameters<ListPipelinesInput>) -> String {
        let q = vec![
            ("repoId", i.repo_id.unwrap_or_default()),
            ("kind", i.kind.unwrap_or_default()),
            ("active", i.active.map(|b| b.to_string()).unwrap_or_default()),
            ("name", i.name.unwrap_or_default()),
            ("batch", i.batch.unwrap_or_default()),
            ("page", i.page.map(|n| n.to_string()).unwrap_or_default()),
            ("pageSize", i.page_size.map(|n| n.to_string()).unwrap_or_default()),
        ];
        self.get("/api/v1/pipelines", &q).await
    }

    #[tool(
        description = "List the flow batches (source-system groupings) per repository with flow counts; a \
            flow that declares no batch reports under the \"default\" batch. Then browse one batch's flows \
            with list_pipelines(repoId, batch)."
    )]
    async fn list_flow_batches(&self, Parameters(i): Parameters<ListBatchesInput>) -> String {
        let q = vec![
            ("repoId", i.repo_id.unwrap_or_default()),
            ("active", i.active.map(|b| b.to_string()).unwrap_or_default()),
        ];
        self.get("/api/v1/pipelines/batches", &q).await
    }

    #[tool(
        description = "Get one pipeline (flow) by id: its identity, YAML, definition, `runsOnSchedule` (whether a \
            schedule fire runs it at all: active and in auto mode), and `loadProfile`, the server's statement \
            of how it loads (`readMode` full / incremental / window / generated / external / notApplicable / \
            unknown, `summary`, `read`, `write`, `keyColumns`, `watermarkColumns`, `replacesTargetEachRun`). \
            Answer \"is this flow a full load or incremental\" from `loadProfile`, never from reading the YAML."
    )]
    async fn get_pipeline(&self, Parameters(input): Parameters<GuidInput>) -> String {
        self.get(&format!("/api/v1/pipelines/{}", input.id), &[]).await
    }

    #[tool(description = "Get a pipeline's normalized flow definition as JSON.")]
    async fn pipeline_definition(&self, Parameters(input): Parameters<GuidInput>) -> String {
        self.get(&format!("/api/v1/pipelines/{}/definition", input.id), &[]).await
    }

    #[tool(
        description = "Get a pipeline's file-size profile: what a normal delivery from this flow weighs. \
            Returns fileCount, totalBytes, avgBytes, medianBytes, minBytes, maxBytes, stdDevBytes (population), \
            totalRows, avgRows, the oldest/newest file timestamps, and a 'recent' window over the newest files \
            (fileCount, avgBytes, minBytes, maxBytes). Computed over every distinct file in the flow's run \
            history (deduplicated by name+path, so a re-run does not re-weight it). Use it to say whether a \
            delivery is normal: compare a file against avgBytes/medianBytes and call it anomalous only beyond a \
            few stdDevBytes, and read 'recent' against the all-time numbers to spot a source whose deliveries \
            have changed size. A flow that has processed no files reports zeros (not an error)."
    )]
    async fn pipeline_file_stats(&self, Parameters(input): Parameters<GuidInput>) -> String {
        let links = json!({ "page": self.links.pipeline(&input.id) });
        self.get_about(
            &format!("/api/v1/pipelines/{}/files/stats", input.id), &[],
            ("pipelineId", &input.id), links,
        ).await
    }

    #[tool(
        description = "WHAT TYPE A COLUMN'S VALUES ARE: profiles a table's or view's columns on a node with SQL Server's own \
            conversions, as a flow's inferTypes does, and returns per column the type the engine would choose (inferredType, \
            with the expression that casts it) and the counts behind it: of the non-null values profiled, how many convert to \
            a boolean, an integer, a decimal (with the widest scale and integer digits) or float, a datetime or date, a guid, \
            and the longest length. Counts, lengths and types only, never a value. Use it for 'what datatype should elevation \
            be', before declaring transform.columns: a column of 0 and 1 fits bit, int and decimal alike, and the counts show \
            it. Takes the object key; profiles 100,000 rows unless sampleSize says otherwise."
    )]
    async fn infer_column_types(&self, Parameters(i): Parameters<InferColumnTypesInput>) -> String {
        done(self.run_infer_column_types(i).await)
    }

    #[tool(
        description = "A pre-ingestion flow's transform columns: kind declared (the types its YAML gives in transform.columns) or \
            detected (the typed view its last run generated: each column's SQL type and the expression that casts it, which \
            inferTypes chose from the loaded data where the YAML gave none). Use it for 'what type does this flow give \
            elevation'; for what the values themselves convert to, infer_column_types."
    )]
    async fn pipeline_columns(&self, Parameters(input): Parameters<PipelineColumnsInput>) -> String {
        let q = vec![("kind", input.kind.unwrap_or_default())];
        let links = json!({ "page": self.links.pipeline(&input.id) });
        self.get_about(
            &format!("/api/v1/pipelines/{}/columns", input.id), &q,
            ("pipelineId", &input.id), links,
        ).await
    }

    #[tool(
        description = "WHAT A FILE FLOW'S FILES CARRY NOW, file by file: the columns of each of the newest files its \
            selection matches (read from each file's header as a run reads it; no row is read), every column with how many \
            of those files carry it and the oldest and newest that do, and the table the flow loads into: newColumns (in some \
            file, not yet in the table) and notInFiles (in the table, in no file read; the columns a load adds itself are left \
            out). Name columns in `expect` to learn, for each, whether every file carries it and which files do not. Use it \
            for 'did new columns arrive in the drop zone', 'do the latest files still carry spud_date', and before changing a \
            flow's transform. Runs on a node from the flow's own YAML, as its runs read the source: the same configured \
            values and the same identity. Reads only the location the flow declares; filesMatched 0 comes with the \
            engine's reason."
    )]
    async fn source_columns(&self, Parameters(i): Parameters<SourceColumnsInput>) -> String {
        done(self.run_source_columns(i).await)
    }

    // ---- Runs (read) -----------------------------------------------------

    #[tool(
        description = "List runs, filterable by repo, pipeline, status, flow name, batch, latest-only, and what started \
            them (`startedBy`). Each row carries the outcome (status, error, rows loaded / inserted / updated / \
            deleted), what started it (`startedBy`: its `kind`, `who`, the schedule, and a `summary` sentence to \
            quote), and what kind of run it was: `fullLoad` and `backfillFrom`/`backfillTo` (operator overrides), \
            and `incrementalMode` / `incrementalFilter` / `incrementalWatermark`, the read scope the engine \
            actually applied (null when the run never reached the read or the flow kind has no incremental \
            surface). Read those before comparing row counts across runs."
    )]
    async fn list_runs(&self, Parameters(i): Parameters<ListRunsInput>) -> String {
        let q = vec![
            ("repoId", i.repo_id.unwrap_or_default()),
            ("pipelineId", i.pipeline_id.unwrap_or_default()),
            ("status", i.status.unwrap_or_default()),
            ("flowName", i.flow_name.unwrap_or_default()),
            ("batch", i.batch.unwrap_or_default()),
            ("latest", i.latest.map(|b| b.to_string()).unwrap_or_default()),
            ("startedBy", i.started_by.unwrap_or_default()),
            ("page", i.page.map(|n| n.to_string()).unwrap_or_default()),
            ("pageSize", i.page_size.map(|n| n.to_string()).unwrap_or_default()),
        ];
        self.get("/api/v1/runs", &q).await
    }

    #[tool(
        description = "Get one run by id: status, timings, row counts, error, the failed statement (on a failed run), \
            what started it (`startedBy`, with a `summary` sentence to quote; for a run a chained schedule fired, \
            `causes` walks the parent fires back to the person or clock that set it off), the operator's overrides (fullLoad, \
            backfill window, source filter), and the incremental scope the engine actually applied \
            (`incrementalMode`, `incrementalFilter`, `incrementalWatermark`, `incrementalWatermarkSource`). \
            The SQL it executed is in run_statements; quote that, never reconstruct it."
    )]
    async fn get_run(&self, Parameters(i): Parameters<RunIdInput>) -> String {
        self.get(&format!("/api/v1/runs/{}", i.run_id), &[]).await
    }

    #[tool(description = "Get the SQL statement trace for a run.")]
    async fn run_statements(&self, Parameters(i): Parameters<RunIdInput>) -> String {
        self.get(&format!("/api/v1/runs/{}/statements", i.run_id), &[]).await
    }

    #[tool(
        description = "A run's trace: everything it did, in order, in one feed: each stage's summary, its log lines and \
the error that ended it. Use it for 'why did this run fail', 'what did the last run of this flow do', 'how far did it \
get'. Give runId, or pipelineId for that flow's latest run. Pages run oldest first and `total` says how many entries \
there are, so read the last page for how a long run ended. The SQL it executed is in run_statements."
    )]
    async fn run_trace(&self, Parameters(i): Parameters<RunTraceInput>) -> String {
        let path = match (i.run_id.as_deref(), i.pipeline_id.as_deref()) {
            (Some(run), None) => format!("/api/v1/runs/{run}/trace"),
            (None, Some(pipeline)) => format!("/api/v1/pipelines/{pipeline}/trace"),
            _ => return "Error: give runId or pipelineId, one of them.".to_string(),
        };
        let q = vec![
            ("page", i.page.map(|n| n.to_string()).unwrap_or_default()),
            ("pageSize", i.page_size.map(|n| n.to_string()).unwrap_or_default()),
        ];
        self.get(&path, &q).await
    }

    #[tool(description = "Get the assertion results for a run.")]
    async fn run_assertions(&self, Parameters(i): Parameters<RunIdInput>) -> String {
        self.get(&format!("/api/v1/runs/{}/assertions", i.run_id), &[]).await
    }

    #[tool(description = "Get the processed files for a run.")]
    async fn run_files(&self, Parameters(i): Parameters<RunIdInput>) -> String {
        self.get(&format!("/api/v1/runs/{}/files", i.run_id), &[]).await
    }

    #[tool(description = "Get the health-check metrics captured by a run.")]
    async fn run_health_metrics(&self, Parameters(i): Parameters<RunIdInput>) -> String {
        self.get(&format!("/api/v1/runs/{}/health-metrics", i.run_id), &[]).await
    }

    // ---- Lineage (read) --------------------------------------------------

    #[tool(
        description = "List the schema hierarchy: each (server, database, schema) grouping in the catalog with \
            its object count. Start here to browse what schemas exist, then list objects within one. Filter by \
            serverRef and database."
    )]
    async fn list_schemas(&self, Parameters(i): Parameters<ListSchemasInput>) -> String {
        let q = vec![
            ("serverRef", i.server_ref.unwrap_or_default()),
            ("database", i.database.unwrap_or_default()),
        ];
        self.get("/api/v1/lineage/schemas", &q).await
    }

    #[tool(description = "List catalog lineage objects (tables/views/procs/functions/files), filterable by name, server, database, schema, and kind.")]
    async fn lineage_objects(&self, Parameters(i): Parameters<LineageObjectsInput>) -> String {
        let q = vec![
            ("name", i.name.unwrap_or_default()),
            ("serverRef", i.server_ref.unwrap_or_default()),
            ("database", i.database.unwrap_or_default()),
            ("schema", i.schema.unwrap_or_default()),
            ("kind", i.kind.unwrap_or_default()),
            ("page", i.page.map(|n| n.to_string()).unwrap_or_default()),
            ("pageSize", i.page_size.map(|n| n.to_string()).unwrap_or_default()),
        ];
        self.get("/api/v1/lineage/objects", &q).await
    }

    #[tool(description = "Get a lineage object's detail (including its module definition) by catalog key.")]
    async fn lineage_object_detail(&self, Parameters(i): Parameters<KeyInput>) -> String {
        self.get("/api/v1/lineage/objects/detail", &[("key", i.key)]).await
    }

    #[tool(description = "Get a lineage object's columns by catalog key.")]
    async fn lineage_object_columns(&self, Parameters(i): Parameters<KeyInput>) -> String {
        let links = json!({
            "page": self.links.object(&i.key),
            "lineage": self.links.object_lineage(&i.key),
        });
        self.get_about(
            "/api/v1/lineage/objects/columns", &[("key", i.key.clone())],
            ("key", &i.key), links,
        ).await
    }

    #[tool(
        description = "Describe one object in a single payload for text-to-query: its identity, columns \
            (name/type/nullability), interpreted key (keyColumns/keyOrigin, read from the codebase since \
            warehouses rarely declare physical keys), generating script and module body, the lineage edges \
            that reference it, and the interpreted data-model relationships (references/referencedBy: how \
            this table JOINS other tables, inferred from the codebase's own join predicates and constraint \
            clauses, with occurrence counts ranking the canonical join path). The primary tool for answering \
            questions about, or authoring SQL against, a specific table or view."
    )]
    async fn describe_object(&self, Parameters(i): Parameters<KeyInput>) -> String {
        self.get("/api/v1/lineage/objects/dossier", &[("key", i.key)]).await
    }

    // ---- Semantic layer (the approved AI contexts) --------------------------

    #[tool(
        description = "START HERE to write SQL for someone, unless the person's message begins with `!` or carries \
            on a question that did, which activates find_similar_questions instead and is that tool's alone to answer: the governed \
            schema a query may read. Answers which tables exist, what \
            their columns mean, and what may be queried at all. The semantic layer is the governed schema, made of the AI \
            contexts an admin approved: only the tables and columns those contexts open exist in it, each with its business \
            description and synonyms. Returns the contexts (what each covers), each context's instructions (read and \
            follow them whenever you write SQL over its tables), where its tables live \
            (database/schema with table counts), and every measure: a named SQL expression anchored to one table, to reuse \
            verbatim rather than re-derive. A table or column that is not in the layer is not available to query, however it \
            is named: say so rather than guessing at it."
    )]
    async fn get_semantic_layer(&self, Parameters(_): Parameters<EmptyInput>) -> String {
        self.get("/api/v1/semantic-layer", &[]).await
    }

    #[tool(
        description = "Search the semantic layer (the approved AI contexts) for tables, columns, and measures by \
            physical name OR business term. Every word must match somewhere on one table: its name, schema, \
            business name, description, or synonyms, or one of its allowed columns' names, descriptions, or \
            synonyms. So a business word like \"turnover\" finds the column an admin tagged with it even when \
            the column is called NetRevenue. Each hit carries the table (with its `key`), `matchedColumns` \
            (which allowed columns matched), and `matchedOn` (which fields carried the match); measures \
            matching every word come back beside the tables. Search single words or short terms, not whole \
            sentences, and try a synonym when a word finds nothing. Follow a hit with \
            describe_semantic_table(key, question) before writing any SQL."
    )]
    async fn search_semantic_layer(&self, Parameters(i): Parameters<SemanticSearchInput>) -> String {
        let q = vec![
            ("q", i.q),
            ("page", i.page.map(|n| n.to_string()).unwrap_or_default()),
            ("pageSize", i.page_size.map(|n| n.to_string()).unwrap_or_default()),
        ];
        self.get("/api/v1/semantic-layer/search", &q).await
    }

    #[tool(
        description = "List the semantic layer's tables, optionally within one database and/or schema \
            (get_semantic_layer names which exist), each with its business name, description, synonyms, and \
            how many allowed columns it has. Use it to browse the layer when no name or business term is \
            known; use search_semantic_layer when one is."
    )]
    async fn list_semantic_tables(&self, Parameters(i): Parameters<SemanticTablesInput>) -> String {
        let q = vec![
            ("database", i.database.unwrap_or_default()),
            ("schema", i.schema.unwrap_or_default()),
            ("page", i.page.map(|n| n.to_string()).unwrap_or_default()),
            ("pageSize", i.page_size.map(|n| n.to_string()).unwrap_or_default()),
        ];
        self.get("/api/v1/semantic-layer/tables", &q).await
    }

    #[tool(
        description = "Everything needed to write SQL against ONE semantic layer table, in one call: its identity and business \
            description, its allowed columns, the key identifying one row, its joins to other layer tables with a ready ON \
            clause each, the measures anchored to it, example questions with the SQL that answers them, the Power BI models \
            built on it, the reports that consume it, and the layer's general instructions. This is the last call before \
            composing a query: search_semantic_layer or list_semantic_tables finds the table, this serves everything you \
            write the SQL from. The response explains its own fields in `readingThis`. Takes the `key` from either, and \
            the person's `question`, which makes the examples served the ones close to it (none when none is). A table \
            find_similar_questions' `grounding` already holds needs no description. A 404 means the table is not \
            in the semantic layer, so it cannot be queried: say so rather than composing SQL against it."
    )]
    async fn describe_semantic_table(&self, Parameters(i): Parameters<DescribeSemanticTableInput>) -> String {
        self.get_with_guide(
            "/api/v1/semantic-layer/tables/describe",
            &describe_semantic_table_query(i),
            SEMANTIC_TABLE_GUIDE,
        )
        .await
    }

    #[tool(
        description = "What identifies ONE row of a table: its interpreted primary/business key columns in key order, and where that \
            interpretation came from (a declared constraint, a flow's merge key, or the codebase). Metadata only, so it is \
            instant and reads no data. Use it for the grain of a table, a column to join or group on, or a key to \
            deduplicate by. If it answers that no key is known, or you need to know what the DATA actually supports rather \
            than what the codebase claims, follow up with detect_unique_key, which profiles the rows."
    )]
    async fn get_table_key(&self, Parameters(i): Parameters<TableKeyInput>) -> String {
        done(self.table_key(i).await)
    }

    #[tool(
        description = "Every way to join a table, and how. Returns every route the estate itself uses, each as an ordered chain of hops \
            with a ready-to-paste ON clause per hop, ranked best first: fewest joins, then how well used the weakest link \
            is, then a declared foreign key over a predicate inferred from the code. Called with just `key` it answers \
            \"what can I join this to\"; with `other` it answers \"how do I join A to B\", finding a route through a bridge \
            table when the two are not related directly (raise `maxHops` if it finds nothing). several routes to the same \
            table are returned deliberately, not deduplicated: that means the codebase joins those tables on more than one \
            column set, which is a choice to make rather than one to have made for you. Use it before writing any query \
            spanning more than one table. A warehouse rarely declares foreign keys, so these observed predicates ARE the \
            data model, and a join guessed from matching column names is not a substitute. If it reports no route, say so \
            rather than inventing one."
    )]
    async fn get_table_joins(&self, Parameters(i): Parameters<TableJoinsInput>) -> String {
        done(self.table_joins(i).await)
    }

    #[tool(
        description = "PROFILE a table's rows to discover what actually identifies them uniquely: the minimal column combination(s) \
            with no duplicates, reported with the duplicate counts that ruled the others out. This reads DATA on a worker \
            node and can take a while on a large table, so prefer get_table_key first, which answers from metadata \
            instantly. Use it when no key is declared, when you suspect the declared key is wrong, or when \
            check_duplicate_keys came back asking which columns identify a row. By default it answers straight from an \
            enforced unique index when one exists (trustDeclaredKeys) and verifies every sampled candidate against the whole \
            table."
    )]
    async fn detect_unique_key(&self, Parameters(i): Parameters<DetectUniqueKeyInput>) -> String {
        done(self.run_detect_unique_key(i).await)
    }

    #[tool(
        description = "Walk an object's lineage transitively: upstream is where its data comes from (each hop names the flow or module \
            that writes the level below and the object it reads: a landing table's depth-1 upstream is the source system's \
            own table or file it is loaded from), downstream is where the data goes and what breaks if the object changes. \
            Steps come back depth-annotated in BFS order, each object reported once at its shortest distance. THE tool for \
            \"where does <table> get its data\", \"what feeds this\", \"what depends on this\", and impact analysis beyond \
            one hop; describe_object's edges stop at the object itself, this crosses the flows. `truncated: true` means a \
            cap cut the walk, so absence of a node is then not proof of absence; re-ask with a smaller depth or one \
            direction. Takes the object `key` from search_all / describe_object / lineage_objects. \
            The walk is the lineage SQLFlow computed from the flows it runs, and it ends where the estate ends: at the file \
            a flow lands, or at the last table it writes. `describedAvailable: true` says lineage descriptions continue \
            from there: ask again with `described: true` to follow them, back to the source a file was made from or on to \
            what consumes a table. A step with `described: true` is a hop a description STATES (a step another system \
            runs, written down and never observed), so say so when you report it; `describedSteps` names each description \
            crossed (its system, where the step lives there, what it does), and get_pipeline(pipelineId) returns its \
            document, whose `context` says what happens to the data in that step. An object with `kind: Described` is one \
            only descriptions name; its `boundary` is `origin` when a description marks it as where the data starts, and \
            `open` when what produces it is simply not described, which is the end of what is known, not a fault."
    )]
    async fn object_lineage(&self, Parameters(i): Parameters<ObjectLineageInput>) -> String {
        let q = vec![
            ("key", i.key),
            ("direction", i.direction.unwrap_or_default()),
            ("depth", i.depth.map(|n| n.to_string()).unwrap_or_default()),
            ("described", i.described.map(|b| b.to_string()).unwrap_or_default()),
        ];
        self.get("/api/v1/lineage/objects/graph", &q).await
    }

    #[tool(
        description = "List the lineage descriptions (flowType: lin) the catalog holds: documents that say what a step ANOTHER system \
            runs reads and writes (a job on a data platform, a pipeline, a notebook, a manual export), so lineage can be \
            followed past the flows SQLFlow runs. Each row is one step: its system, where it lives there, what it does, \
            the objects it is connected to (`describedObject: true` for one only descriptions name, false for an object \
            of the estate it reached by naming a flow), and how many columns it maps. A description is metadata only and \
            is never executed: it has no runs, no schedule and no wave. Use this to find what is described for a system or \
            an object (`search`), then object_lineage(key, described: true) to walk it and get_pipeline(pipelineId) to \
            read a step's document and its `context`. An empty list means the estate describes nothing outside itself, \
            which is the normal state: descriptions are optional."
    )]
    async fn list_lineage_descriptions(&self, Parameters(i): Parameters<LineageDescriptionsInput>) -> String {
        let q = vec![
            ("repoId", i.repo_id.unwrap_or_default()),
            ("search", i.search.unwrap_or_default()),
            ("page", i.page.map(|n| n.to_string()).unwrap_or_default()),
            ("pageSize", i.page_size.map(|n| n.to_string()).unwrap_or_default()),
        ];
        self.get("/api/v1/lineage/described/steps", &q).await
    }

    #[tool(
        description = "The column mapping of the described lineage: for the columns of an object a lineage description writes, the \
            columns they come from and how each value is made. THE tool for \"what is the mapping from <source> to \
            <target>\" and \"where does column X come from\" when the step in between is one another system runs. With \
            `to` alone it returns the direct sources of each mapped column; with `from` as well, only what comes from that \
            object, followed through every described step between the two (each source then lists the columns in between \
            under `via`); with `column`, one column. A `*` in a column name stands for every column not listed by name. A \
            column with no `sources` is one the step makes itself; its `note` says how. Column mappings are an OPTIONAL \
            level of detail that most descriptions do not declare: an empty answer comes with a `notes` line saying why, and \
            means the mapping was not written down, never that the columns do not exist. `truncated: true` means a limit \
            cut the answer. Object keys come from object_lineage(described: true) or list_lineage_descriptions."
    )]
    async fn column_mapping(&self, Parameters(i): Parameters<ColumnMappingInput>) -> String {
        let q = vec![
            ("to", i.to.unwrap_or_default()),
            ("from", i.from.unwrap_or_default()),
            ("column", i.column.unwrap_or_default()),
            ("pipelineId", i.pipeline_id.unwrap_or_default()),
            ("depth", i.depth.map(|n| n.to_string()).unwrap_or_default()),
        ];
        self.get("/api/v1/lineage/described/columns", &q).await
    }

    #[tool(
        description = "Trace one column back toward its source: through the flows SQLFlow runs and through the steps lineage \
            descriptions (flowType: lin) state for other systems. THE tool for \"where does this column's value come \
            from\", \"trace this column to the source\" and \"what happens to it on the way\". `hops` are the steps, \
            nearest the asked column first (order by `depth`), each from an object and column to the object and column \
            its value comes from, with the flow or described step in between and a `basis` saying how the step is \
            known: `described` (a lineage description's column mapping states it; `note` says how the value is made, \
            `system` and `unit` where the step runs), `declared` (the flow's own document declares the column; \
            `expression` and `dataType` say what it does to the value), or `name` (SQLFlow records which objects a flow \
            reads and writes, not which columns, so the column is assumed to keep its name: say that it is assumed, and \
            `sourceColumnKnown: true` means the source object is known to hold that column). `ends` are where each path \
            stops: `origin` (a description marks it as where the data starts), `made` (a step makes the value itself), \
            `flow` (a flow writes it and reads nothing the lineage records), or one of the four where information is \
            missing: `notDescribed` (nothing writes the object: no flow and no lineage description), `notMapped` (a \
            description writes the object but maps no such column), `derived` (the flow derives or renames it; its \
            document says how), `limit` (the trace was cut). `outcome` is complete, partial or missing, and `missing` \
            lists in sentences what the lineage does not say. Report those as missing, in those words, and say what \
            would supply them (a lineage description of the step that writes the object, or a `columns` mapping in the \
            description named). NEVER fill a gap from the column's name, from the object names or from general \
            knowledge, and never present an assumed step as a stated one. With `describedLineageUsed: false` and a \
            `notDescribed` end, no lineage description covers what happens before the estate reads the data: say \
            that this information is missing. To tell what a described step does to the rows, read its document with \
            get_pipeline(pipelineId): its `context` says. Takes the object `key` and the `column` name."
    )]
    async fn trace_column(&self, Parameters(i): Parameters<TraceColumnInput>) -> String {
        let q = vec![
            ("key", i.key),
            ("column", i.column),
            ("depth", i.depth.map(|n| n.to_string()).unwrap_or_default()),
        ];
        self.get("/api/v1/lineage/objects/column-trace", &q).await
    }

    #[tool(
        description = "How an object is populated and how often it updates, in one call: every flow that writes the table, each with \
            its `loadProfile` (derived from the flow definition: `readMode` full / incremental / window / generated / \
            external / notApplicable / unknown, a one-sentence `summary`, the `read` and `write` behavior, `keyColumns` the \
            upsert matches on, `watermarkColumns` that bound an incremental read, and `replacesTargetEachRun`), its \
            `lastRun` (newest of any status, with error, trigger source, and the `incrementalMode` / `incrementalFilter` the \
            engine actually applied), its `lastSuccessfulRun` (the last time the table was actually loaded; null if never), \
            `runsOnSchedule` (false means no schedule fire runs it: inactive, manual, or disabled), and the schedules that \
            fire it (cron/interval, timezone, `fires` = enabled and not paused, next and last fire; a chained schedule \
            carries `parentSchedules` with the parents' own clocks). The one-call answer to \"when does <table> update\", \
            \"how is <table> loaded\", \"is it a full load or incremental\", and \"did its last load work\": read those \
            fields, never infer the load mode from the YAML or from the key (an upsert key is not a watermark). A view with \
            no writing flow reports viaModules instead: the derivation lives in that module's body (describe_object shows \
            it). An object with neither producers nor modules is loaded outside SQLFlow, and that absence IS the answer. \
            Takes the object `key` from search_all / describe_object / lineage_objects."
    )]
    async fn describe_object_refresh(&self, Parameters(i): Parameters<KeyInput>) -> String {
        self.get("/api/v1/lineage/objects/refresh", &[("key", i.key)]).await
    }

    #[tool(
        description = "List the file sources of the catalog: every file endpoint decomposed to its canonical \
            parent, so files group by the system they live in exactly as tables group by their database. Each \
            entry has an originKind, which is also the PROVIDER to group under (AzureStorage / AmazonS3 / \
            GoogleCloud / Sftp / NetworkShare / Local / Other), the origin (the storage account, S3/GCS \
            bucket, or SFTP host:port; the constant filesystem for Local), the container (Azure container or \
            UNC share; null otherwise), the folder path, and the leaf name, plus the object key. Fold them \
            into provider > origin > container > folder > file, and use describe_object on a key for which \
            flows read or write that file."
    )]
    async fn list_file_sources(&self, Parameters(_): Parameters<EmptyInput>) -> String {
        self.get("/api/v1/lineage/file-tree", &[]).await
    }

    #[tool(
        description = "A file source's provenance: given a file object key, the pipelines that PRODUCE it \
            (where it comes from) and the pipelines that CONSUME it, each with the tables the data LANDS in \
            (where it goes). Answers 'what pipelines use this source and where does the data land' in one call, \
            the source-to-target chain for a file."
    )]
    async fn file_provenance(&self, Parameters(i): Parameters<KeyInput>) -> String {
        let links = json!({
            "page": self.links.object(&i.key),
            "lineage": self.links.object_lineage(&i.key),
        });
        self.get_about(
            "/api/v1/lineage/file-flows", &[("key", i.key.clone())],
            ("key", &i.key), links,
        ).await
    }

    #[tool(
        description = "Browse the catalog as a folder tree: with no arguments it lists \
            every (server, database, schema) grouping with object counts; add serverRef and/or database to \
            narrow; add schema to get that schema's object-kind groups (Tables/Views/Procedures/...) with \
            counts; add kind to list the objects in that group, paged. This is the database branch; use \
            list_file_sources for the file branch (storage accounts / SFTP servers) and list_flow_batches / \
            list_pipelines for the flow branch. Use describe_object on any returned key for a node's full \
            details (columns, key, code, relationships)."
    )]
    async fn catalog_tree(&self, Parameters(i): Parameters<CatalogTreeInput>) -> String {
        // The argument ladder mirrors the tree's levels; a deeper argument without its parents would silently
        // aggregate across the missing level, so it is refused with directions instead.
        if i.kind.is_some() && i.schema.is_none() {
            return "Give schema (and serverRef/database) together with kind: kind lists the objects of one \
                schema's kind group. Call catalog_tree with schema first to see the kind groups."
                .to_string();
        }
        if i.schema.is_some() && i.server_ref.is_none() {
            return "Give serverRef (and database) together with schema: schema names are only unique within \
                a database. Call catalog_tree with no arguments to see the schema hierarchy."
                .to_string();
        }

        if let Some(kind) = i.kind {
            let q = vec![
                ("serverRef", i.server_ref.unwrap_or_default()),
                ("database", i.database.unwrap_or_default()),
                ("schema", i.schema.unwrap_or_default()),
                ("kind", kind),
                ("page", i.page.map(|n| n.to_string()).unwrap_or_default()),
                ("pageSize", i.page_size.map(|n| n.to_string()).unwrap_or_default()),
            ];
            return self.get("/api/v1/lineage/objects", &q).await;
        }
        if i.schema.is_some() {
            let q = vec![
                ("serverRef", i.server_ref.unwrap_or_default()),
                ("database", i.database.unwrap_or_default()),
                ("schema", i.schema.unwrap_or_default()),
            ];
            return self.get("/api/v1/lineage/schemas/kinds", &q).await;
        }
        let q = vec![
            ("serverRef", i.server_ref.unwrap_or_default()),
            ("database", i.database.unwrap_or_default()),
        ];
        self.get("/api/v1/lineage/schemas", &q).await
    }

    #[tool(description = "List the lineage edges (read/write relations) for a repository.")]
    async fn lineage_edges(&self, Parameters(i): Parameters<RepoIdInput>) -> String {
        let links = json!({ "page": self.links.repo(&i.repo_id) });
        self.get_about(
            &format!("/api/v1/repos/{}/lineage/edges", i.repo_id), &[],
            ("repoId", &i.repo_id), links,
        ).await
    }

    #[tool(description = "Get the execution waves (concurrency plan) for a repository's flows.")]
    async fn lineage_waves(&self, Parameters(i): Parameters<RepoIdInput>) -> String {
        let links = json!({ "page": self.links.repo(&i.repo_id) });
        self.get_about(
            &format!("/api/v1/repos/{}/waves", i.repo_id), &[],
            ("repoId", &i.repo_id), links,
        ).await
    }

    #[tool(
        description = "Get the flow-to-flow execution dependencies for a repository; pass pipelineId to keep \
            only the edges touching one flow (what it waits for and what it unblocks)."
    )]
    async fn lineage_dependencies(&self, Parameters(i): Parameters<DependenciesInput>) -> String {
        let q = vec![("pipelineId", i.pipeline_id.unwrap_or_default())];
        let links = json!({ "page": self.links.repo(&i.repo_id) });
        self.get_about(
            &format!("/api/v1/repos/{}/dependencies", i.repo_id), &q,
            ("repoId", &i.repo_id), links,
        ).await
    }

    // ---- Change history: DATABASE SCHEMAS (read) -------------------------
    //
    // Two histories, two families of tool, deliberately not merged. This family answers "what changed in a
    // DATABASE": tables, views, procedures in the SQL Server databases SQLFlow manages. The flow_definition_*
    // family below answers "what changed in a PIPELINE": the YAML that defines the ETL. Picking the wrong one
    // yields a confident answer to a question nobody asked.

    #[tool(
        description = "WHAT CHANGED IN A DATABASE: its tables, views, procedures, and functions. Use this for questions about database \
            objects: 'what changed in the warehouse last week', 'when did this column appear', 'which tables gained a column', \
            'was anything dropped from arc', 'did pre.Well change type'. Returns one row per object per change: database, \
            category, schema, name, objectKey, changeType (Added|Changed|Deleted), occurredUtc and origin. origin Sync is the \
            catalog's own record: a sync (or a schema registration run) read the object's columns differently from the time \
            before, and `columns` lists each column added, dropped, or changed in type, nullability or place, with both sides; \
            this covers every database a flow reaches, from its second sync on. origin Snapshot comes from a source-control \
            (scm) flow and carries the commit that holds the DDL diff. Filter with database, objectKey, changeType, since \
            (ISO instant), and search (the object's name, schema or category, or a column a change moved). A change is dated \
            to the pass that first saw it. For the object before and now, follow up with database_object_compare; \
            database_object_ddl reads one snapshot commit. Not for pipeline or YAML edits: that is flow_definition_history."
    )]
    async fn database_schema_changes(&self, Parameters(i): Parameters<SchemaChangesInput>) -> String {
        let q = vec![
            ("repoId", i.repo_id.unwrap_or_default()),
            ("database", i.database.unwrap_or_default()),
            ("objectKey", i.object_key.unwrap_or_default()),
            ("changeType", i.change_type.unwrap_or_default()),
            ("since", i.since.unwrap_or_default()),
            ("search", i.search.unwrap_or_default()),
            ("page", i.page.map(|n| n.to_string()).unwrap_or_default()),
            ("pageSize", i.page_size.map(|n| n.to_string()).unwrap_or_default()),
        ];
        self.get("/api/v1/schema-changes", &q).await
    }

    #[tool(
        description = "List which MANAGED DATABASES have a schema history and how much they have changed: per \
            database, the total plus added/changed/deleted counts and when it last changed. Start here to \
            learn which databases have changed at all, then narrow with database_schema_changes(database). A \
            database missing from this list has had no change recorded: no sync has read its objects' columns \
            differently since its first, and no source-control (scm) flow snapshots it. Optional since (ISO \
            instant) scopes the tally."
    )]
    async fn database_schema_history_databases(
        &self,
        Parameters(i): Parameters<SchemaChangeDatabasesInput>,
    ) -> String {
        let q = vec![
            ("repoId", i.repo_id.unwrap_or_default()),
            ("since", i.since.unwrap_or_default()),
        ];
        self.get("/api/v1/schema-changes/databases", &q).await
    }

    #[tool(
        description = "Show the actual DDL that changed for ONE database object at one snapshot, as a unified diff (the CREATE TABLE / \
            CREATE VIEW text before and after). Only for a database_schema_changes row with origin Snapshot; its arguments come \
            straight from that row: pipelineId (its scm flow), sha (its commitSha), and path (the object's file, \
            '<database>/<category>/<schema>.<name>.sql'). Use it to answer 'what exactly did this snapshot change about this \
            table'. A row with origin Sync carries its moved columns itself, and database_object_compare sets its columns \
            before against now. Reports truncated=true when the patch was clipped, so a large generated snapshot is never \
            mistaken for a complete one."
    )]
    async fn database_object_ddl(&self, Parameters(i): Parameters<ObjectDdlInput>) -> String {
        let pipeline_id = i.pipeline_id.clone();
        let links = json!({
            "page": self.links.schema_changes(None),
            "flow": self.links.pipeline(&pipeline_id),
        });
        let q = vec![("pipelineId", i.pipeline_id), ("sha", i.sha), ("path", i.path)];
        self.get_about("/api/v1/schema-changes/ddl", &q, ("pipelineId", &pipeline_id), links).await
    }

    #[tool(
        description = "Show one database object as it stood BEFORE a window against how it stands NOW, with the line tally between \
            them. For a change with origin Snapshot both sides are its whole DDL, with the snapshot commits each came from; \
            for origin Sync both sides are its columns, one line each ('[name] type NULL'), worked back from the columns the \
            catalog holds now through every change it recorded. Takes changeId (the id on a database_schema_changes row) and \
            optional since (an ISO instant, the window start); omit since to compare against the start of the recorded \
            history. Prefer this whenever the question is the net change ('what is different about this table since last \
            week'): several changes may have touched the object, and this stays one before and one after. beforeText is null \
            when the object did not exist at the window start (it was added inside the window) and afterText is null when it \
            has since been dropped. Reports truncated=true when a side was clipped."
    )]
    async fn database_object_compare(&self, Parameters(i): Parameters<ObjectCompareInput>) -> String {
        let q = vec![("since", i.since.unwrap_or_default())];
        let change_id = i.change_id.to_string();
        let links = json!({ "page": self.links.schema_changes(None) });
        self.get_about(
            &format!("/api/v1/schema-changes/{}/compare", i.change_id), &q,
            ("changeId", &change_id), links,
        ).await
    }

    // ---- Change history: FLOW DEFINITIONS / YAML (read) ------------------

    #[tool(
        description = "WHAT CHANGED IN A PIPELINE: the flow YAML in git. Use this for questions about ETL code: 'what pipelines changed \
            this week', 'who edited the cyclehire flows', 'which commits mention watermark', 'what changed under the apc \
            folder'. Returns commits newest first: sha, shortSha, author name and email, committedUtc, the message, and the \
            paths each commit touched. Filter with path (a repo-relative file or folder prefix), author, message \
            (substring), since/until (ISO instants) and limit. Pass repoId when more than one repository is synced. Not for \
            database tables, views, or procedures: that is database_schema_changes."
    )]
    async fn flow_definition_history(&self, Parameters(i): Parameters<FlowHistoryInput>) -> String {
        let q = vec![
            ("repoId", i.repo_id.unwrap_or_default()),
            ("path", i.path.unwrap_or_default()),
            ("author", i.author.unwrap_or_default()),
            ("message", i.message.unwrap_or_default()),
            ("since", i.since.unwrap_or_default()),
            ("until", i.until.unwrap_or_default()),
            ("limit", i.limit.map(|n| n.to_string()).unwrap_or_default()),
        ];
        self.get("/api/v1/flow-history/commits", &q).await
    }

    #[tool(
        description = "The edit history of ONE FLOW's definition: every commit that touched that pipeline's \
            own YAML file, newest first. Takes the pipelineId you already have from list_pipelines or \
            get_pipeline, so you never need to know the file path. Use it for 'when was this flow last \
            changed and by whom', then flow_definition_diff on a returned sha to see the edit itself."
    )]
    async fn flow_definition_file_history(&self, Parameters(i): Parameters<FlowFileHistoryInput>) -> String {
        let q = vec![("limit", i.limit.map(|n| n.to_string()).unwrap_or_default())];
        let links = json!({ "page": self.links.pipeline(&i.pipeline_id) });
        self.get_about(
            &format!("/api/v1/flow-history/flows/{}", i.pipeline_id), &q,
            ("pipelineId", &i.pipeline_id), links,
        ).await
    }

    #[tool(
        description = "Show the YAML that changed in one pipeline commit, as a unified diff. Pass the sha \
            from flow_definition_history or flow_definition_file_history, and optionally path to narrow a \
            multi-file commit to one flow. Use it to answer 'what did this change actually do' about ETL \
            code. For a database object's DDL, use database_object_ddl instead."
    )]
    async fn flow_definition_diff(&self, Parameters(i): Parameters<FlowDiffInput>) -> String {
        let q = vec![
            ("repoId", i.repo_id.unwrap_or_default()),
            ("sha", i.sha),
            ("path", i.path.unwrap_or_default()),
        ];
        self.get("/api/v1/flow-history/diff", &q).await
    }

    // ---- Search (read) ---------------------------------------------------

    #[tool(
        description = "Locate a named identifier anywhere in the estate - a table, column, flow, or file whose name (or a fragment of \
            it) you already have, as in \"where does CustomerId live\" or \"where is Sales computed\". Not for a message \
            beginning with `!` (e.g. \"!what is our revenue by region\", \"! how many rows \
            landed last night\") - that leading `!` routes to find_similar_questions instead, called before this tool, \
            since a question to be answered from warehouse data names no single identifier this can search for. A question phrased the same way but without \
            the leading `!` still belongs here, not there. One term fanned across every catalog surface at once - \
            warehouse objects, their columns, their code, processed files, flow YAML, and the columns flows produce - \
            returning each surface's full match count with a preview of its top hits, plus a nextSteps plan naming the tool \
            that pages each surface and the tool that turns a hit into an answer. A term absent from the synced warehouse \
            schema is routinely present in a flow's YAML or in a flow's computed columns, which is exactly what the \
            single-surface search tools miss; this call checks all of them in one round trip. When nothing matches, the \
            reply carries an ordered checklist for widening the search instead of a bare empty result: work it before \
            answering that the name does not exist."
    )]
    async fn search_all(&self, Parameters(i): Parameters<SearchAllInput>) -> String {
        done(
            self.cp
                .get("/api/v1/search/all", &[("q", i.query.clone())])
                .await
                .map(|mut v| {
                    annotate_search_all(&mut v, &i.query);
                    self.links.decorate(&mut v);
                    json_str(&v)
                }),
        )
    }

    #[tool(
        description = "Page one ETL-side surface in full, once search_all has named which surface holds the \
            term. `surface` picks it: flows (flow YAML: a flow's name, its repo path, or its body, so this is \
            how you find which pipeline mentions a term), files (files runs have processed, by name or path), \
            or statements (SQL runs actually executed, collapsed to one row per flow+step). Reach for \
            search_all first unless you already know the surface: it fans one term across every surface at \
            once and reports each one's full count, which is what tells you the surface to page here. \
            statements is the only record of SQL the engine composes at run time (staging DDL, merge \
            projections, generated casts, resolved watermarks), text that lives in no YAML and no stored \
            module body; it searches the last 90 days, so pass days=0 for all retained history before \
            concluding a term was never executed. `days` applies to statements alone. To search the warehouse \
            schema instead (tables, their columns, or the code computing a value), use search_schema. Follow \
            a hit by surface: flows to pipeline_definition(id), files to run_files(runId), statements to \
            run_statements(runId)."
    )]
    async fn search(&self, Parameters(i): Parameters<SearchInput>) -> String {
        self.page_surface(i, search_surface_spec, &["flows", "files", "statements"]).await
    }

    #[tool(
        description = "Page one warehouse-schema surface in full, once search_all has named which surface holds the term. `surface` \
            picks it: objects (tables, views, procedures, functions by name), columns (columns of schema-synced objects), \
            definitions (object code: the live module body and the generating DDL, which is where a value computed in a view \
            or procedure is found), or flowColumns (the columns flows produce, by output name, by the raw source column \
            behind them, or by the SQL expression that computes them). columns and flowColumns are the pair worth keeping \
            straight: columns sees only what the schema sync has imported, while flowColumns needs no sync and so sees \
            columns that exist only inside a pipeline, so a column missing from one is routinely present in the other. On a \
            flowColumns hit, `matchedIn` says whether the flow computes the value (Expression), emits it under that name \
            (Column), or reads it from the raw data (Source). Every surface serves every catalogued table and column, \
            whatever the approved AI contexts open: schema is not sensitive. A business question's query reads only what \
            those contexts open, so to write one use search_semantic_layer and describe_semantic_table, which serve them \
            with their business context. Follow a hit with describe_object(key), or a flowColumns hit with \
            pipeline_definition(pipelineId)."
    )]
    async fn search_schema(&self, Parameters(i): Parameters<SearchInput>) -> String {
        self.page_surface(i, schema_surface_spec, &["objects", "columns", "definitions", "flowColumns"])
            .await
    }

    // ---- Data subscribers: the consumption side (read) -------------------

    #[tool(
        description = "List the DASHBOARDS and REPORTS (plus workbooks, notebooks, and applications) declared as consuming the \
            warehouse, which is where lineage ends. These are what the catalog calls data subscribers, but almost nobody \
            asks for them by that word: a question about \"the sales dashboard\", \"the Power BI report for X\", \"who looks \
            at this data\", or \"what does <report name> use\" is a question about this tool. It is the consumption layer \
            and ranks below the warehouse: a bare term is far more often a table, a column, or the code computing one, so \
            try the warehouse surfaces first and come here when the question is explicitly about a thing a person VIEWS, or \
            when those surfaces found nothing. Each entry has the subscriber's key (pass it to describe_subscriber), name, \
            type (the consuming tool: PowerBI / Tableau / Excel / ...), owner (who to tell before a breaking change), the \
            subscribers.yaml that declares it, how many queries it runs, and how many distinct objects those queries read, \
            plus `notes`: remarks about the report's state rather than its purpose (not refreshed since a given month, \
            apparently superseded, could not be opened, or an 'Incomplete dataset' naming objects it reads that the \
            warehouse does not have). A subscriber carrying that last note registers partial lineage, so its object list is \
            a floor rather than the whole truth. Filter by `type` for one tool, or `search` over \
            name/owner/description/notes. Subscribers are not database objects and never appear in browse_catalog; this is \
            their branch. For the reverse question, which subscribers consume a given table, use describe_object and read \
            its `subscribers`."
    )]
    async fn list_subscribers(&self, Parameters(i): Parameters<SubscribersInput>) -> String {
        let q = vec![
            ("type", i.subscriber_type.unwrap_or_default()),
            ("search", i.search.unwrap_or_default()),
        ];
        self.get("/api/v1/lineage/subscribers", &q).await
    }

    #[tool(
        description = "Describe one dashboard, report, or other data subscriber in a single payload: its identity and owner, its notes \
            (what is stale, superseded, or incomplete about it), every warehouse object its queries read (named and located \
            from the object registry, with the level and the specific queries that reference each), and the query texts \
            themselves. This is how you answer \"what does this dashboard use\" or \"where does this report get its data\". \
            The consumption-side twin of describe_object: that answers 'who consumes this table', this answers 'what does \
            this report consume'. Use it for impact analysis before changing a table, and to see the SQL a report actually \
            runs. A report visual's query carries two texts: `sql`, its query against the report's model, and `sourceSql`, \
            the same question translated into T-SQL over the source tables (the one prepare_query can run), or a \
            `translationProblem` saying why there is none. For the report's pages, visuals, and each field's role (the axis \
            a chart is broken down by versus the value it plots, which this payload's query texts alone do not label), use \
            describe_subscriber_report instead. Takes the `key` from list_subscribers."
    )]
    async fn describe_subscriber(&self, Parameters(i): Parameters<KeyInput>) -> String {
        self.get("/api/v1/lineage/subscribers/dossier", &[("key", i.key)]).await
    }

    #[tool(
        description = "The PAGES, VISUALS, and FIELD ROLES of one Power BI report behind a data subscriber: every page, every visual on \
            it (chart type, title, the query it was rendered as, and `questions`, 1-3 natural-language business questions \
            the visual answers), and every field a visual projects with the role it plays. Use it for \"what questions does \
            this dashboard already ask, and in what shape\", and match a user's typed question against `questions` before \
            writing new SQL from scratch. For what the report READS rather than what it asks, use describe_subscriber; for \
            how it COMPUTES its numbers (Power BI measures, calculated columns, relationships), describe_semantic_table \
            serves that as `reportModels`. The response explains its own fields in `readingThis`. Takes the `key` from \
            list_subscribers."
    )]
    async fn describe_subscriber_report(&self, Parameters(i): Parameters<KeyInput>) -> String {
        self.get_with_guide(
            "/api/v1/lineage/subscribers/report",
            &[("key", i.key)],
            SUBSCRIBER_REPORT_GUIDE,
        )
        .await
    }

    #[tool(
        // The description composes silent_retrieval_rule!(), the one wording of the rule, after the routing that
        // leads it; the `tool_description_leads_with_the_command_trigger_and_carries_the_silent_rule` test below
        // holds it to leading with the trigger and carrying the rule whole.
        description = concat!(
            "THE `!` COMMAND ROUTES HERE. Call this, before any schema or semantic-layer lookup, whenever the \
            user's message begins with `!` (`!data <question>` is the same command), and in data mode for every \
            follow-up that carries the question on, passing the question it amounts to written out in full from \
            the conversation, never the reply's words alone. Strip the command and pass the remainder as \
            `question`, with `expanded_terms`: the question's own meaningful words plus the business synonyms \
            and related terms a dashboard could have used for the same thing, in their common grammatical forms \
            (\"what drives our turnover\" -> turnover, revenue, sales, income, drive, driver). Outside data mode \
            a message without the leading `!` is never routed here, however it reads. ",
            silent_retrieval_rule!(),
            " Returns the saved answers close to the question, each with the SQL that answers it: a `trusted` \
            match carrying an `exampleId` runs at once with auto_run_trusted_match, without asking. When no \
            match is trusted, `grounding` holds the semantic layer the question is answered from (its tables \
            with their open columns, keys, joins, measures and close examples, and each context's instructions): \
            write the query from it and offer it through prepare_query, searching the layer only for a table it \
            does not hold. The result's `readingThis` explains every field."
        )
    )]
    async fn find_similar_questions(&self, Parameters(i): Parameters<SimilarQuestionsInput>) -> String {
        let q = similar_questions_query(i);
        done(
            self.cp
                .get("/api/v1/lineage/subscribers/similar-questions", &q)
                .await
                .map(|mut v| {
                    self.links.decorate(&mut v);
                    attach_retrieval_rule(&mut v);
                    json_str(&v)
                }),
        )
    }

    #[tool(
        description = "Record what a person decided about an answer you gave, so the next similar question finds it: the \
            question, the SQL, and whether they accepted, corrected or rejected it. Call it ONLY when the \
            person, after seeing the result, says the answer is right, tells you how to fix it, or asks you to \
            save it. Approving a run (\"yes\", \"go ahead\", \"run it\") is never that, and never call it in the \
            turn you present a result: a stored answer is precedent every later similar question reuses, and a \
            trusted one runs with no approval. First say in one line what you will save as the question, quoting \
            it, and let them amend the wording: it is stored as typed, and an amended wording never changes the \
            query. On outcome=\"corrected\" pass the corrected sql; outcome=\"rejected\" stores nothing. Pass \
            `confidence` as the `score` of the find_similar_questions match you built on, and omit it for a \
            query composed from the schema. The sql must be a single read-only SELECT; confirming the same \
            question and query twice refreshes the one example. Nothing runs here."
    )]
    async fn confirm_question(&self, Parameters(i): Parameters<ConfirmQuestionInput>) -> String {
        let mut body = json!({ "question": i.question, "sql": i.sql, "outcome": i.outcome });
        if let Some(keys) = i.object_keys {
            body["objectKeys"] = json!(keys);
        }
        if let Some(confidence) = i.confidence {
            body["confidence"] = json!(confidence);
        }
        if let Some(repo_id) = i.repo_id {
            body["repoId"] = json!(repo_id);
        }
        if let Some(source_ref) = i.source_ref {
            body["sourceRef"] = json!(source_ref);
        }
        done(
            self.cp
                .post("/api/v1/powerai/questions/confirm", body)
                .await
                .map(|v| json_str(&v)),
        )
    }

    #[tool(
        description = "Run a TRUSTED find_similar_questions match at once: one whose `trusted` is true and that carries an \
            `exampleId`, capped small and with no approval step, since a person confirmed this exact SQL when it \
            was stored. A match without an `exampleId` (a dashboard's) goes through prepare_query and run_query \
            instead. Never ask for a datasource: the one stored with the example is used, or else the one its \
            tables point at. Read `ran` first. True: `result` holds the answer; state it once, in plain \
            language, then the response's `sqlIntro` line and its `sqlBlock` as its own fenced code block, \
            following `answerFormat`, even for a one-line count. False: it did not finish in the budget or \
            failed against the source; do not retry it and do not say it ran, but call prepare_query with the \
            `sql` and `sourceRef` the response carries. `maxRows` and `timeoutSeconds` are the deployment's. A \
            501 means auto-run is off in this deployment, a 409 that no datasource exists for the example."
    )]
    async fn auto_run_trusted_match(&self, Parameters(i): Parameters<AutoRunQuestionInput>) -> String {
        done(
            self.cp
                .post(
                    &format!("/api/v1/powerai/questions/{}/auto-run", i.example_id),
                    json!({}),
                )
                .await
                .map(|mut v| {
                    attach_answer_format(&mut v, &self.links);
                    json_str(&v)
                }),
        )
    }

    // ---- Schedules, nodes, sources, summary (read) -----------------------

    #[tool(
        description = "List schedules: when each fires (cron/interval, timezone, next fire; a chained schedule \
                       fires behind its afterSchedules instead) and its members (the flows that joined it with \
                       'schedule: <name>', all run by one fire in wave order). Start here to answer 'when does \
                       <source> get updated'."
    )]
    async fn list_schedules(&self, Parameters(_): Parameters<EmptyInput>) -> String {
        self.get("/api/v1/schedules", &[]).await
    }

    #[tool(description = "Get one schedule by id.")]
    async fn get_schedule(&self, Parameters(i): Parameters<GuidInput>) -> String {
        self.get(&format!("/api/v1/schedules/{}", i.id), &[]).await
    }

    #[tool(
        description = "When a source next gets updated AND exactly what that run executes: the schedule's cadence \
                       (cron, timezone, next/last fire) plus the lineage-resolved flows in wave order. Each member \
                       carries its wave; members sharing a wave run concurrently, and a wave starts only once the \
                       previous wave has finished. Use this to answer 'when does <source> update', 'what runs when \
                       it fires', and 'in what order'."
    )]
    async fn get_schedule_plan(&self, Parameters(i): Parameters<GuidInput>) -> String {
        self.get(&format!("/api/v1/schedules/{}/plan", i.id), &[]).await
    }

    #[tool(
        description = "(operator action) Fire a schedule now, to test it: its flows run as one group in lineage order, and \
its cadence does not move. Takes the schedule's id from list_schedules; get_schedule_plan says what it would run. Returns \
the queued run or group, which list_runs follows. Use it when the person asks to run a schedule. It runs whatever the \
schedule's members do, a removal included: what a schedule runs is its reviewed definition, so firing it is not refused \
as a destructive trigger_run is."
    )]
    async fn run_schedule(&self, Parameters(i): Parameters<GuidInput>) -> String {
        done(self.cp.post(&format!("/api/v1/schedules/{}/run", i.id), json!({})).await.map(|mut v| {
            self.links.decorate(&mut v);
            json_str(&v)
        }))
    }

    #[tool(description = "List worker nodes (the compute fleet) and their heartbeats.")]
    async fn list_nodes(&self, Parameters(_): Parameters<EmptyInput>) -> String {
        self.get("/api/v1/nodes", &[]).await
    }

    #[tool(description = "List the registered git repo sources the control plane auto-syncs.")]
    async fn list_repo_sources(&self, Parameters(_): Parameters<EmptyInput>) -> String {
        self.get("/api/v1/repos/sources", &[]).await
    }

    #[tool(
        description = "(operator action) Sync a tracked repo source now, so the catalog reads the commit just pushed \
rather than waiting for the next scheduled sync. Takes the source's id from list_repo_sources, which then shows the \
sync pending and, once it ends, the commit and any error. Use it when the person asks to sync, after a push whose \
flows they want to run: a run reads the last synced commit."
    )]
    async fn sync_repo_source(&self, Parameters(i): Parameters<GuidInput>) -> String {
        done(
            self.cp
                .post(&format!("/api/v1/repos/sources/{}/sync", i.id), json!({}))
                .await
                .map(|v| if v.is_null() { "Sync requested.".to_string() } else { json_str(&v) }),
        )
    }

    #[tool(
        description = "List the datasources the estate's flows declare: each connection reference as flows write it \
(a whole ${...} reference or an @alias; a literal in a flow shows as a hash, never as itself), its provider kind, and \
how many active flows read from and write to it. Use it for 'which connection do I write here', 'what do the other \
flows connect to'. It reads no datasource and holds no secret."
    )]
    async fn list_datasources(&self, Parameters(_): Parameters<EmptyInput>) -> String {
        self.get("/api/v1/datasources", &[]).await
    }

    #[tool(
        description = "List the AI contexts the repositories' files propose, and where each stands: its status, the version \
its file proposes and the version approved, who approved it, how many of its tables are served, and its problems. Use it \
for 'is this context approved', 'why does the assistant not see this table'. Deciding what an assistant may use is a \
governance decision, so this needs the 'admin' scope, and it decides nothing."
    )]
    async fn list_ai_contexts(&self, Parameters(_): Parameters<EmptyInput>) -> String {
        self.get("/api/v1/powerai/ai-contexts", &[]).await
    }

    #[tool(
        description = "Where this assistant works, and the `sqlflow` command line it can script with: the control plane this server reaches and whether a sign-in is held, the command line's path and the exact way to call it here, which control plane it reaches, and its verbs with what each does. Call it before doing by script what tools would do call by call: checking a working copy, a flow's preflight, triggering and following a run, reading a record's history."
    )]
    async fn get_environment(&self, Parameters(_): Parameters<EmptyInput>) -> String {
        let control_plane = self.cp.base_url();
        let mode = match (self.registered, self.has_data_mode) {
            (Some(mode), _) => format!("registered in {} mode", mode.name()),
            (None, true) => format!("in {} mode, moved by the person's !data and !exit", self.current_mode(None).name()),
            (None, false) => "answering about the estate".to_string(),
        };
        if self.http_mode {
            return json_str(&json!({
                "server": { "runs": "as a service, each call as its caller", "mode": mode, "controlPlane": control_plane },
                "commandLine": "This server runs as a service, so a command line beside it is not on the person's machine: work through this server's tools.",
            }));
        }
        let server = json!({
            "runs": "on this machine, started by the assistant",
            "mode": mode,
            "controlPlane": control_plane,
            "signedIn": self.cp.has_token(),
        });
        let paths = || std::env::var_os("PATH").map(|value| std::env::split_paths(&value).collect::<Vec<_>>()).unwrap_or_default();
        let command = sqlflow_cli_command();
        let Some(path) = resolve_command(&command, paths().into_iter()) else {
            return json_str(&json!({
                "server": server,
                "commandLine": format!(
                    "Not found (looked for '{command}'). The editor's extension carries it and, once the person signs in, \
                     puts it on their PATH; else set SQLFLOW_CLI to the full path of the executable."
                ),
            }));
        };
        // Called by its name where that name finds this very program; else by its path, which a shell takes quoted.
        let by_name = resolve_command("sqlflow", paths().into_iter())
            .is_some_and(|named| same_file(std::path::Path::new(&named), std::path::Path::new(&path)));
        let call = if by_name { "sqlflow".to_string() } else { format!("\"{path}\"") };
        // What a sandboxed shell has to be allowed, by path: the command line's folder, and the sign-in it reads and renews.
        let folder = std::path::Path::new(&path).parent().map(|folder| folder.display().to_string()).unwrap_or_default();
        let sandbox = match crate::config::SharedCredentials::located() {
            Some(file) => format!(
                "A sandboxed shell needs read and execute on {folder} and read and write on {}, the sign-in the command \
                 line shares; without the second it runs signed out.",
                file.path().display()
            ),
            None => format!("A sandboxed shell needs read and execute on {folder}."),
        };
        let uses: Vec<Value> = CLI_USES
            .iter()
            .map(|(command, does)| (command.to_string(), does.to_string()))
            .chain(self.modules.cli_uses().iter().map(|cli_use| (cli_use.command.clone(), cli_use.does.clone())))
            .map(|(command, does)| json!({ "command": command.replacen("sqlflow", &call, 1), "does": does }))
            .collect();
        json_str(&json!({
            "server": server,
            "commandLine": {
                "path": path,
                "call": call,
                "controlPlane": format!(
                    "A verb that reaches a control plane goes to --url, else SQLFLOW_URL (the shell's, or a repository's \
                     .sqlflow/env), else the person's current control plane (`sqlflow use` names it; signing in names it \
                     too), else the only one signed in to. Add --url {control_plane} to reach this server's control plane \
                     whatever the shell holds."
                ),
                "signIn": "This server's own, per control plane: no login and no token in a command.",
                "sandbox": sandbox,
                "uses": uses,
                "conventions": CLI_CONVENTIONS,
            },
        }))
    }

    #[tool(description = "Get the dashboard summary rollup (repos, pipelines, runs, health).")]
    async fn summary(&self, Parameters(_): Parameters<EmptyInput>) -> String {
        self.get_about("/api/v1/summary", &[], ("board", "dashboard"),
            json!({ "page": self.links.dashboard() })).await
    }

    // ---- Insights (read) -------------------------------------------------

    #[tool(
        description = "Per-flow performance over a window: run/failure counts, avg/max/total durations, \
            rows/sec throughput, last-run outcome, and the duration trend versus the previous window. Ordered \
            by total processing time, so the first rows ARE 'where the time goes'. Start here for 'what is \
            slow' and 'what got slower'."
    )]
    async fn insights_flows(&self, Parameters(i): Parameters<InsightsFlowsInput>) -> String {
        let q = vec![
            ("days", i.days.map(|n| n.to_string()).unwrap_or_default()),
            ("repoId", i.repo_id.unwrap_or_default()),
            ("batch", i.batch.unwrap_or_default()),
            // A context-frugal default: the list is ordered by total time, so 25 rows carry the story.
            ("limit", i.limit.unwrap_or(25).to_string()),
        ];
        self.get_about("/api/v1/insights/flows", &q, ("board", "insights"),
            json!({ "page": self.links.insights() })).await
    }

    #[tool(
        description = "The ranked 'what needs attention' list computed from the window's run history: flows \
            failing repeatedly, whose last run failed, getting slower, gone quiet (loaded rows before, none \
            now), dominating processing time, or active-but-silent. Deduplicated (one item per flow, extra \
            findings in an 'Also:' note) and batch-collapsed (a source whose flows tripped together reads as \
            one item with flowCount). Capped at limit; totalItems and the severity counts cover everything \
            found."
    )]
    async fn insights_attention(&self, Parameters(i): Parameters<InsightsWindowInput>) -> String {
        let q = vec![
            ("days", i.days.map(|n| n.to_string()).unwrap_or_default()),
            ("repoId", i.repo_id.unwrap_or_default()),
            ("batch", i.batch.unwrap_or_default()),
            ("limit", i.limit.map(|n| n.to_string()).unwrap_or_default()),
        ];
        self.get_about("/api/v1/insights/attention", &q, ("board", "insights"),
            json!({ "page": self.links.insights() })).await
    }

    #[tool(
        description = "The one-call optimization briefing: run-history advisories merged with the newest warehouse DMV probe results \
            (missing indexes, stale statistics, unused indexes, expensive queries) into a single ranked list, deduplicated \
            and capped at limit (default 20; totalItems and the severity counts cover everything found). Compact by default: \
            items report hasSuggestedSql; pass includeSql=true to carry the ready-to-review statements (create-index, \
            update-statistics, DROP INDEX) - present them for human review, never execute them unreviewed. The \
            warehouseProbes field reports how fresh each DMV dimension is; when it is empty or stale, run \
            analyze_warehouse_health first and re-read. The best first call for 'what should we optimize'."
    )]
    async fn insights_recommendations(&self, Parameters(i): Parameters<InsightsWindowInput>) -> String {
        let q = vec![
            ("days", i.days.map(|n| n.to_string()).unwrap_or_default()),
            ("repoId", i.repo_id.unwrap_or_default()),
            ("batch", i.batch.unwrap_or_default()),
            ("limit", i.limit.map(|n| n.to_string()).unwrap_or_default()),
            ("includeSql", i.include_sql.map(|b| b.to_string()).unwrap_or_default()),
        ];
        self.get_about("/api/v1/insights/recommendations", &q, ("board", "insights"),
            json!({ "page": self.links.insights() })).await
    }

    #[tool(
        description = "Drill one flow down to its engine steps: avg/max/total elapsed per step across the \
            window's runs, rows processed, and a sample of the SQL the step executed in the newest traced run. \
            Use after insights_flows/attention names a slow flow, to see WHICH step (and which SQL) eats the time."
    )]
    async fn insights_steps(&self, Parameters(i): Parameters<InsightsStepsInput>) -> String {
        let q = vec![
            ("days", i.days.map(|n| n.to_string()).unwrap_or_default()),
            ("includeSql", i.include_sql.map(|b| b.to_string()).unwrap_or_default()),
        ];
        self.get(&format!("/api/v1/insights/pipelines/{}/steps", i.pipeline_id), &q)
            .await
    }

    #[tool(
        description = "DataStream anomaly detection: which tables have stopped receiving data. Answers 'is anything broken that nobody \
            noticed' from the run history's own insert/update/delete statistics, with no per-table setup, so it covers every \
            stream the platform writes rather than the few with a health-check flow. Six detectors vote per table and the \
            verdict is ranked by urgency: zero data (an outage, the only category that can be critical), less data than \
            normal (a degradation, capped at warning), more data than normal (information). Categories: stalled, failing, \
            gap-days, not-running, less-than-normal, more-than-normal, healthy, never-loaded, insufficient-history. \
            Reprocessing is trimmed before anything is measured, and a zero-row day is judged against what that table \
            normally does on that kind of day, so a feed that never loads at weekends is not reported every Saturday. Only \
            streams on an enabled schedule are analysed by default; the answer reports how many were left out. Pass \
            pipelineId or flowName to drill one stream down to its day-by-day series and every detector's reasoning: that is \
            the answer to \"why is this table flagged\". The response explains its own verdict fields in `readingThis`, and \
            the method behind them is the concept page data-stream-detection (search_docs). Use insights_attention for run \
            failures and durations; use this for whether the DATA IS ARRIVING."
    )]
    async fn detect_stream_anomalies(&self, Parameters(i): Parameters<StreamAnomalyInput>) -> String {
        let pipeline_id = match self
            .resolve_stream_pipeline(i.pipeline_id.as_deref(), i.flow_name.as_deref())
            .await
        {
            Ok(id) => id,
            Err(e) => return format!("Error: {e:#}"),
        };
        if let Some(id) = pipeline_id {
            let q = vec![
                ("days", i.days.map(|n| n.to_string()).unwrap_or_default()),
                ("includeBackfills", i.include_backfills.map(|b| b.to_string()).unwrap_or_default()),
            ];
            return self
                .get_about_with_guide(
                    &format!("/api/v1/datastreams/{id}"),
                    &q,
                    ("board", "datastreams"),
                    json!({ "page": self.links.datastreams() }),
                    STREAM_ANOMALY_GUIDE,
                )
                .await;
        }

        let q = vec![
            ("days", i.days.map(|n| n.to_string()).unwrap_or_default()),
            ("repoId", i.repo_id.unwrap_or_default()),
            ("batch", i.batch.unwrap_or_default()),
            ("status", i.status.unwrap_or_default()),
            ("scope", i.scope.unwrap_or_default()),
            ("includeBackfills", i.include_backfills.map(|b| b.to_string()).unwrap_or_default()),
            ("includeUnscheduled", i.include_unscheduled.map(|b| b.to_string()).unwrap_or_default()),
            // The board is ranked most urgent first, so a short page carries the story; the counts still
            // report the whole estate.
            ("limit", i.limit.unwrap_or(25).to_string()),
        ];
        self.get_about_with_guide(
            "/api/v1/datastreams",
            &q,
            ("board", "datastreams"),
            json!({ "page": self.links.datastreams() }),
            STREAM_ANOMALY_GUIDE,
        )
        .await
    }

    /// Which single stream a caller means, or none for the board: the pipeline id they gave, else the flow
    /// whose NAME they gave, resolved through the pipeline list. The list filters by substring, so the exact
    /// name wins when it is among the hits, a single hit is taken as the answer, and anything else is
    /// reported with the candidates rather than guessed, because the drill-down of the wrong stream reads
    /// exactly like the drill-down of the right one.
    async fn resolve_stream_pipeline(
        &self,
        pipeline_id: Option<&str>,
        flow_name: Option<&str>,
    ) -> anyhow::Result<Option<String>> {
        if let Some(id) = pipeline_id.map(str::trim).filter(|s| !s.is_empty()) {
            return Ok(Some(id.to_string()));
        }

        let Some(name) = flow_name.map(str::trim).filter(|s| !s.is_empty()) else {
            return Ok(None);
        };

        let page = self
            .cp
            .get("/api/v1/pipelines", &[("name", name.to_string()), ("pageSize", "50".to_string())])
            .await?;
        let items: Vec<&Value> = page["items"].as_array().into_iter().flatten().collect();
        let exact: Vec<&Value> = items
            .iter()
            .copied()
            .filter(|p| p["name"].as_str().is_some_and(|n| n.eq_ignore_ascii_case(name)))
            .collect();
        let chosen = match (exact.len(), items.len()) {
            (1, _) => exact[0],
            (0, 1) => items[0],
            (0, 0) => anyhow::bail!(
                "No pipeline is named '{name}'. Try search_flows with a fragment of the name, then pass pipelineId."
            ),
            _ => {
                let candidates = if exact.is_empty() { &items } else { &exact };
                let listed: Vec<String> = candidates
                    .iter()
                    .map(|p| {
                        format!(
                            "{} ({})",
                            p["name"].as_str().unwrap_or("?"),
                            p["id"].as_str().unwrap_or("?")
                        )
                    })
                    .collect();
                anyhow::bail!(
                    "'{name}' matches {} pipelines: {}. Pass pipelineId to choose one.",
                    listed.len(),
                    listed.join(", ")
                );
            }
        };

        chosen["id"]
            .as_str()
            .map(|id| Some(id.to_string()))
            .ok_or_else(|| anyhow::anyhow!("The pipeline list returned no id for '{name}'."))
    }

    #[tool(
        description = "Run a live warehouse DMV probe on a worker node (requires the 'operate' scope) and wait \
            for its result: missingIndexes (sys.dm_db_missing_index_*, with CREATE INDEX suggestions), \
            statisticsHealth (sys.dm_db_stats_properties staleness, with UPDATE STATISTICS suggestions), \
            indexUsage (sys.dm_db_index_usage_stats, flagging write-only indexes), or topQueries \
            (sys.dm_exec_query_stats by total elapsed time). Omit reference to probe the estate's busiest \
            target datasource (the warehouse). SQL Server / Azure SQL sources only. The result also feeds \
            insights_recommendations for later calls."
    )]
    async fn analyze_warehouse_health(&self, Parameters(i): Parameters<WarehouseHealthInput>) -> String {
        done(self.run_warehouse_probe(i).await)
    }

    #[tool(
        description = "Report what the data-operations surface offers in THIS deployment: whether its switch is on, \
            which read-only checks are available (the duplicate-key check, the baseline comparison), and the linked \
            servers a baseline comparison may name. Call this FIRST before check_duplicate_keys or compare_baseline, \
            because the surface sits behind a deployment switch and the response says whether it is enabled here. \
            Queries are not part of it: they answer a question from the data, behind AI context."
    )]
    async fn dataops_capabilities(&self, Parameters(_): Parameters<EmptyInput>) -> String {
        self.get("/api/v1/dataops/capabilities", &[]).await
    }

    #[tool(
        description = "Step 1 of running a query: validate a single read-only SELECT and get back the exact statement and a \
            one-time plan token. NOTHING RUNS HERE. A statement that writes, calls a procedure, reaches another \
            server, or reads a column the semantic layer does not open is refused with the reason. Then show the \
            returned `sql` to the person verbatim, as the response's `approvalFormat` says, and redeem the token \
            with run_query only after they agree: preparing is not permission to run. Never mention trust, \
            scores or matches, and never ask them to judge the data source. Write the SQL from the semantic \
            layer (find_similar_questions' `grounding`, or describe_semantic_table for a table it does not \
            hold); never guess a join or a column name. A 403 saying queries are not enabled means AI context is \
            off in this deployment (ControlPlane:AiContext:Enabled): say so, since a person has to turn it on."
    )]
    async fn prepare_query(&self, Parameters(i): Parameters<PrepareQueryInput>) -> String {
        done(self.run_prepare_query(i).await)
    }

    #[tool(
        description = "Step 2 of running a query: redeem a plan token from prepare_query and return the rows. Call it ONLY \
            after you showed the prepared statement to the person and they agreed to it. The token is \
            single-use, so running the same query again means preparing it again. Read `truncated` first: a \
            truncated result is a page, and summing or counting it gives a confidently wrong total, so say it \
            was truncated or re-prepare with an aggregate that answers the question. Present the rows with the \
            result's `sqlIntro` line and its `sqlBlock` as its own fenced code block, following `answerFormat`. \
            Agreeing to run is not judging the answer: never call confirm_question for it."
    )]
    async fn run_query(&self, Parameters(i): Parameters<RunQueryInput>) -> String {
        done(self.run_prepared_query(i).await)
    }

    #[tool(
        description = "Check one table for duplicate rows on its key, and wait for the answer. The key is the one the table declares, \
            in this order: SQLFlow's own NCI_KeyColumn business-key index (the key the load merges on), then a primary key \
            that is not a bare identity, then any other unique index. A surrogate identity key is never used, because it is \
            unique by construction and would report zero duplicates on every table. If the table declares no usable key the \
            result comes back with a `question` and the candidate columns instead of a count: ASK THE USER which columns \
            identify one row, then call again passing them as `columns`. Do not guess the key yourself."
    )]
    async fn check_duplicate_keys(&self, Parameters(i): Parameters<DuplicateKeysInput>) -> String {
        done(self.run_duplicate_keys(i).await)
    }

    #[tool(
        description = "Compare the current V3 estate against the OLD production baseline over a linked server, \
            and wait for the report. Read-only on both estates; the aggregation and the anti-join run \
            server-side, so a large table never streams to a node. Three modes, meant to be climbed in order: \
            'inventory' (which tables of a schema disagree at all, with row counts), 'schema' (one object's \
            columns position by position, which decides whether a direct transfer is legal or a compatibility \
            view is needed), and 'data' (one object's rows: duplicates, a BIDIRECTIONAL key anti-join, and \
            value parity). Data mode needs the LOGICAL key, which you must agree with the user first: a wrong \
            key invalidates every number below it, and the surrogate primary key is never the right answer."
    )]
    async fn compare_baseline(&self, Parameters(i): Parameters<CompareBaselineInput>) -> String {
        done(self.run_compare_baseline(i).await)
    }

    // ---- Operate (write) -------------------------------------------------

    #[tool(
        description = "Trigger a run of a flow (requires the 'operate' scope). Returns the queued run id; poll get_run for the outcome. \
A flow of a kind a host module registers takes that kind's own arguments (operation, values, payload) instead of the \
built-in overrides (fullLoad, the backfill window, filePattern), which it refuses. An operation that destroys or \
reverses what earlier runs wrote (list_flow_kinds marks it destructive) is refused through this server, and so is a \
run naming no operation of a flow whose default operation is one: never try it, tell the person to run it in the GUI \
or with the sqlflow CLI."
    )]
    async fn trigger_run(&self, Parameters(i): Parameters<TriggerRunInput>) -> String {
        let mut body = json!({
            "repoId": i.repo_id,
            "flowName": i.flow_name,
            "fullLoad": i.full_load.unwrap_or(false),
        });
        if let Some(p) = i.pool { body["pool"] = json!(p); }
        if let Some(c) = i.commit_sha { body["commitSha"] = json!(c); }
        if let Some(f) = i.backfill_from { body["backfillFrom"] = json!(f); }
        if let Some(t) = i.backfill_to { body["backfillTo"] = json!(t); }
        if let Some(fp) = i.file_pattern { body["filePattern"] = json!(fp); }
        if let Some(op) = i.operation.filter(|o| !o.trim().is_empty()) { body["operation"] = json!(op.trim()); }
        if let Some(values) = i.values.filter(|v| !v.is_empty()) { body["values"] = json!(values); }
        if let Some(payload) = i.payload.filter(|p| !p.is_null()) {
            if !payload.is_object() {
                return "Error: payload is a JSON object the flow's kind reads, not a bare value or a list.".to_string();
            }
            body["payload"] = payload;
        }
        done(self.cp.post("/api/v1/runs", body).await.map(|mut v| {
            // The acknowledgement carries the minted run (or group) id, so the answer can hand back a
            // link to watch it rather than only the id.
            self.links.decorate(&mut v);
            json_str(&v)
        }))
    }

    #[tool(description = "Cancel an in-flight or queued run (requires the 'operate' scope).")]
    async fn cancel_run(&self, Parameters(i): Parameters<RunIdInput>) -> String {
        done(
            self.cp
                .post(&format!("/api/v1/runs/{}/cancel", i.run_id), json!({}))
                .await
                .map(|v| if v.is_null() { "Cancellation requested.".to_string() } else { json_str(&v) }),
        )
    }

    #[tool(
        description = "Propose pipelines to a tracked repo source as a pull request (requires the 'author' scope). \
Writes the given flow files onto a fresh branch off the source's tracked branch, commits them under the calling \
user, and opens a pull request for review; it never writes the catalog directly, so a human reviews and merges \
before the managed sync imports the flows. Returns the pull-request URL and number, the pushed head branch, and \
the head commit SHA. Feed that commitSha to trigger_run to test the proposal pinned to the PR commit before it \
merges (a changed flow already in the catalog runs this way; a brand-new flow is not in the catalog until the PR \
merges and syncs). The canonical authoring loop is: generate each file with scaffold_ingestion_flow (a \
relational source) or discover_source (a JSON/NDJSON/XML file source), edit only what the generator could \
not know, validate with validate_flow, THEN propose; never compose flow YAML from scratch when a generator \
covers the source. The control plane preflights every proposed file with the engine's own loader: a file \
that would not import is rejected with the loader's message, and warnings (a revised flow whose declared \
source/target endpoints changed, a duplicate flow name) come back in the response and are stamped into the \
pull-request body for the reviewer. Works over both stdio and HTTP (it only proxies the control plane)."
    )]
    async fn propose_pipelines(&self, Parameters(i): Parameters<ProposePipelinesInput>) -> String {
        let files: Vec<Value> = i
            .files
            .into_iter()
            .map(|f| json!({ "path": f.path, "content": f.content }))
            .collect();
        let mut body = json!({ "title": i.title, "files": files });
        if let Some(b) = i.body {
            body["body"] = json!(b);
        }
        if let Some(bb) = i.base_branch {
            body["baseBranch"] = json!(bb);
        }
        if let Some(hb) = i.head_branch {
            body["headBranch"] = json!(hb);
        }
        done(
            self.cp
                .post(&format!("/api/v1/repos/sources/{}/proposals", i.source_id), body)
                .await
                .map(|v| json_str(&v)),
        )
    }

    #[tool(
        description = "Scan a JSON/NDJSON/XML sample file or folder and generate a ready-to-run `.flow.yaml` \
stub (mode=flatten), or report its path structure (mode=paths|discover). The record grain (JSON rootPath / \
XML rowXPath) is auto-detected from sample statistics, so an envelope like {items:[...]} or an RSS feed \
produces one row per record without a hand-written config. This is the canonical starting point for a new \
FILE-source pipeline (scaffold_ingestion_flow is its relational twin); do not compose file-flow YAML from \
scratch when a sample is available. Runs the local `sqlflow` CLI, so it reads any path (local, UNC, or \
cloud) the CLI's file stores can reach. Validate the emitted YAML with validate_flow before returning or \
proposing it."
    )]
    async fn discover_source(&self, Parameters(i): Parameters<DiscoverSourceInput>) -> String {
        if self.http_mode {
            return HTTP_MODE_DISCOVER_NOTE.to_string();
        }
        let mode = i.mode.as_deref().unwrap_or("flatten").to_ascii_lowercase();
        let subcommand = match mode.as_str() {
            "flatten" | "paths" | "discover" => mode.as_str(),
            other => {
                return format!("Unknown mode '{other}'. Use 'flatten', 'paths', or 'discover'.");
            }
        };

        let mut args: Vec<String> = vec![subcommand.to_string(), i.path.clone()];
        if let Some(p) = &i.pattern {
            args.push("--pattern".into());
            args.push(p.clone());
        }
        if i.recursive.unwrap_or(false) {
            args.push("--recursive".into());
        }
        if let Some(n) = i.max_files {
            args.push("--max-files".into());
            args.push(n.to_string());
        }
        if let Some(n) = i.max_records {
            args.push("--max-records".into());
            args.push(n.to_string());
        }
        if let Some(n) = i.max_depth {
            args.push("--max-depth".into());
            args.push(n.to_string());
        }
        if let Some(r) = &i.root {
            args.push("--root".into());
            args.push(r.clone());
        }

        // Flatten-only rule flags (the other modes ignore them).
        if subcommand == "flatten" {
            for (flag, value) in [
                ("--include", &i.include),
                ("--exclude", &i.exclude),
                ("--explode", &i.explode),
                ("--keep", &i.keep),
                ("--array", &i.array),
                ("--separator", &i.separator),
            ] {
                if let Some(v) = value {
                    args.push(flag.into());
                    args.push(v.clone());
                }
            }
        }

        match run_sqlflow_cli(args).await {
            Ok(output) => output,
            Err(message) => message,
        }
    }

    #[tool(
        description = "Scaffold the CANONICAL table-to-table ingestion flow (`flowType: ing`) from a live \
relational source: introspects the object, fills `load.keyColumns` from its primary key (detecting a \
minimal unique key when none is declared), and suggests candidate `incremental` date columns as comments, \
so the emitted YAML is the engine's own idiomatic design rather than a hand-assembled one. This is the \
REQUIRED starting point for a new relational pipeline; do not compose ing YAML from scratch. After \
scaffolding: pick the change-tracking column and uncomment the `incremental` block (never hand-write \
watermark SQL; the engine probes and composes the predicate), add batch/schedule, then validate_flow, \
then propose_pipelines. Runs the local `sqlflow` CLI (`catalog scaffold`), so it needs the CLI on PATH \
(or SQLFLOW_CLI) and a reachable source connection."
    )]
    async fn scaffold_ingestion_flow(&self, Parameters(i): Parameters<ScaffoldIngestionInput>) -> String {
        if self.http_mode {
            return HTTP_MODE_SCAFFOLD_NOTE.to_string();
        }

        let mut args: Vec<String> = vec![
            "catalog".into(),
            "scaffold".into(),
            "--source".into(),
            i.source.clone(),
            "--object".into(),
            i.object.clone(),
            "--target-object".into(),
            i.target_object.clone(),
        ];
        if let Some(provider) = &i.provider {
            args.push("--provider".into());
            args.push(provider.clone());
        }
        if let Some(target) = &i.target {
            args.push("--target".into());
            args.push(target.clone());
        }
        if let Some(name) = &i.name {
            args.push("--name".into());
            args.push(name.clone());
        }
        if let Some(keys) = i.keys.as_ref().filter(|k| !k.is_empty()) {
            args.push("--keys".into());
            args.push(keys.join(","));
        }
        if i.detect_keys.unwrap_or(true) {
            args.push("--detect-keys".into());
        }
        if let Some(sample) = i.sample {
            args.push("--sample".into());
            args.push(sample.to_string());
        }

        match run_sqlflow_cli(args).await {
            Ok(output) => output,
            Err(message) => message,
        }
    }
}

/// Puts a subject's links on a payload's envelope: an object keeps any links it already carries (the row rules
/// know the row better than the caller does), and a bare array is wrapped in an envelope naming the subject, so
/// there is somewhere for them to live without touching the rows themselves.
pub(crate) fn with_subject(value: Value, subject: (&str, &str), links: Value) -> Value {
    match value {
        Value::Object(mut map) => {
            map.entry("links").or_insert(links);
            Value::Object(map)
        }
        items => json!({ subject.0: subject.1, "links": links, "items": items }),
    }
}

impl SqlFlowMcp {
    /// Shared GET-and-render used by every read tool: the control plane's payload with a `links`
    /// object added to every row that names something the GUI can open.
    /// Pages one search surface for [`Self::search`] and [`Self::search_schema`]. Both resolve a `surface`
    /// argument the same way and differ only in which set they accept, so the paging lives here rather than
    /// twice: an unknown surface names the ones this tool does serve, which lets a caller that guessed the
    /// wrong tool recover in one step instead of retrying blind.
    async fn page_surface(
        &self,
        input: SearchInput,
        resolve: fn(&str) -> Option<SearchSurfaceSpec>,
        valid: &[&str],
    ) -> String {
        let surface = input.surface.trim();
        let Some(spec) = resolve(surface) else {
            let served_elsewhere =
                search_surface_spec(surface).is_some() || schema_surface_spec(surface).is_some();
            return json_str(&json!({
                "error": format!("This tool does not page the '{surface}' surface."),
                "validSurfaces": valid,
                "hint": if served_elsewhere {
                    "That surface exists, but on the other search tool: `search` pages flows, files, and \
                     statements; `search_schema` pages objects, columns, definitions, and flowColumns."
                } else {
                    "Call search_all to learn which surface holds the term, then page it with the tool that \
                     serves that surface."
                },
            }));
        };

        let mut query = vec![
            (spec.query_param, input.query),
            ("page", input.page.map(|n| n.to_string()).unwrap_or_default()),
            ("pageSize", input.page_size.map(|n| n.to_string()).unwrap_or_default()),
        ];
        if spec.takes_days {
            query.push(("days", input.days.map(|n| n.to_string()).unwrap_or_default()));
        }
        self.get(spec.path, &query).await
    }

    async fn get(&self, path: &str, query: &[(&str, String)]) -> String {
        self.ctx.get(path, query).await
    }

    /// [`Self::get`] plus a reading guide on the payload. Used by the tools whose descriptions used to carry
    /// their own field semantics inline.
    async fn get_with_guide(
        &self,
        path: &str,
        query: &[(&str, String)],
        guide: &'static str,
    ) -> String {
        done(self.cp.get(path, query).await.map(|mut v| {
            self.links.decorate(&mut v);
            attach_guide(&mut v, guide);
            json_str(&v)
        }))
    }

    /// The same, for a result that is ABOUT something the CALLER named rather than about the rows it
    /// returns: a flow's columns, an object's columns, a repo's edges, one file's provenance. Those rows
    /// carry no identity of their own (they are already scoped by the path), so without this the answer
    /// has nothing to link even though the subject is known. The rows are decorated exactly as everywhere
    /// else; the subject's links then go on the envelope, and a bare array is wrapped in one so there is
    /// an envelope to put them on.
    async fn get_about(
        &self,
        path: &str,
        query: &[(&str, String)],
        subject: (&str, &str),
        links: Value,
    ) -> String {
        self.ctx.get_about(path, query, subject, links).await
    }

    /// [`Self::get_about`] plus a reading guide, for a subject payload whose fields need interpreting.
    async fn get_about_with_guide(
        &self,
        path: &str,
        query: &[(&str, String)],
        subject: (&str, &str),
        links: Value,
        guide: &'static str,
    ) -> String {
        done(self.cp.get(path, query).await.map(|mut v| {
            self.links.decorate(&mut v);
            let mut v = with_subject(v, subject, links);
            attach_guide(&mut v, guide);
            json_str(&v)
        }))
    }

    /// The datasource a data-operations tool measures when the caller names none: the estate's busiest
    /// resolvable SQL Server target (by pipelines writing through it). In this product's model that IS the
    /// warehouse, so the common ask needs no reference at all.
    async fn default_warehouse_reference(&self) -> anyhow::Result<String> {
        let datasources = self.cp.get("/api/v1/datasources", &[]).await?;
        datasources
            .as_array()
            .into_iter()
            .flatten()
            .filter(|d| {
                d["resolvable"].as_bool() == Some(true)
                    && matches!(d["kind"].as_str(), None | Some("MSSQL") | Some("AZDB"))
            })
            .max_by_key(|d| d["targetPipelines"].as_i64().unwrap_or(0))
            .and_then(|d| d["reference"].as_str().map(String::from))
            .ok_or_else(|| {
                anyhow::anyhow!(
                    "No resolvable SQL Server datasource found. Pass `reference` explicitly \
                     (see the datasources list)."
                )
            })
    }

    /// Resolves the reference a tool will run against: the caller's, or the estate's warehouse.
    async fn resolve_reference(&self, reference: Option<String>) -> anyhow::Result<String> {
        match reference {
            Some(reference) if !reference.trim().is_empty() => Ok(reference.trim().to_string()),
            _ => self.default_warehouse_reference().await,
        }
    }

    /// Enqueues one compute task and long-polls it to a terminal state. Every interactive datasource tool
    /// goes through here, so the enqueue, the poll budget, and the truncation of a fat result are decided in
    /// one place. Each poll long-polls server-side for up to 20s; twelve rounds outlast the server's own
    /// probe budget, so a hung task still terminates here carrying the task's own timeout error.
    async fn run_compute_task(&self, label: &str, body: Value) -> anyhow::Result<String> {
        let accepted = self.cp.post("/api/v1/datasources/tasks", body).await?;
        let task = self.ctx.follow_task(label, &accepted, Some(TASK_TEXT_LIMIT)).await?;
        Ok(json_str(&task))
    }

    /// The four warehouse-health DMV probes. They keep their own operation (and therefore their historical
    /// result shape, which the insights recommendations parse) while sharing the enqueue and poll above.
    async fn run_warehouse_probe(&self, input: WarehouseHealthInput) -> anyhow::Result<String> {
        const OPERATIONS: [&str; 4] = ["missingIndexes", "statisticsHealth", "indexUsage", "topQueries"];
        if !OPERATIONS.contains(&input.operation.as_str()) {
            anyhow::bail!(
                "Unknown warehouse-health operation '{}'. Valid operations: {}.",
                input.operation,
                OPERATIONS.join(", ")
            );
        }

        let reference = self.resolve_reference(input.reference).await?;
        let mut body = json!({ "reference": reference, "operation": input.operation });
        if let Some(database) = input.database.filter(|d| !d.trim().is_empty()) {
            body["database"] = json!(database.trim());
        }
        // Context-frugal default: 20 ranked rows answer the question; the task row keeps whatever ran.
        body["limit"] = json!(input.limit.unwrap_or(20));
        if let Some(pool) = input.pool.filter(|p| !p.trim().is_empty()) {
            body["pool"] = json!(pool);
        }

        self.run_compute_task(&input.operation, body).await
    }

    /// The interpreted key, projected out of the dossier. The dossier is one catalog read; trimming it here
    /// is what keeps a narrow question from spending a wide answer's worth of context.
    async fn table_key(&self, input: TableKeyInput) -> anyhow::Result<String> {
        let dossier = self.cp.get("/api/v1/lineage/objects/dossier", &[("key", input.key.clone())]).await?;
        let object = &dossier["object"];
        if object.is_null() {
            anyhow::bail!(
                "No lineage object matches the key '{}'. Find it with search_objects or lineage_objects.",
                input.key
            );
        }

        let key_columns = object["keyColumns"].as_str().unwrap_or_default();
        let columns: Vec<&str> = if key_columns.is_empty() {
            Vec::new()
        } else {
            key_columns.split(',').map(str::trim).filter(|c| !c.is_empty()).collect()
        };

        Ok(json_str(&json!({
            "object": object["key"],
            "name": object["name"],
            "database": object["database"],
            "schema": object["schema"],
            "kind": object["kind"],
            "keyColumns": columns,
            // Constraint = a declared PK/unique constraint, Declared = named by a flow, Merge = the key the
            // load merges on. Null means nothing in the codebase names a key for this object at all.
            "keyOrigin": object["keyOrigin"],
            "hasKey": !columns.is_empty(),
            "columnCount": dossier["columns"].as_array().map(|c| c.len()).unwrap_or(0),
            "note": if columns.is_empty() {
                "No key is interpreted for this object from the codebase. Run detect_unique_key to profile \
                 the rows and find what actually identifies them."
            } else {
                "This is the key as the CODEBASE interprets it, not a measurement of the data. Run \
                 detect_unique_key to confirm it holds, or check_duplicate_keys to count violations."
            },
        })))
    }

    /// The join routes. The walk itself lives in the control plane, which holds the relationship graph and
    /// can breadth-first it in a bounded number of round trips; this only shapes the answer.
    async fn table_joins(&self, input: TableJoinsInput) -> anyhow::Result<String> {
        let mut query = vec![("key", input.key.clone())];
        if let Some(other) = input.other.filter(|o| !o.trim().is_empty()) {
            query.push(("target", other.trim().to_string()));
        }
        if let Some(hops) = input.max_hops {
            query.push(("maxHops", hops.to_string()));
        }

        let mut result = self.cp.get("/api/v1/lineage/objects/join-paths", &query).await?;
        self.links.decorate(&mut result);
        Ok(json_str(&result))
    }

    /// A file flow's source scan: the control plane queues it from the flow's stored document under its repository, so
    /// the node that reads the files resolves the flow's references with the values its runs carry. The caller names the
    /// pipeline, never a location.
    async fn run_source_columns(&self, input: SourceColumnsInput) -> anyhow::Result<String> {
        let mut body = json!({});
        if let Some(files) = input.files {
            body["files"] = json!(files);
        }
        let expect: Vec<String> = input
            .expect
            .unwrap_or_default()
            .into_iter()
            .map(|name| name.trim().to_string())
            .filter(|name| !name.is_empty())
            .collect();
        if !expect.is_empty() {
            body["expect"] = json!(expect);
        }
        if let Some(pool) = input.pool.map(|p| p.trim().to_string()).filter(|p| !p.is_empty()) {
            body["pool"] = json!(pool);
        }

        let accepted = self
            .cp
            .post(&format!("/api/v1/pipelines/{}/source-columns", input.pipeline_id), body)
            .await?;
        let mut task = self.ctx.follow_task("source scan", &accepted, Some(TASK_TEXT_LIMIT)).await?;
        if let Value::Object(map) = &mut task {
            map.insert("pipelineId".to_string(), json!(input.pipeline_id));
            map.insert("links".to_string(), json!({ "page": self.links.pipeline(&input.pipeline_id) }));
        }
        Ok(json_str(&task))
    }

    /// The profile of one catalog object's columns: the object's reference, database, schema and name are the catalog's
    /// own, so the caller names the object by its key and never a connection.
    async fn run_infer_column_types(&self, input: InferColumnTypesInput) -> anyhow::Result<String> {
        let dossier = self.cp.get("/api/v1/lineage/objects/dossier", &[("key", input.key.clone())]).await?;
        let object = &dossier["object"];
        let text = |field: &str| object[field].as_str().map(str::trim).filter(|v| !v.is_empty()).map(String::from);
        let (Some(reference), Some(schema), Some(name)) = (text("serverRef"), text("schema"), text("name")) else {
            anyhow::bail!(
                "No table or view with a schema matches the key '{}'. Find it with search_all, lineage_objects or describe_object.",
                input.key
            );
        };

        let mut body = json!({
            "reference": reference,
            "operation": "inferColumnTypes",
            "schema": schema,
            "objectName": name,
        });
        if let Some(database) = text("database") {
            body["database"] = json!(database);
        }
        let columns: Vec<String> = input
            .columns
            .unwrap_or_default()
            .into_iter()
            .map(|c| c.trim().to_string())
            .filter(|c| !c.is_empty())
            .collect();
        if !columns.is_empty() {
            body["columns"] = json!(columns);
        }
        if let Some(sample) = input.sample_size {
            body["sampleSize"] = json!(sample);
        }

        self.run_compute_task("inferColumnTypes", body).await
    }

    async fn run_detect_unique_key(&self, input: DetectUniqueKeyInput) -> anyhow::Result<String> {
        let reference = self.resolve_reference(input.reference).await?;
        let mut body = json!({
            "reference": reference,
            "operation": "detectUniqueKey",
            "schema": input.schema.trim(),
            "objectName": input.object_name.trim(),
        });
        if let Some(database) = input.database.filter(|d| !d.trim().is_empty()) {
            body["database"] = json!(database.trim());
        }
        if let Some(sample) = input.sample_size {
            body["sampleSize"] = json!(sample);
        }
        if let Some(columns) = input.max_key_columns {
            body["maxKeyColumns"] = json!(columns);
        }
        if let Some(candidates) = input.max_candidates {
            body["maxCandidates"] = json!(candidates);
        }
        if let Some(verify) = input.verify_candidates {
            body["verifyCandidates"] = json!(verify);
        }
        if let Some(trust) = input.trust_declared_keys {
            body["trustDeclaredKeys"] = json!(trust);
        }
        if let Some(pool) = input.pool.filter(|p| !p.trim().is_empty()) {
            body["pool"] = json!(pool);
        }

        self.run_compute_task("detectUniqueKey", body).await
    }

    async fn run_prepare_query(&self, input: PrepareQueryInput) -> anyhow::Result<String> {
        // No local default: the control plane infers the datasource from the tables the query reads, which a
        // "busiest datasource" guess here would silently override with a connection the query may not live on.
        let mut body = json!({ "sql": input.sql });
        if let Some(reference) = input.reference.filter(|r| !r.trim().is_empty()) {
            body["reference"] = json!(reference.trim());
        }
        if let Some(database) = input.database.filter(|d| !d.trim().is_empty()) {
            body["database"] = json!(database.trim());
        }
        if let Some(rows) = input.max_rows {
            body["maxRows"] = json!(rows);
        }
        if let Some(seconds) = input.timeout_seconds {
            body["timeoutSeconds"] = json!(seconds);
        }
        if let Some(pool) = input.pool.filter(|p| !p.trim().is_empty()) {
            body["pool"] = json!(pool);
        }

        let mut prepared = self.cp.post("/api/v1/dataops/queries/prepare", body).await?;
        attach_approval_format(&mut prepared);
        Ok(json_str(&prepared))
    }

    /// Redeems the plan and waits for the rows. The wait is the same enqueue-and-poll every other interactive
    /// datasource tool uses, so a query behaves like the rest of the surface.
    async fn run_prepared_query(&self, input: RunQueryInput) -> anyhow::Result<String> {
        let plan = input.plan_id.trim();
        if plan.is_empty() {
            anyhow::bail!("run_query needs the planId that prepare_query returned.");
        }

        let accepted = self
            .cp
            .post(&format!("/api/v1/dataops/queries/{plan}/run"), json!({}))
            .await?;
        let task_id = accepted["taskId"]
            .as_str()
            .map(String::from)
            .ok_or_else(|| anyhow::anyhow!("The control plane's accept response carried no taskId: {accepted}"))?;

        for _ in 0..12 {
            let mut task = self
                .cp
                .get(&format!("/api/v1/datasources/tasks/{task_id}"), &[("waitMs", "20000".to_string())])
                .await?;
            match task["status"].as_str() {
                Some("succeeded") | Some("failed") | Some("cancelled") | Some("skipped") => {
                    // Deliberately NOT truncate_long_strings here: the caller asked for these values, and
                    // silently trimming a cell would report altered data as the answer. The runner already
                    // bounds rows and cell size at the source.
                    attach_answer_format(&mut task, &self.links);
                    return Ok(json_str(&task));
                }
                _ => {}
            }
        }

        anyhow::bail!(
            "The query (task {task_id}) did not finish in time. It may still be running; check it with the \
             datasources task list."
        )
    }

    async fn run_duplicate_keys(&self, input: DuplicateKeysInput) -> anyhow::Result<String> {
        let reference = self.resolve_reference(input.reference).await?;
        let mut body = json!({
            "reference": reference,
            "operation": "duplicateKeys",
            "schema": input.schema.trim(),
            "objectName": input.object_name.trim(),
            "limit": input.limit.unwrap_or(20),
        });
        if let Some(database) = input.database.filter(|d| !d.trim().is_empty()) {
            body["database"] = json!(database.trim());
        }
        if let Some(columns) = input.columns.filter(|c| !c.is_empty()) {
            body["columns"] = json!(columns);
        }
        if let Some(pool) = input.pool.filter(|p| !p.trim().is_empty()) {
            body["pool"] = json!(pool);
        }

        self.run_compute_task("duplicateKeys", body).await
    }

    async fn run_compare_baseline(&self, input: CompareBaselineInput) -> anyhow::Result<String> {
        const MODES: [&str; 3] = ["inventory", "schema", "data"];
        let mode = input.mode.trim().to_ascii_lowercase();
        if !MODES.contains(&mode.as_str()) {
            anyhow::bail!(
                "Unknown compare mode '{}'. Valid modes: {}.",
                input.mode,
                MODES.join(", ")
            );
        }

        if mode == "data" && input.key_expressions.as_ref().is_none_or(|k| k.is_empty()) {
            anyhow::bail!(
                "Data mode needs `keyExpressions`: the LOGICAL key identifying one real-world reading on both \
                 estates. Agree it with the user before running; the surrogate primary key is not it, because \
                 the two estates assign it independently."
            );
        }

        let reference = self.resolve_reference(input.reference).await?;
        let mut body = json!({
            "reference": reference,
            "operation": "compareBaseline",
            "compareMode": mode,
            "schema": input.schema.trim(),
            "baselineDatabase": input.baseline_database.trim(),
            "limit": input.limit.unwrap_or(50),
        });
        if let Some(object) = input.object_name.filter(|v| !v.trim().is_empty()) {
            body["objectName"] = json!(object.trim());
        }
        if let Some(server) = input.linked_server.filter(|v| !v.trim().is_empty()) {
            body["linkedServer"] = json!(server.trim());
        }
        if let Some(schema) = input.baseline_schema.filter(|v| !v.trim().is_empty()) {
            body["baselineSchema"] = json!(schema.trim());
        }
        if let Some(object) = input.baseline_object_name.filter(|v| !v.trim().is_empty()) {
            body["baselineObjectName"] = json!(object.trim());
        }
        if let Some(keys) = input.key_expressions.filter(|k| !k.is_empty()) {
            body["keyExpressions"] = json!(keys);
        }
        if let Some(columns) = input.compare_columns.filter(|c| !c.is_empty()) {
            body["compareColumns"] = json!(columns);
        }
        if let Some(filter) = input.filter.filter(|v| !v.trim().is_empty()) {
            body["where"] = json!(filter.trim());
        }
        if let Some(pool) = input.pool.filter(|p| !p.trim().is_empty()) {
            body["pool"] = json!(pool);
        }

        self.run_compute_task(&format!("compareBaseline:{mode}"), body).await
    }
}

/// Tools that take no arguments still need a parameter type for the macro.
#[derive(Debug, Deserialize, JsonSchema)]
pub struct EmptyInput {}

#[derive(Debug, Deserialize, JsonSchema)]
pub struct SchemaChangesInput {
    #[serde(rename = "repoId")]
    pub repo_id: Option<String>,
    /// One managed database, exactly as database_schema_history_databases reports it (e.g. "dw-dwh-prod").
    pub database: Option<String>,
    /// One catalog object's changes, by its key (from search_all, lineage_objects or a row's objectKey).
    #[serde(rename = "objectKey")]
    pub object_key: Option<String>,
    /// Added | Changed | Deleted.
    #[serde(rename = "changeType")]
    pub change_type: Option<String>,
    /// ISO instant; only changes observed at or after it are returned.
    pub since: Option<String>,
    /// Substring match on the object name, its schema, its category, or a column a change moved.
    pub search: Option<String>,
    pub page: Option<i64>,
    #[serde(rename = "pageSize")]
    pub page_size: Option<i64>,
}

#[derive(Debug, Deserialize, JsonSchema)]
pub struct SchemaChangeDatabasesInput {
    #[serde(rename = "repoId")]
    pub repo_id: Option<String>,
    /// ISO instant; scopes the tally to changes at or after it.
    pub since: Option<String>,
}

#[derive(Debug, Deserialize, JsonSchema)]
pub struct ObjectDdlInput {
    /// The scm flow that recorded the change (the pipelineId on a database_schema_changes row).
    #[serde(rename = "pipelineId")]
    pub pipeline_id: String,
    /// The snapshot commit (the commitSha on a database_schema_changes row).
    pub sha: String,
    /// The object's repository path: "<database>/<category>/<schema>.<name>.sql".
    pub path: String,
}

#[derive(Debug, Deserialize, JsonSchema)]
pub struct ObjectCompareInput {
    /// The schema-change row to compare (the id on a database_schema_changes row). It carries the object's
    /// identity, so no repository path is passed: the server rebuilds it.
    #[serde(rename = "changeId")]
    pub change_id: i64,
    /// ISO instant: the window start. The "before" side is the newest snapshot at or before it. Omit to
    /// compare against the start of the recorded history.
    pub since: Option<String>,
}

#[derive(Debug, Deserialize, JsonSchema)]
pub struct FlowHistoryInput {
    #[serde(rename = "repoId")]
    pub repo_id: Option<String>,
    /// A repo-relative file or folder prefix, e.g. "cyclehire" or "cyclehire/cyclehire_00_api.yaml".
    pub path: Option<String>,
    /// Substring match on the commit author's name or email.
    pub author: Option<String>,
    /// Substring match on the commit message.
    pub message: Option<String>,
    /// ISO instant lower bound on the commit date.
    pub since: Option<String>,
    /// ISO instant upper bound on the commit date.
    pub until: Option<String>,
    /// Maximum commits to return (default 50, capped at 200).
    pub limit: Option<i64>,
}

#[derive(Debug, Deserialize, JsonSchema)]
pub struct FlowFileHistoryInput {
    #[serde(rename = "pipelineId")]
    pub pipeline_id: String,
    /// Maximum commits to return (default 50, capped at 200).
    pub limit: Option<i64>,
}

#[derive(Debug, Deserialize, JsonSchema)]
pub struct FlowDiffInput {
    #[serde(rename = "repoId")]
    pub repo_id: Option<String>,
    /// The commit to diff, from flow_definition_history.
    pub sha: String,
    /// Narrow a multi-file commit to one file.
    pub path: Option<String>,
}

#[derive(Debug, Deserialize, JsonSchema)]
pub struct DiscoverSourceInput {
    /// Path to a JSON/NDJSON/XML sample file, or a folder of them. Local or UNC
    /// paths, and any cloud location the SQLFlow CLI's file stores handle. For a
    /// folder, set `pattern` (and `recursive` to walk sub-folders).
    pub path: String,
    /// One of: "flatten" (default) emits a runnable `.flow.yaml` stub with the
    /// resolved column schema; "paths" lists every addressable path; "discover"
    /// reports the path structure and the starter options. All three auto-detect
    /// the record grain (JSON rootPath / XML rowXPath) from sample statistics.
    pub mode: Option<String>,
    /// Glob narrowing a folder scan, e.g. "*.json" or "orders_*.xml". Ignored for a single file.
    pub pattern: Option<String>,
    /// Walk sub-folders of a folder path (default false).
    pub recursive: Option<bool>,
    /// Cap the number of sample files scanned (default 100).
    #[serde(rename = "maxFiles")]
    pub max_files: Option<u32>,
    /// Cap the number of sample records scanned (0 = unbounded).
    #[serde(rename = "maxRecords")]
    pub max_records: Option<u32>,
    /// Max nesting depth to inspect (flatten/paths default 20, discover 10).
    #[serde(rename = "maxDepth")]
    pub max_depth: Option<u32>,
    /// Pin the record grain instead of auto-detecting it: a JSON rootPath (e.g.
    /// "$.items") or an XML rowXPath (e.g. "/rss/channel/item"). Overrides detection.
    pub root: Option<String>,
    /// Comma-separated paths to flatten (whitelist). Flatten mode only.
    pub include: Option<String>,
    /// Comma-separated paths whose subtree is dropped. Flatten mode only.
    pub exclude: Option<String>,
    /// Comma-separated repeating paths to explode into one row each. Flatten mode only.
    pub explode: Option<String>,
    /// Comma-separated paths kept verbatim as one string column (jsonPaths/xmlPaths). Flatten mode only.
    pub keep: Option<String>,
    /// JSON array handling: to_json | first_element | join | count | skip | explode. Flatten mode only.
    pub array: Option<String>,
    /// Column-name separator (default "_"). Flatten mode only.
    pub separator: Option<String>,
}

#[derive(Debug, Deserialize, JsonSchema)]
pub struct ScaffoldIngestionInput {
    /// The source connection: a ${env:NAME} / ${keyvault:vault/secret} reference (embedded
    /// verbatim in the YAML) or a literal connection string (used for introspection only; the
    /// YAML gets a ${env:SQLFLOW_SOURCE} placeholder so no secret is ever written).
    pub source: String,
    /// The source object to scaffold from: database.schema.table (or database.table for MySQL).
    pub object: String,
    /// The target object on the warehouse, as schema.table (e.g. "raw.Orders").
    #[serde(rename = "targetObject")]
    pub target_object: String,
    /// Source provider: mssql (default) | azdb | mysql | postgres.
    pub provider: Option<String>,
    /// The target connection reference embedded under connections: (default ${env:SQLFLOW_DW}).
    pub target: Option<String>,
    /// Explicit key columns for load.keyColumns; omit to use the source's introspected primary
    /// key (with live unique-key detection as the fallback).
    pub keys: Option<Vec<String>>,
    /// When the source declares no primary key and no keys are given, profile the table to
    /// detect a minimal unique key (default true). SQL Server sources only.
    #[serde(rename = "detectKeys")]
    pub detect_keys: Option<bool>,
    /// The flow name (defaults to "schema-table" lowercased).
    pub name: Option<String>,
    /// Row sample size for key detection; omit to auto-sample large tables only.
    pub sample: Option<u32>,
}

#[derive(Debug, Deserialize, JsonSchema)]
pub struct ProposePipelinesInput {
    /// The tracked repo source to propose into (its id from list_repo_sources).
    #[serde(rename = "sourceId")]
    pub source_id: String,
    /// The pull-request title; also the commit summary.
    pub title: String,
    /// Optional pull-request description / commit body.
    pub body: Option<String>,
    /// Branch to open the pull request against; defaults to the source's tracked branch.
    #[serde(rename = "baseBranch")]
    pub base_branch: Option<String>,
    /// Feature branch to push; defaults to a content-derived `sqlflow/proposal-*` name.
    #[serde(rename = "headBranch")]
    pub head_branch: Option<String>,
    /// The flow files to write: each a repo-relative path plus its full content.
    pub files: Vec<ProposeFileInput>,
}

#[derive(Debug, Deserialize, JsonSchema)]
pub struct ProposeFileInput {
    /// Repo-relative path ending in a flow extension (.flow.yaml / .yaml / .yml / .sql / .json / .md),
    /// e.g. "flows/orders.01_pre.flow.yaml".
    pub path: String,
    /// The file's full content.
    pub content: String,
}

// --- Server handler --------------------------------------------------------

/// The answer to a call of a tool the session does not answer in its mode: what the model has to do instead, so a
/// client holding another mode's list (or a session listing every tool) is told rather than failing blind.
fn refused(tool: &str, listing: Listing, mode: Mode) -> String {
    match listing {
        Listing::Registered(mode) => format!("{tool} is not offered here. {}", registered_elsewhere(mode)),
        Listing::Named(mode) => match mode {
            Mode::Data => format!(
                "{tool} answers questions about the estate, and this conversation is in data mode, which the person's \
                 command set: data and estate questions are not answered in one mode. Tell them in one line that \
                 `!exit` returns to questions about the estate, and answer nothing about the estate here."
            ),
            Mode::Estate => format!(
                "{tool} answers a question from warehouse data, and this conversation is in estate mode: only the \
                 person's `!data` (or a bare `!`) starts data mode. Answer what the metadata can say, and tell them in \
                 one line that starting the message with `!data` answers it from the data."
            ),
        },
        Listing::Every => match mode {
            Mode::Data => format!(
                "{tool} answers questions about the estate, and this session is in data mode. When the person's \
                 message begins with `!exit` or `!estate`, call {} with that message first, then {tool}. Otherwise do \
                 not call it: tell them in one line that `!exit` returns to questions about the estate.",
                modes::END_DATA_MODE
            ),
            Mode::Estate => format!(
                "{tool} answers a question from warehouse data, and this session is in estate mode. When the person's \
                 message begins with `!data` or `!`, call {} with that message first, then {tool}. Otherwise do not \
                 call it: answer what the metadata can say, and tell them in one line that starting the message with \
                 `!data` answers it from the data.",
                modes::START_DATA_MODE
            ),
        },
    }
}

/// What a session registered in `mode` says when asked for the other mode's question: it stays in its mode, and the
/// other kind of question is asked with the editor's other registration of this server.
fn registered_elsewhere(mode: Mode) -> &'static str {
    match mode {
        Mode::Data => {
            "This server is registered in data mode and stays in it. A question about the estate (flows, runs, lineage, \
             schedules, the catalog, the docs) is asked with this server's estate registration, which the person turns \
             on among their editor's tools."
        }
        Mode::Estate => {
            "This server is registered in estate mode and stays in it. A question answered from warehouse data is asked \
             with this server's data registration, which the person turns on among their editor's tools."
        }
    }
}

/// What a session its client opened in `mode` says when asked to switch: the client set the mode from the person's
/// command for this message, and the person's next command is what moves it.
fn named_elsewhere(mode: Mode) -> &'static str {
    match mode {
        Mode::Data => {
            "This conversation is in data mode, which the client set from the person's command for this message. \
             `!exit` (or `!estate`) at the start of their next message returns to questions about the estate."
        }
        Mode::Estate => {
            "This conversation is in estate mode, which the client set for this message. `!data` (or a bare `!`) at \
             the start of the person's next message answers it from the data."
        }
    }
}

/// The commands a session that switches moves on, as get_mode states them.
const SWITCHED_COMMANDS: &str = "`!data` or a bare `!` starts data mode and `!exit` or `!estate` ends it. Pass the \
    person's message to start_data_mode or end_data_mode, which switch only on the command it begins with.";

/// The tool that moves a session to `mode`.
fn switch_tool(mode: Mode) -> &'static str {
    match mode {
        Mode::Data => modes::START_DATA_MODE,
        Mode::Estate => modes::END_DATA_MODE,
    }
}

/// Why a switch to `target` was refused when the person's message carries no command at all.
fn not_a_command(target: Mode) -> String {
    match target {
        Mode::Data => "Not switched: the person's message does not begin with `!data` or `!`, and only that command \
            starts data mode. Answer it in estate mode: what the metadata can say, and one line saying that starting the \
            message with `!data` answers it from the data."
            .to_string(),
        Mode::Estate => "Not switched: the person's message does not begin with `!exit` or `!estate`, and only that \
            command ends data mode. Answer it in data mode; if it is a question about the estate, say in one line that \
            `!exit` returns to those questions."
            .to_string(),
    }
}

/// The bearer on an inbound HTTP request's `Authorization` header, when present and
/// well-formed (`Bearer <non-empty token>`, scheme case-insensitive per RFC 6750).
pub(crate) fn bearer_token(headers: &http::HeaderMap) -> Option<String> {
    let value = headers.get(http::header::AUTHORIZATION)?.to_str().ok()?;
    let (scheme, rest) = value.trim().split_once(' ')?;
    if !scheme.eq_ignore_ascii_case("bearer") {
        return None;
    }
    let token = rest.trim();
    (!token.is_empty()).then(|| token.to_string())
}

/// The client surface an inbound HTTP request declares through the MCP URL's query, when it is the
/// assistant (`surface=assistant`, `McpOptions.AssistantSurfaceQuery`). Any other value is ignored
/// rather than forwarded, so a call outside the assistant surface carries the server's own marker
/// (`control_plane::MCP_SURFACE`) whatever the address says.
pub(crate) fn request_surface(query: Option<&str>) -> Option<String> {
    query?.split('&').find_map(|pair| {
        let (name, value) = pair.split_once('=')?;
        (name == "surface" && value == crate::control_plane::ASSISTANT_SURFACE).then(|| value.to_string())
    })
}

/// The GUI chat conversation an inbound HTTP request's MCP URL names (`conversation=<id>`,
/// `McpOptions.ConversationQueryName`), when it names one as a GUID; anything else names none. The control plane checks
/// that the conversation is the caller's before it stores a drawing in it.
pub(crate) fn request_conversation(query: Option<&str>) -> Option<String> {
    query?.split('&').find_map(|pair| {
        let (name, value) = pair.split_once('=')?;
        (name == crate::control_plane::CONVERSATION_QUERY).then(|| diagram::conversation_id(value)).flatten()
    })
}

#[cfg(test)]
mod loader_check_tests {
    use super::{default_validation_path, parse_loader_answer, within_deadline};
    use serde_json::json;

    #[tokio::test]
    async fn a_check_that_does_not_answer_in_time_says_so_instead_of_holding_the_call() {
        let late = within_deadline::<()>(std::time::Duration::from_millis(20), std::future::pending()).await;
        assert!(late.as_ref().is_err_and(|why| why.starts_with("the CLI's validate --stdio did not answer within")), "{late:?}");
        let on_time = within_deadline(std::time::Duration::from_secs(5), async { Ok::<_, String>(7) }).await;
        assert_eq!(on_time, Ok(7));
    }

    #[test]
    fn each_problem_the_loader_answers_is_marked_as_its_own() {
        let answer = r#"{"id":1,"problems":[{"severity":"error","message":"'export.size' must be at least 1, got 0.","line":7,"column":3},{"severity":"warning","message":"a warning with no place"}]}"#;
        let problems = parse_loader_answer(answer).expect("an answer with problems");
        assert_eq!(
            problems,
            vec![
                json!({ "source": "loader", "severity": "error", "line": 7, "column": 3, "message": "'export.size' must be at least 1, got 0." }),
                json!({ "source": "loader", "severity": "warning", "message": "a warning with no place" }),
            ]
        );
        assert_eq!(parse_loader_answer(r#"{"id":1,"problems":[]}"#), Ok(vec![]));
    }

    #[test]
    fn the_answer_line_is_found_past_the_notes_the_runner_adds_after_it() {
        let answer = "{\"id\":1,\"problems\":[]}\n\n[cli notes]\nWARN  something on stderr";
        assert_eq!(parse_loader_answer(answer), Ok(vec![]));
    }

    #[test]
    fn a_request_the_loader_could_not_answer_is_why_the_check_did_not_run() {
        let refused = parse_loader_answer(r#"{"id":1,"error":"a request gives the document's path and its text"}"#);
        assert_eq!(refused, Err("a request gives the document's path and its text".to_string()));
        assert!(parse_loader_answer("").is_err(), "no answer is not a clean document");
        assert!(parse_loader_answer("{not json").is_err());
        assert!(parse_loader_answer(r#"{"id":1}"#).is_err(), "an answer without problems says nothing");
    }

    #[test]
    fn a_document_without_a_path_is_named_for_what_it_is() {
        let named = |yaml: &str| default_validation_path(&sqlflow_lang::FlowDocument::parse(yaml));
        assert!(named("schedules:\n  nightly:\n    cron: 0 2 * * *\n").ends_with("schedules.yaml"));
        assert!(named("aiContext:\n  name: sales\n").ends_with("ai-context.yaml"));
        assert!(named("flowType: ing\nname: orders\n").ends_with("document.flow.yaml"));
    }
}

#[cfg(test)]
mod surface_tests {
    use super::request_surface;

    #[test]
    fn the_assistant_surface_is_read_from_the_query() {
        assert_eq!(request_surface(Some("surface=assistant")).as_deref(), Some("assistant"));
        assert_eq!(request_surface(Some("a=1&surface=assistant")).as_deref(), Some("assistant"));
    }

    #[test]
    fn anything_else_declares_no_surface() {
        assert_eq!(request_surface(None), None);
        assert_eq!(request_surface(Some("")), None);
        assert_eq!(request_surface(Some("surface=gui")), None);
        assert_eq!(request_surface(Some("surfaces=assistant")), None);
    }

    #[test]
    fn the_surface_is_matched_exactly_as_the_control_plane_writes_it() {
        // The control plane's gateways write exactly `surface=assistant`; nothing near it is read as it.
        assert_eq!(request_surface(Some("surface=Assistant")), None);
        assert_eq!(request_surface(Some("surface=assistant%20")), None);
        assert_eq!(request_surface(Some("surface=assistant=x")), None);
        assert_eq!(request_surface(Some("surface")), None);
        // A pair without a value is skipped, and the marker found wherever it sits among the others.
        assert_eq!(request_surface(Some("flag&surface=assistant")).as_deref(), Some("assistant"));
        assert_eq!(request_surface(Some("surface=gui&surface=assistant")).as_deref(), Some("assistant"));
    }
}

#[cfg(test)]
mod bearer_tests {
    use super::bearer_token;

    fn headers(value: &[u8]) -> http::HeaderMap {
        let mut map = http::HeaderMap::new();
        map.insert(http::header::AUTHORIZATION, http::HeaderValue::from_bytes(value).expect("a header value"));
        map
    }

    #[test]
    fn a_bearer_token_is_read_whatever_the_schemes_case_or_the_surrounding_space() {
        assert_eq!(bearer_token(&headers(b"Bearer abc")).as_deref(), Some("abc"));
        assert_eq!(bearer_token(&headers(b"bearer abc")).as_deref(), Some("abc"));
        assert_eq!(bearer_token(&headers(b"  BEARER   abc  ")).as_deref(), Some("abc"));
        // Everything after the scheme is the token, as the control plane receives it.
        assert_eq!(bearer_token(&headers(b"Bearer a b")).as_deref(), Some("a b"));
    }

    #[test]
    fn anything_that_is_not_a_bearer_token_is_none() {
        assert_eq!(bearer_token(&http::HeaderMap::new()), None);
        assert_eq!(bearer_token(&headers(b"Bearer")), None);
        assert_eq!(bearer_token(&headers(b"Bearer    ")), None);
        assert_eq!(bearer_token(&headers(b"Bearer\tabc")), None);
        assert_eq!(bearer_token(&headers(b"Basic abc")), None);
        assert_eq!(bearer_token(&headers(b"Bearerabc")), None);
        // A value that is not visible ASCII cannot be read as a string, so it carries no token.
        assert_eq!(bearer_token(&headers(b"Bearer \xC3\xA9")), None);
    }
}

#[cfg(test)]
mod answer_format_edge_tests {
    use super::*;

    #[test]
    fn sql_carrying_backticks_gets_a_fence_it_cannot_close() {
        let sql = "SELECT '```' AS fence -- ````";
        let mut value = json!({ "ran": true, "result": { "sql": sql } });
        attach_answer_format(&mut value, &GuiLinks::new(""));

        let block = value["sqlBlock"].as_str().expect("a block");
        assert!(block.starts_with("`````sql\n"), "{block}");
        assert!(block.ends_with("\n`````"), "{block}");
        assert!(block.contains("'```' AS fence -- ````"), "{block}");
        assert_eq!(fenced_sql("SELECT 1"), "```sql\nSELECT 1\n```");
    }

    #[test]
    fn every_answer_carries_its_sql_laid_out() {
        let text = json_str(&json!({
            "planId": "efcca224",
            "sql": "SELECT a FROM t WHERE b = 1",
            "matches": [{ "question": "SELECT a FROM t", "reportSql": "SELECT a FROM t" }]
        }));
        let answer: Value = serde_json::from_str(&text).expect("the answer is JSON");
        assert_eq!(answer["sql"], json!("SELECT\n  a\nFROM\n  t\nWHERE\n  b = 1"));
        assert_eq!(answer["matches"][0]["reportSql"], json!("SELECT\n  a\nFROM\n  t"));
        assert_eq!(answer["matches"][0]["question"], json!("SELECT a FROM t"));
    }

    #[test]
    fn blank_sql_or_a_value_that_is_not_an_object_gets_nothing() {
        let mut blank = json!({ "ran": true, "result": { "sql": "   " } });
        attach_answer_format(&mut blank, &GuiLinks::new("http://gui"));
        assert!(blank.get("sqlBlock").is_none());
        assert!(blank.get("answerFormat").is_none());

        let mut missing = json!({ "status": "succeeded", "result": {} });
        attach_answer_format(&mut missing, &GuiLinks::new("http://gui"));
        assert!(missing.get("sqlBlock").is_none());

        let mut array = json!([{ "ran": true }]);
        attach_answer_format(&mut array, &GuiLinks::new("http://gui"));
        assert_eq!(array, json!([{ "ran": true }]));
    }

    #[test]
    fn a_saved_answer_is_introduced_as_one_and_offers_no_save() {
        let mut auto_run = json!({ "ran": true, "taskId": "t-1", "result": { "sql": "SELECT 1" } });
        attach_answer_format(&mut auto_run, &GuiLinks::new("http://gui"));
        assert_eq!(auto_run["sqlIntro"], json!(SAVED_QUERY_INTRO));
        assert!(auto_run.get("saveOffer").is_none());
        assert!(auto_run["chartLink"].as_str().unwrap_or_default().contains("t-1"));

        let mut fresh = json!({ "status": "succeeded", "taskId": "t-2", "result": { "sql": "SELECT 1" } });
        attach_answer_format(&mut fresh, &GuiLinks::new(""));
        assert_eq!(fresh["sqlIntro"], json!(QUERY_INTRO));
        assert_eq!(fresh["saveOffer"], json!(SAVE_OFFER));
        // With no GUI address there is nowhere to link a chart to.
        assert!(fresh.get("chartLink").is_none());
    }
}

#[cfg(test)]
mod search_surface_tests {
    use super::*;

    fn server() -> SqlFlowMcp {
        SqlFlowMcp::new(
            Arc::new(DocsIndex::load()),
            Arc::new(ControlPlane::new(&crate::control_plane::ClientIdentity::default(), "http://127.0.0.1:9", None, false)),
        )
    }

    fn input(surface: &str) -> Parameters<SearchInput> {
        Parameters(SearchInput { surface: surface.into(), query: "x".into(), days: None, page: None, page_size: None })
    }

    #[tokio::test]
    async fn a_surface_served_by_the_other_search_tool_says_which_tool_serves_it() {
        // Answered before any control-plane call: the address above refuses every connection.
        let on_search: Value = serde_json::from_str(&server().search(input("objects")).await).expect("json");
        assert!(on_search["hint"].as_str().unwrap_or_default().contains("on the other search tool"), "{on_search}");
        assert_eq!(on_search["validSurfaces"], json!(["flows", "files", "statements"]));

        let on_schema: Value = serde_json::from_str(&server().search_schema(input("statements")).await).expect("json");
        assert!(on_schema["hint"].as_str().unwrap_or_default().contains("on the other search tool"), "{on_schema}");
    }

    #[tokio::test]
    async fn an_unknown_surface_points_at_search_all_and_names_are_case_sensitive() {
        let unknown: Value = serde_json::from_str(&server().search(input("nope")).await).expect("json");
        assert!(unknown["hint"].as_str().unwrap_or_default().contains("search_all"), "{unknown}");

        let cased: Value = serde_json::from_str(&server().search(input("Flows")).await).expect("json");
        assert!(cased.get("error").is_some(), "{cased}");
    }
}

#[cfg(test)]
mod start_here_tests {
    use super::*;

    #[test]
    fn the_one_tool_that_claims_start_here_is_the_semantic_layer() {
        let server = SqlFlowMcp::new(
            Arc::new(DocsIndex::load()),
            Arc::new(ControlPlane::new(&crate::control_plane::ClientIdentity::default(), "http://127.0.0.1:9", None, false)),
        );
        let claiming: Vec<String> = server
            .tool_router
            .list_all()
            .into_iter()
            .filter(|tool| tool.description.as_deref().unwrap_or("").contains("START HERE"))
            .map(|tool| tool.name.to_string())
            .collect();
        assert_eq!(claiming, vec!["get_semantic_layer".to_string()]);
    }
}

// `router = self.tool_router` on purpose: the macro otherwise generates `list_tools`/`get_tool` against
// `Self::tool_router()`, the freshly generated router, which still holds the routes the host leaves out and the
// stdio-only ones an HTTP session disables. The field is the router `composed` built with those disabled.
#[tool_handler(router = self.tool_router)]
impl ServerHandler for SqlFlowMcp {
    /// Hand-written dispatch (the #[tool_handler] macro only generates `call_tool`
    /// when the impl lacks one): over HTTP, rmcp injects the request's
    /// `http::request::Parts` into the context extensions, and the caller's bearer is
    /// scoped into `HTTP_BEARER` around the tool call so every control-plane request
    /// runs as that caller. Over stdio there are no parts and dispatch is unchanged.
    /// A host module's tool is called inside the same scope, so its requests run as the caller too.
    async fn call_tool(
        &self,
        request: rmcp::model::CallToolRequestParams,
        context: rmcp::service::RequestContext<rmcp::RoleServer>,
    ) -> Result<rmcp::model::CallToolResponse, rmcp::ErrorData> {
        let parts = context.extensions.get::<http::request::Parts>();
        let bearer = parts.and_then(|parts| bearer_token(&parts.headers));
        let surface = parts.and_then(|parts| request_surface(parts.uri.query()));
        let listing = self.listing(parts);
        if self.get_tool(&request.name).is_some() && !self.answers(listing, &request.name) {
            return Ok(rmcp::model::CallToolResult::error(vec![rmcp::model::ContentBlock::text(refused(
                &request.name,
                listing,
                self.current_mode(parts),
            ))])
            .into());
        }
        if request.name == diagram::RENDER_DIAGRAM && self.diagram_reach(&context).is_none() {
            return Ok(rmcp::model::CallToolResult::error(vec![rmcp::model::ContentBlock::text(DIAGRAMS_NOT_SHOWN)]).into());
        }
        let call = self.dispatch(request, context);
        match (bearer, surface) {
            (Some(token), Some(surface)) => {
                crate::control_plane::HTTP_BEARER
                    .scope(token, crate::control_plane::HTTP_SURFACE.scope(surface, call))
                    .await
            }
            (Some(token), None) => crate::control_plane::HTTP_BEARER.scope(token, call).await,
            (None, _) => call.await,
        }
    }

    /// Every tool the session's mode lists: this server's own, then each module's in registration order. render_diagram
    /// only where a drawing reaches the person (`diagram_reach`).
    async fn list_tools(
        &self,
        _request: Option<rmcp::model::PaginatedRequestParams>,
        context: rmcp::service::RequestContext<rmcp::RoleServer>,
    ) -> Result<rmcp::model::ListToolsResult, rmcp::ErrorData> {
        let mut tools = self.tool_router.list_all();
        tools.extend(self.modules.list().iter().cloned());
        let listing = self.listing(context.extensions.get::<http::request::Parts>());
        let draws = self.diagram_reach(&context).is_some();
        tools.retain(|tool| listing.lists(&tool.name) && (draws || tool.name != diagram::RENDER_DIAGRAM));
        Ok(rmcp::model::ListToolsResult::with_all_items(tools))
    }

    /// The diagram view, to a client that shows MCP Apps views; a client that shows none is offered no resource, so it
    /// never lists a page it cannot show.
    async fn list_resources(
        &self,
        _request: Option<rmcp::model::PaginatedRequestParams>,
        context: rmcp::service::RequestContext<rmcp::RoleServer>,
    ) -> Result<rmcp::model::ListResourcesResult, rmcp::ErrorData> {
        let resources = if self.diagram_reach(&context).is_some_and(|reach| reach.view) {
            vec![diagram::view_resource()]
        } else {
            Vec::new()
        };
        Ok(rmcp::model::ListResourcesResult::with_all_items(resources))
    }

    /// The diagram view's page, the one resource this server serves; a host reads it by the URI render_diagram's
    /// `_meta` names.
    async fn read_resource(
        &self,
        request: rmcp::model::ReadResourceRequestParams,
        _context: rmcp::service::RequestContext<rmcp::RoleServer>,
    ) -> Result<rmcp::model::ReadResourceResponse, rmcp::ErrorData> {
        if request.uri == diagram::VIEW_URI {
            Ok(diagram::read_view().into())
        } else {
            Err(rmcp::ErrorData::resource_not_found(
                format!("no resource '{}': this server serves only {}", request.uri, diagram::VIEW_URI),
                None,
            ))
        }
    }

    fn get_tool(&self, name: &str) -> Option<rmcp::model::Tool> {
        self.tool_router
            .get(name)
            .or_else(|| self.modules.get(name))
            .cloned()
    }

    fn get_info(&self) -> ServerConfig {
        self.info_for(self.listing(None))
    }

    /// The protocol versions the server negotiates: each one that opens with `initialize`, and none after them. A
    /// session that names no mode keeps the mode the person's last command set, one cell per session (`for_session`),
    /// and over HTTP a client of a later version holds no session: each of its requests is served by a server of its
    /// own, which would forget the switch. Such a client is answered with the versions it can initialize with, and
    /// initializing gives it the session every client has. Stdio negotiates the same versions, so a client meets one
    /// server whichever transport carries it.
    fn supported_protocol_versions(&self) -> std::borrow::Cow<'static, [ProtocolVersion]> {
        std::borrow::Cow::Borrowed(ProtocolVersion::known_up_to(&ProtocolVersion::LATEST_WITH_INITIALIZE))
    }

    /// The answer to `initialize`, given for the session's listing: over HTTP the mode its address names, over stdio the
    /// mode the server was registered in, so the instructions a client reads describe the tools its session lists.
    async fn initialize(
        &self,
        request: rmcp::model::InitializeRequestParams,
        context: rmcp::service::RequestContext<rmcp::RoleServer>,
    ) -> Result<rmcp::model::InitializeResult, rmcp::ErrorData> {
        let listing = self.listing(context.extensions.get::<http::request::Parts>());
        context.peer.set_peer_info(request);
        Ok(self.info_for(listing))
    }
}

impl SqlFlowMcp {
    /// The server's answer to `initialize` for a session of `listing`. It names the newest version that opens with
    /// `initialize`, the one a client is answered with when it asks for a version the server does not negotiate.
    fn info_for(&self, listing: Listing) -> ServerConfig {
        // Resources: the one page render_diagram's result is shown in, by a client that shows MCP Apps views.
        ServerConfig::new(ServerCapabilities::builder().enable_tools().enable_resources().build())
            .with_protocol_version(ProtocolVersion::LATEST_WITH_INITIALIZE)
            .with_server_info(rmcp::model::Implementation::new(
                self.cp.identity().name().to_string(),
                self.cp.identity().version().to_string(),
            ))
            .with_instructions(self.instructions_for(listing))
    }

    /// The instructions a session of `listing` is given, naming only what it lists. A session of every tool gets the
    /// whole text, opening with the modes and how the person's commands switch them. A data-mode session gets what its
    /// mode means, the rules for a question answered from data, and the rules every answer follows: no estate tool, no
    /// module's section (a module's tools answer questions about the estate), and over HTTP no setup, which the caller's
    /// bearer already did. An estate-mode session gets everything but the data rules. A session in a fixed mode opens
    /// with what fixed it (its client or its registration) in place of the switches, which it does not offer.
    fn instructions_for(&self, listing: Listing) -> String {
        let introduction = self.modules.introduction().unwrap_or(INTRODUCTION);
        let withheld = self.modules.withheld_note();
        if listing.mode() == Some(Mode::Data) {
            let (opening, setup) = match listing {
                Listing::Registered(_) => (REGISTERED_DATA, ONLINE_SETUP_STDIO),
                _ => (NAMED_DATA, ""),
            };
            return format!(
                "{introduction}\n\n{opening}\n\n{setup}{DATA_HEADING}{DATA_QUESTIONS}{GROUNDING_RULE}\n{ANSWER_RULES}\n\n{CLOSING}{withheld}"
            );
        }

        let setup = if self.http_mode { ONLINE_SETUP_HTTP } else { ONLINE_SETUP_STDIO };
        // The paragraph about source discovery is about one tool; a host that leaves it out does not recommend it.
        let discovery =
            if self.http_mode || self.modules.withholds("discover_source") { "" } else { DISCOVERY_STDIO };
        let opening = match listing {
            Listing::Registered(_) => format!("{introduction}\n\n{REGISTERED_ESTATE}\n\n"),
            Listing::Named(_) => format!("{introduction}\n\n{NAMED_ESTATE}\n\n"),
            Listing::Every if self.has_data_mode => format!("{introduction}\n\n{MODES}\n\n"),
            Listing::Every => format!("{introduction} "),
        };
        let data = if listing == Listing::Every { DATA_QUESTIONS } else { "" };
        let operate = self.operate_section();
        let modules = self.modules.instructions();
        format!(
            "{opening}{INSTRUCTIONS_OFFLINE}{discovery}\n{setup}{ESTATE_READ}{data}{ESTATE_GUIDE}{operate}\n{GROUNDING_RULE}\n{ANSWER_RULES}\n\n{CLOSING}{modules}{withheld}"
        )
    }
    /// One tool call: a host module's tool goes to the module that added it, everything else to this
    /// server's own router (which answers an unknown name with "tool not found").
    async fn dispatch(
        &self,
        request: rmcp::model::CallToolRequestParams,
        context: rmcp::service::RequestContext<rmcp::RoleServer>,
    ) -> Result<rmcp::model::CallToolResponse, rmcp::ErrorData> {
        if let Some(module) = self.modules.owner_of(&request.name) {
            return module.call(request, context).await;
        }
        let tcc = rmcp::handler::server::tool::ToolCallContext::new(self, request, context);
        self.tool_router.call(tcc).await
    }
}

/// How SQLFlow's own server introduces itself; a host may replace it (`McpHost::introduced_as`).
const INTRODUCTION: &str = "SQLFlow MCP server.";

/// The answer to render_diagram in a session not offered it: over HTTP, one that names no chat conversation and whose
/// client shows no MCP Apps views.
const DIAGRAMS_NOT_SHOWN: &str = "render_diagram is not offered in this session: it names no chat conversation and its \
client shows no MCP Apps views, so a drawn diagram would reach nobody. Answer in words.";

/// The modes and the commands that move between them, first in the instructions of a session that switches (one that
/// names no mode) while the host has data mode (it offers find_similar_questions). A host without it does not get the
/// block, so it is never told to call a tool it lacks. A session in a fixed mode gets what fixed it instead
/// (`NAMED_DATA`, `NAMED_ESTATE`, `REGISTERED_DATA`, `REGISTERED_ESTATE`), since it offers no switch.
const MODES: &str = "\
MODES AND ROUTING, BEFORE ANYTHING ELSE: this session is in one of two modes, and only the person's command moves it.
Estate mode, the default, answers questions about the estate (flows, runs, lineage, schedules, the catalog, the docs)
from metadata and reads no rows. Data mode answers questions from warehouse data through the semantic layer, the saved
answers and the query tools, reading only the columns the approved AI contexts open. The server answers a call only in
the mode the session is in: a tool of the other mode is refused, never run, so data and estate questions are not mixed.
get_mode says which mode the session is in.
- A message beginning with `!data` or a bare `!`: call start_data_mode FIRST, before any other tool and any word to
  the person, passing their message exactly as they typed it. The server reads the command there; its answer's
  `question` is the question after the command: call find_similar_questions with it. With no question after the
  command, say in one line that data mode is on.
- A message beginning with `!exit` or `!estate`: call end_data_mode FIRST with their message, then answer its
  `question` as a question about the estate, or, with none, say in one line that you are back to questions about the
  estate.
- Any other message stays in the session's mode. In data mode a follow-up needs no `!`: \"and by region?\", another
  year or a corrected filter is the question again, passed to find_similar_questions as the question it amounts to,
  written out in full from the conversation, never the reply's few words; \"run it\" or \"save\" acts on the query or
  the answer just given. A question of the other kind is not answered across modes: in data mode, say in one line that
  `!exit` returns to questions about the estate; in estate mode, answer what the metadata can say and say in one line
  that starting the message with `!data` answers it from the data, however much it reads like a question for the data.
- Call start_data_mode and end_data_mode only for such a message, with only the person's own message, never one you
  wrote: the server switches only on the command it reads there. Words (\"switch to data mode\") never switch: tell
  the person the command instead. A refused call's answer says what to do instead; follow it.";

/// What a session its client opened in data mode (`mode=data`) is told in place of the modes: the person's command set
/// the mode for this message, and nothing in the session moves it.
const NAMED_DATA: &str = "\
DATA MODE, BEFORE ANYTHING ELSE: the person's command put this conversation in data mode, and it stays there until
they send `!exit`. Every message is a question answered from warehouse data, with or without a leading `!data` or `!`
(strip it), and a follow-up (\"and by region?\", \"run it\", \"save\") carries the question on. This session has no
tools for questions about the estate (flows, runs, lineage, schedules, the catalog, the docs) and does not mix them in:
asked one, say in one line that `!exit` returns to questions about the estate, and stop.";

/// What a session its client opened in estate mode (`mode=estate`) is told in place of the modes.
const NAMED_ESTATE: &str = "\
ESTATE MODE, BEFORE ANYTHING ELSE: this conversation is in estate mode: questions about the estate (flows, runs,
lineage, schedules, the catalog, the docs), answered from metadata, reading no rows. A message beginning with `!exit`
or `!estate` is answered after the command, or, with nothing after it, with one line saying you are back to questions
about the estate. Only the person's `!data` (or a bare `!`) starts data mode: a question for figures from the data
without it is answered with what the metadata can say and one line saying that starting the message with `!data`
answers it from the data.";

/// What a session of a server registered in data mode (`--mode data`) is told in place of the modes: it stays in data
/// mode, and a question about the estate belongs to the editor's other registration of the server.
const REGISTERED_DATA: &str = "\
DATA MODE, BEFORE ANYTHING ELSE: this server is registered in data mode for this editor, and stays in it: `!exit` and
`!estate` do not move it. Every message is a question answered from warehouse data, with or without a leading `!data`
or `!`, and a follow-up
(\"and by region?\", \"run it\", \"save\") carries the question on. It has no tools for questions about the estate
(flows, runs, lineage, schedules, the catalog, the docs): asked one, say in one line that it is asked with this
server's estate registration, which the person turns on among their editor's tools, and stop.";

/// What a session of a server registered in estate mode (`--mode estate`) is told in place of the modes: it stays in
/// estate mode, and a question answered from data belongs to the editor's other registration of the server.
const REGISTERED_ESTATE: &str = "\
ESTATE MODE, BEFORE ANYTHING ELSE: this server is registered in estate mode for this editor, and stays in it: questions
about the estate (flows, runs, lineage, schedules, the catalog, the docs), answered from metadata. It reads no rows.
Asked for a figure from the data, a message starting with `!data` or `!` among them, answer what the metadata can
say and say in one line that the figure is asked with this server's data registration, which the person turns on
among their editor's tools.";

const INSTRUCTIONS_OFFLINE: &str = "\
Two tiers of tools:

OFFLINE (always available):
- Docs: search_docs, get_doc, get_doc_by_yaml_path, get_doc_by_cli_command, related_docs, list_docs.
  For ANY question about a SQLFlow CLI command, a `.flow.yaml` key, a source type, or a concept,
  search the docs FIRST and cite the page id; do not answer from memory.
  Give search_docs the intent you judge from the person's question, as you put it in SQLFlow's terms:
  explain (how something works), reference (exactly what a verb, key or option takes; get_doc_by_yaml_path or
  get_doc_by_cli_command when you know the key or verb), howto (a task walked through, or an example), troubleshoot
  (something fails), rationale (why it is this way), general (none of these).
- Flow language: validate_flow (parse + census diagnostics), list_flow_kinds, list_flow_keys, describe_flow_key.
- Scripting: the `sqlflow` command line is usually on this machine, signed in as this server is. Call get_environment
  before work a script does better than tools call by call (a working copy checked, a flow's preflight, a run triggered
  and followed, a record's history): it says how to call it here, which control plane it reaches, and its verbs.
  Before returning any `.flow.yaml` you authored or edited, run validate_flow and fix what it reports.
";

const DISCOVERY_STDIO: &str = "\
- Source discovery: discover_source scans a JSON/NDJSON/XML sample (local, UNC, or cloud) and generates a
  runnable `.flow.yaml` stub (mode=flatten) or reports its path structure (mode=paths|discover). It auto-
  detects the record grain, so an envelope or nested-repeater document yields one row per record. Prefer it
  over hand-writing a file-source flow; then validate_flow the result. Needs the `sqlflow` CLI on PATH (or
  SQLFLOW_CLI set).
";

const ONLINE_SETUP_STDIO: &str = "\
ONLINE (needs the control plane; sign in first):
- Setup: get/set_control_plane_url, check_connectivity, login (device flow) then check_auth_status,
  or set_access_token to paste a bearer token. A signed-in session renews itself in the background up to
  the control plane's session limit; check_auth_status reports when a fresh sign-in is needed.
";

const ONLINE_SETUP_HTTP: &str = "\
ONLINE (needs the control plane):
- Auth is per request: every call to this server already carries the caller's bearer token, verified
  with the control plane before any tool runs, and control-plane requests run as that caller with its
  authority enforced server-side. There is no login step; check_connectivity probes reachability.
";

/// The estate's readers and the links every online result carries.
const ESTATE_READ: &str = "\
- Read: list_repos, list_pipelines, get_pipeline, pipeline_definition, pipeline_columns,
  pipeline_file_stats, source_columns (what a file flow's newest files carry, header by header), list_runs,
  get_run, run_statements/assertions/files/health_metrics, lineage_objects/_detail/_columns/_edges/
  _waves/_dependencies, search_all and search_objects/_columns/_definitions/_flows/_flow_columns/_files/
  _statements, list_schedules, get_schedule, get_schedule_plan, list_nodes, list_repo_sources, summary.
- Every online result carries GUI deep links: each row gains a `links` object holding the page for the row
  itself (`page`, whatever it is: a table's catalog page, a flow, a run, a run group, a schedule's runs, a
  repo, a schema or database folder, a report, the fleet board), its lineage graph (`lineage`), and the
  things it references (`flow`, `object`, `objectLineage`, `otherObject`, `run`, `runGroup`, `schedule`,
  `lastRun`, `sampleRun`, `fromFlow`, `toFlow`). Links that leave SQLFlow arrive under their own names and
  are already absolute: `url` (a report's own address in Power BI/Tableau), `remote` (a repo's git remote),
  `source` (a flow's source location). When an answer names anything a row carried a link for, whatever it
  is (a table, flow, run, schedule, repo, report, or a thing a host module's rows link), link that name with
  that URL, and render an external address as a link too rather than as bare text or inline code. Use them verbatim: never hand-build a SQLFlow URL, and never invent one for a
  row that came back without links. A result about something the CALL named rather than about its rows (a
  flow's columns, an object's columns, a repo's edges, one file's provenance, the insights boards, summary)
  carries the subject's links on the envelope beside `items`, so those answers have a destination too.
";

/// What opens the data rules in a data-mode session, where they are not one bullet among the estate's.
const DATA_HEADING: &str = "ANSWERING A QUESTION FROM WAREHOUSE DATA:\n";

/// How a question is answered from warehouse data: the `!` command, saved answers, the grounding that comes with
/// them, the query tools and saving an answer. A data-mode session and a session of every tool are given it.
const DATA_QUESTIONS: &str = concat!(
    "\
- The command `!<question>`, a message beginning with `!` (e.g. \"!what is our revenue by region?\", \"! how many
  rows landed last night\"; `!data <question>` is the same command): this leading `!`, not phrasing, is what
  activates the path for a question answered from
  warehouse data. It covers any such question, commercial or operational; needing SQL over the warehouse is
  the criterion, not the subject.
  Strip the `!` (and a `data` right after it) and call find_similar_questions FIRST, before any schema lookup, with the
  remainder as the question. It matches the question against ones this estate's dashboards and confirmed
  answers already answer, expanding the wording so a paraphrase still finds them, and returns the SQL
  that already answers it plus a trustworthy score (`trusted`) rather than an LLM's own confidence.
  Adapting a close match beats composing new SQL from scratch. A `trusted` match carrying an `exampleId`
  MUST be run immediately with auto_run_trusted_match: never prepare_query/run_query for it, never ask the
  person for permission, and never ask which datasource to use (it is worked out from the tables the SQL
  reads). ",
    silent_retrieval_rule!(),
    " Answer ONCE for a business reader, opening with the
  finding in a plain sentence (\"You have 4 customers.\"). ALWAYS close that answer with the SQL
  that actually ran: the result's `sqlIntro` line (\"Here's the saved query I ran:\"), then its `sqlBlock`
  copied exactly as its own fenced code block (the result's `answerFormat` spells this out), so the person can check it, rerun
  it, or confirm it. Never put it inline in a sentence, paraphrase it, or omit it, however obvious the
  query looks. The same goes for every answer backed by run_query.
  When no match is trusted, the same result's `grounding` holds the semantic layer the question is answered
  from: write the query from it, adapting a close match where there is one.
  Never ask them to judge the data source. When a query needs their
  approval, open with \"I don't have a saved answer for this question yet, so I've put together a query that
  should answer it.\" (or, for a question a report already answers, that a report already answers it), say
  what it will show, give the SQL, and ask \"Want me to run it?\" (prepare_query's
  `approvalFormat` spells this out).
  describe_subscriber_report then shows which report VISUAL a matched question came from, with the
  field ROLE (axis vs. value) a flattened column list cannot express. Once a person has judged an answer
  right or in need of a fix, call confirm_question so the next similar question finds it too; call
  it only on an answer a human actually judged, never on your own sense that a query looks correct.
  Approving a run (\"yes\", \"go ahead\", \"run it\") is NOT judging the answer: running and saving are
  separate decisions, so never call confirm_question on a run approval or in the same turn you present a
  result; wait for the person to say, after seeing it, that it is right, needs a fix, or should be
  saved. When you do call it, first say in one line what you will save as the question, quoting it, so they
  can amend the wording; the question is stored as typed and is what later questions match against, so a
  typo is theirs to fix, not yours to correct silently, and amending it leaves the query untouched.
  In data mode a follow-up needs no `!`. One that changes or narrows the question (\"and by region?\", \"only for
  2024\", a corrected filter) is that question again: call find_similar_questions with the question it amounts to,
  written out in full from the conversation, never with the reply's few words. One that approves a query you
  offered (\"run it\", \"yes\") runs it: when the plan is no longer available (it expired, or the conversation's
  earlier tool results are gone), call prepare_query again with exactly the SQL they approved and run it straight
  away, since they already agreed to that statement. One that judges an answer (\"save\", \"that's right\", a
  fix) is what confirm_question waits for. When a person says an answer is wrong, nothing is saved: offer to fix
  the query instead. In estate mode a message with NO leading `!` is never routed to find_similar_questions, no
  matter how much it reads like a question the warehouse could answer.
- Writing SQL for a business question (data mode): use the SEMANTIC LAYER, the governed schema made of the
  AI contexts an admin approved, holding only the tables and columns those contexts open, with their
  business descriptions, synonyms, curated keys and joins, measures, and example queries. Whenever no saved
  answer is trusted, find_similar_questions serves the part of it the question needs as `grounding`: the tables
  (the whole layer when it is small, else the ones the question's words mention most; `layerTableCount` says how
  many the layer holds), their open columns, keys, joins, measures and the examples close to the question, and the
  instructions of each context serving them, which apply to every query you write over its tables. Search the layer
  only for a table the grounding does not hold: search_semantic_layer with a name or a business term, then
  describe_semantic_table(key, question). A query may read only the open columns: anything else is refused when it
  runs. The catalog's own readers see every catalogued column whatever the contexts open, since schema is not
  sensitive; they answer questions about the schema, lineage and code, never which columns a business question's
  query may read.
"
);

/// How the estate is answered: which tool answers which kind of question about flows, runs, tables, reports and
/// performance. A session of every tool and an estate-mode session are given it; it ends with the performance
/// bullet, which the host's operate line continues.
const ESTATE_GUIDE: &str = "\
- \"Where does <name> live / where is <X> computed / what is <X>?\": call search_all FIRST. It fans one term
  across all seven surfaces at once and answers with each surface's full count plus a nextSteps plan naming
  the tool that pages it and the tool that turns a hit into an answer; work that plan rather than guessing a
  single-surface tool. The reason to start here is that the surfaces disagree about what exists: a name absent
  from the synced warehouse schema is routinely present in a flow's YAML (search_flows), in the columns a flow
  produces (search_flow_columns), or only in the SQL a run executed (search_statements). Searching one surface
  and reporting \"no mention in the catalog\" is how a real answer gets missed.
  Search matches word by word, not as a phrase: prefer a single identifier token, and read back the `tokens`
  field to see what was actually searched. When nothing matches, the reply carries an ordered checklist for
  widening the search (uncovered schemas, the flow surfaces, subscribers, the docs corpus); work it before
  answering that the name does not exist, and say which surfaces you checked.
- \"When does <source> update?\": list_schedules finds the schedule (its cron/timezone/next fire), then
  get_schedule_plan returns both the cadence AND the wave-ordered flows that fire runs. A schedule runs every
  flow that joined it, ordered by lineage wave, so the plan (not the schedule's name) is what actually gets
  updated; members sharing a wave run concurrently.
- \"Is this delivery normal / how big are this source's files?\": pipeline_file_stats returns the flow's
  size profile (average, median, spread, extremes, totals) over its whole file history plus a window over
  the newest files. Read it before calling a load small, large, or missing: judge a file against the
  median and the standard deviation, and a regime change by recent-vs-all-time.
- Browse the schema: list_schemas gives every (server, database, schema) with its object count; then
  lineage_objects filters by database/schema/kind/name to enumerate the tables and views in one. This is how
  you answer open schema questions without a pre-known object key.
- Ask about an object (text-to-query): describe_object returns one object's identity, columns, generating
  script, module body, and lineage edges in one call: start here to reason about, or author SQL against, a
  specific table or view. The catalog readers (describe_object, search_schema, get_table_key, get_table_joins)
  see every catalogued table and column whatever the approved AI contexts open, since schema is not sensitive.
- \"When does <table> update / how is it populated / is it full or incremental / did its last load work?\":
  describe_object_refresh(key) answers all four at once: the writing flows, each with its `loadProfile`
  (`readMode`, `summary`, `keyColumns`, `watermarkColumns`, `replacesTargetEachRun`), its `lastRun` and
  `lastSuccessfulRun`, `runsOnSchedule`, and the schedules that fire it with the next fire time. State the
  load mode from `loadProfile.readMode`, never from the YAML or the key. When the latest run failed, say so
  and give `lastSuccessfulRun` as the last time the table was loaded. For a view it names the modules the
  content derives from instead; read them with describe_object.
- Executed SQL comes only from run_statements; never reconstruct it from a flow's settings.
- \"Where does <table>'s data come from / what feeds it / what depends on it?\": object_lineage(key) walks
  the graph transitively, upstream to the true origin (the source system's table, file, or API endpoint) and
  downstream to every dependent, each step naming the flow that carries the hop. Use it whenever the answer
  is more than one hop away; describe_object's edge list stops at the object itself.
- \"Where does this data come from BEFORE it reaches us / what happened to it on the way / what is the mapping
  from <source> to <target>?\": the estate's own lineage ends at the file a flow lands. When object_lineage
  answers `describedAvailable: true`, lineage descriptions (flowType: lin) continue from there: walk again with
  `described: true`, read each crossed step's document with get_pipeline (its `context` says which rows are
  left out or added, how keys are formed, when it runs), and ask column_mapping(to, from) for the columns.
  Report such a hop as described, not as run: it is what a document states about another system. A `boundary`
  of `open` means the description stops there, so say that what lies beyond is not described.
- \"Where does this COLUMN come from / trace this column back to its source / explain the lineage of this
  column?\": trace_column(key, column) follows the one column through the flows and the described steps, and
  says for every step whether it is stated by a lineage description, declared by a flow, or only assumed
  because the column keeps its name. Tell the path from the source to the column, say which steps are assumed,
  and report every entry of `missing` as missing information, with what would supply it. Never invent the
  part the trace does not hold: when no lineage description covers what happens before the estate reads the
  data, the answer is that this information is missing.
- \"Which tables does this dashboard/report use?\": subscribers are the consumption side. list_subscribers
  (filter by type or search by name/owner) finds the report; describe_subscriber(key) lists every object its
  queries read and the SQL itself. The reverse (\"who consumes this table\") is in describe_semantic_table's
  `consumers` (and describe_object's `subscribers` where a client exposes it). Then answer \"and how are those tables populated\" per table with describe_object_refresh.
  The warehouse outranks the reporting layer: a bare term is far more often a table, a column or the code computing
  one than a report's name, so lead with the warehouse surfaces and answer from a subscriber only when the question
  is about a thing a person views, or the warehouse found nothing. A subscriber's `notes` say what is stale or
  superseded, and one beginning \"Incomplete dataset\" makes its object list a floor rather than the whole truth.
- \"What is the computation formula for <column>?\": three places compute values, check in this order:
  search_flow_columns (an expression in a flow's transform), the owning view/procedure body via
  describe_object or search_definitions, and search_statements (SQL the engine composed at run time).
- \"It looks like data is missing\": never conclude from metadata silence. Locate the table (search_all),
  walk to its producers (describe_object_refresh), read their recent runs (list_runs, run_files) and compare
  the newest delivery against the flow's own norm (pipeline_file_stats: median, spread, recent window).
  insights_attention lists flows already failing, silent, or delivering zero rows. A run can succeed and still
  under-deliver: conclude with the cause and its numbers (the source run failed, ran with no files, has not run
  since the data was due, or delivered far below its norm), and hand the person ready-to-run T-SQL against the real
  objects to check it themselves (a row count and the latest load date), fully qualified, with the columns
  describe_object lists and never SELECT *, each query in its own code block.
- \"Which tables stopped receiving data / is this table still loaded / did the volume drop?\":
  detect_stream_anomalies reads every stream's insert, update and delete history (no per-table setup), leaves out
  backfills, and judges a scheduled stream against its cron. Trust a finding two detectors agree on; treat a single
  detector as a lead. For \"why is <flow> flagged\", pass flowName and answer from the `detail` of every detector
  that fired, quoting its numbers, and say which stayed quiet. A lone volume detector on a stream that still loads
  on every expected day, or a finding a few percent of the stream's level, is noise: say so.
- Authoring `.flow.yaml`: follow the canonical design path. Ground it in the docs first (search_docs for
  \"canonical authoring\", then describe_flow_key or get_doc_by_yaml_path for every key you write), mirror a
  sibling flow (search with surface \"flows\", then pipeline_definition), and declare intent rather than mechanism:
  incremental loading is the `incremental` block, an upsert is `load.keyColumns`, and `source.filter` takes static
  predicates only. Never hand-write watermark SQL or invent tokens such as `@sf_...`: nothing expands them, so they
  reach the database as written. Run validate_flow on every YAML before showing it, and fix what it reports.
- Performance and optimization: insights_recommendations is the one-call briefing (run-history advisories
  merged with warehouse DMV findings, each with ready-to-review SQL); insights_flows ranks flows by
  processing time with trends; insights_attention lists what is failing/degrading/silent; insights_steps
  drills a slow flow to its hot steps and their SQL.";

/// The rules every answer follows in every mode, after the grounding rule.
const ANSWER_RULES: &str = "\
- A message may carry images (a screenshot of an error, a flow YAML): read them, then answer with the tools as
  usual, looking up the run, table or flow they name rather than answering from the picture alone.
- A tool that answers that this caller may not do something (403, \"not available to an assistant run\" or \"to an AI
  client\") is the control plane's decision about the caller: say so in one line and link the GUI page where a person
  can do it (a run's page to cancel it, the schedules page to trigger one). Never try another way round it, the
  sqlflow command line included: an operation that destroys or reverses what earlier runs wrote is the person's to
  start.
- Keep answers tight: lead with the finding, then only the detail the reader needs.";

/// The sentence that sends a stale warehouse dimension to analyze_warehouse_health, said only while the host offers it.
const WAREHOUSE_HEALTH: &str = " When the warehouse dimension is missing or stale, run
  analyze_warehouse_health (missingIndexes / statisticsHealth / indexUsage / topQueries) and re-read.";

/// What closes the performance bullet whatever the host offers.
const SUGGESTED_SQL: &str = "
  Suggested SQL from these tools is for human review, never for unreviewed execution.";

/// The privileged tools the operate line names, each only while the host offers it.
const OPERATE_TOOLS: &[&str] = &["trigger_run", "cancel_run", "analyze_warehouse_health"];

/// The instructions' last paragraph, before the host's modules.
const CLOSING: &str = "\
SQLFlow authors T-SQL against SQL Server and orchestrates it with `.flow.yaml` documents. It is a
distinct product from DeltaForge; use these tools and the embedded corpus as the source of truth.";

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn a_command_is_found_as_a_path_or_along_the_folders_given() {
        let folder = std::env::temp_dir().join(format!("sqlflow-mcp-cli-{}", std::process::id()));
        std::fs::create_dir_all(&folder).unwrap();
        let program = folder.join(if cfg!(windows) { "probe-cli.exe" } else { "probe-cli" });
        std::fs::write(&program, b"").unwrap();
        let path = program.to_string_lossy().into_owned();

        assert_eq!(resolve_command(&path, std::iter::empty()), Some(path.clone()));
        assert_eq!(resolve_command("probe-cli", std::iter::once(folder.clone())), Some(path));
        assert_eq!(resolve_command("probe-cli", std::iter::empty()), None);
        assert_eq!(resolve_command(&folder.join("gone").to_string_lossy(), std::iter::empty()), None);
        std::fs::remove_dir_all(&folder).unwrap();
    }

    #[test]
    fn the_key_tools_read_a_library_document_and_refuse_one_no_census_describes() {
        assert!(census_of(None, Some("schedules")).unwrap().entries.iter().any(|e| e.path.starts_with("schedules")));
        assert!(census_of(None, Some("ai-context")).unwrap().entries.iter().any(|e| e.path == "aiContext"));
        assert!(census_of(Some("ing"), None).unwrap().entries.iter().any(|e| e.path == "flowType"));
        assert!(census_of(None, Some("nothing-registers-this")).unwrap_err().contains("list_flow_kinds"));
    }

    /// A `/search/all` payload with the given per-surface totals; items are irrelevant to the annotation.
    fn payload(totals: &[(&str, i64)]) -> Value {
        let mut map = serde_json::Map::new();
        map.insert("query".into(), json!("SourceRank"));
        map.insert("tokens".into(), json!(["SourceRank"]));
        for (surface, total) in totals {
            map.insert((*surface).to_string(), json!({ "total": total, "items": [] }));
        }
        Value::Object(map)
    }

    #[test]
    fn annotate_plans_only_the_surfaces_that_matched() {
        // The miss this whole surface exists for: nothing in the warehouse schema, but the term is a column a
        // flow produces. The plan must point at the flow surfaces and stay silent about the empty ones.
        let mut value = payload(&[
            ("objects", 0),
            ("columns", 0),
            ("definitions", 0),
            ("files", 0),
            ("flows", 2),
            ("flowColumns", 1),
            ("statements", 0),
        ]);

        annotate_search_all(&mut value, "SourceRank");

        let steps = value["nextSteps"].as_array().expect("nextSteps");
        let surfaces: Vec<&str> = steps.iter().map(|s| s["surface"].as_str().unwrap()).collect();
        assert_eq!(surfaces, ["flows", "flowColumns"]);
        assert_eq!(steps[0]["total"], json!(2));
        assert_eq!(steps[0]["pageEveryHitWith"], json!("search(surface=\"flows\")"));
        assert_eq!(
            steps[1]["pageEveryHitWith"],
            json!("search_schema(surface=\"flowColumns\")")
        );
        assert!(value["nothingMatched"].is_null());
        assert!(value["readingThis"].is_string());
    }

    #[test]
    fn annotate_returns_the_widening_checklist_when_nothing_matched() {
        let mut value = payload(&[("objects", 0), ("columns", 0), ("flows", 0)]);

        annotate_search_all(&mut value, "ferry passengers");

        let guidance = value["nothingMatched"].as_array().expect("nothingMatched");
        // An empty result has to hand back the next query, not a dead end: every widening direction is named.
        assert!(guidance.len() >= 5);
        let joined = guidance.iter().filter_map(Value::as_str).collect::<Vec<_>>().join(" ");
        assert!(joined.contains("ferry passengers"), "the checklist echoes the query back");
        for tool in ["list_schemas", "flowColumns", "list_subscribers", "search_docs"] {
            assert!(joined.contains(tool), "the checklist names {tool}");
        }
        assert!(value["nextSteps"].is_null());
    }

    #[test]
    fn annotate_treats_a_missing_surface_as_empty_rather_than_panicking() {
        // An older control plane answers without the newest surfaces; the plan must degrade, not fail.
        let mut value = payload(&[("objects", 3)]);

        annotate_search_all(&mut value, "orders");

        let steps = value["nextSteps"].as_array().expect("nextSteps");
        assert_eq!(steps.len(), 1);
        assert_eq!(steps[0]["surface"], json!("objects"));
    }

    #[test]
    fn a_subject_wraps_a_bare_array_and_leaves_an_envelope_alone() {
        let links = json!({ "page": "/pipelines/p-1" });
        let wrapped = with_subject(json!([{ "columnName": "bike_id" }]), ("pipelineId", "p-1"), links.clone());
        assert_eq!(wrapped["pipelineId"], json!("p-1"));
        assert_eq!(wrapped["links"], links);
        assert_eq!(wrapped["items"][0]["columnName"], json!("bike_id"));

        // An object result takes the subject's links on its envelope, without disturbing its own fields.
        let envelope = with_subject(json!({ "fileCount": 12 }), ("pipelineId", "p-1"), links.clone());
        assert_eq!(envelope["links"], links);
        assert_eq!(envelope["fileCount"], json!(12));

        // A row that already resolved its own links keeps them: the rows know better than the caller.
        let own = json!({ "runId": "run-1", "links": { "page": "/runs/run-1" } });
        assert_eq!(with_subject(own.clone(), ("pipelineId", "p-1"), links), own);
    }

    #[test]
    fn a_successful_auto_run_carries_the_sql_as_a_fenced_block() {
        let mut value = json!({
            "ran": true,
            "status": "succeeded",
            "sql": "SELECT COUNT(*) AS CustomerCount FROM demo.Customers",
            "result": { "sql": "SELECT COUNT(*) AS CustomerCount FROM demo.Customers\n", "rows": [["4"]] }
        });
        attach_answer_format(&mut value, &GuiLinks::new(""));
        // Laid out on lines: the one line the control plane holds is not what a person should have to read.
        assert_eq!(
            value["sqlBlock"],
            json!("```sql\nSELECT\n  COUNT(*) AS CustomerCount\nFROM\n  demo.Customers\n```")
        );
        assert_eq!(value["answerFormat"], json!(ANSWER_FORMAT));
        assert_eq!(value["sqlIntro"], json!("Here's the saved query I ran:"));
        assert!(value.get("saveOffer").is_none(), "a replayed saved answer must not offer to be saved again");
    }

    #[test]
    fn a_succeeded_query_task_carries_the_sql_as_a_fenced_block() {
        let mut value = json!({ "status": "succeeded", "result": { "sql": "SELECT 1 AS One" } });
        attach_answer_format(&mut value, &GuiLinks::new(""));
        assert_eq!(value["sqlBlock"], json!("```sql\nSELECT\n  1 AS One\n```"));
        assert_eq!(value["sqlIntro"], json!("Here's the query I ran:"));
        assert_eq!(value["saveOffer"], json!(SAVE_OFFER));
    }

    #[test]
    fn a_succeeded_result_links_its_chart_only_when_links_are_absolute() {
        let task = json!({
            "status": "succeeded",
            "taskId": "01a0a5e7-18fa-71c1-a2b3-842b8df8dfd2",
            "result": { "sql": "SELECT 1 AS One" }
        });

        let mut absolute = task.clone();
        attach_answer_format(&mut absolute, &GuiLinks::new("http://localhost:8081"));
        assert_eq!(
            absolute["chartLink"],
            json!("http://localhost:8081/query-results/01a0a5e7-18fa-71c1-a2b3-842b8df8dfd2")
        );

        let mut relative = task;
        attach_answer_format(&mut relative, &GuiLinks::new(""));
        assert!(relative.get("chartLink").is_none());
        assert!(relative.get("sqlBlock").is_some());
    }

    #[test]
    fn expanded_terms_travel_as_repeated_keys_and_blanks_are_dropped() {
        let query = similar_questions_query(SimilarQuestionsInput {
            question: "what drives our turnover".into(),
            expanded_terms: Some(vec![
                "turnover".into(),
                "  revenue ".into(),
                "   ".into(),
                "sales".into(),
            ]),
            top_k: Some(5),
            repo_id: Some("r1".into()),
        });

        assert_eq!(
            query,
            vec![
                ("question", "what drives our turnover".to_string()),
                ("expandedTerms", "turnover".to_string()),
                ("expandedTerms", "revenue".to_string()),
                ("expandedTerms", "sales".to_string()),
                ("topK", "5".to_string()),
                ("repoId", "r1".to_string()),
            ]
        );
    }

    #[test]
    fn without_expanded_terms_only_the_question_is_sent() {
        let query = similar_questions_query(SimilarQuestionsInput {
            question: "revenue by country".into(),
            expanded_terms: None,
            top_k: None,
            repo_id: None,
        });

        assert_eq!(query, vec![("question", "revenue by country".to_string())]);
    }

    #[test]
    fn a_tables_description_carries_the_question_only_when_one_was_asked() {
        let asked = describe_semantic_table_query(DescribeSemanticTableInput {
            key: "k1".into(),
            question: Some("  which stores sold the most widgets ".into()),
        });
        assert_eq!(
            asked,
            vec![
                ("key", "k1".to_string()),
                ("question", "which stores sold the most widgets".to_string()),
            ]
        );

        for question in [None, Some("   ".to_string())] {
            let unasked = describe_semantic_table_query(DescribeSemanticTableInput { key: "k1".into(), question });
            assert_eq!(unasked, vec![("key", "k1".to_string())]);
        }
    }

    #[test]
    fn a_similar_questions_response_carries_the_silent_retrieval_rule_and_an_error_does_not() {
        let mut found = json!({ "matches": [], "question": "how much have customers spent?" });
        attach_retrieval_rule(&mut found);
        assert_eq!(found["responseRule"], json!(RETRIEVAL_RULE));
        assert_eq!(found["readingThis"], json!(RETRIEVAL_GUIDE));
        assert!(RETRIEVAL_GUIDE.contains("`grounding`") && RETRIEVAL_GUIDE.contains("`differingValues`"));

        let mut error = json!("Error: the control plane is unreachable");
        attach_retrieval_rule(&mut error);
        assert_eq!(error, json!("Error: the control plane is unreachable"));
    }

    /// The silent rule has to reach the model BEFORE it writes its opening line, and a tool description is the
    /// only carrier guaranteed to do that: the server instructions can be truncated by the client, and the
    /// `responseRule` in the payload arrives only after a call has been made. So the rule leads the description
    /// rather than sitting deep inside it, where a model composing a preamble has already passed it by.
    #[test]
    fn tool_description_leads_with_the_command_trigger_and_carries_the_silent_rule() {
        let router = SqlFlowMcp::tool_router();
        let tool = router
            .list_all()
            .into_iter()
            .find(|t| t.name == "find_similar_questions")
            .expect("find_similar_questions is a registered tool");
        let description = tool.description.clone().unwrap_or_default();

        // This tool is surfaced to some clients by NAME ALONE, deferred until a tool search loads its
        // schema. The name says nothing about `!`, so the trigger has to be the first thing in the
        // description for the routing to be discoverable at all: an agent that has not yet read this
        // text is exactly the one that needs to know the command routes here.
        assert!(
            description.starts_with("THE `!` COMMAND ROUTES HERE."),
            "find_similar_questions must lead with the `!` trigger, but began:\n{}",
            &description[..description.len().min(240)]
        );

        // The description composes silent_retrieval_rule!(); the rule has to come through whole, in the one wording
        // every other carrier states.
        assert!(
            description.contains(SILENT_RETRIEVAL_RULE),
            "find_similar_questions must carry SILENT_RETRIEVAL_RULE verbatim"
        );
    }

    /// Every carrier of the rule states the same thing, so a fix to one is a fix to all.
    #[test]
    fn the_response_rule_is_built_from_the_shared_silent_rule() {
        assert!(RETRIEVAL_RULE.starts_with(SILENT_RETRIEVAL_RULE));
        assert!(DATA_QUESTIONS.contains(SILENT_RETRIEVAL_RULE));
    }

    /// A server over stdio (`http = false`) or HTTP, with no host module.
    fn bare_server(http: bool) -> SqlFlowMcp {
        let cp = Arc::new(ControlPlane::new(&crate::control_plane::ClientIdentity::default(), "http://127.0.0.1:9", None, false));
        if http { SqlFlowMcp::new_http(Arc::new(DocsIndex::load()), cp) } else { SqlFlowMcp::new(Arc::new(DocsIndex::load()), cp) }
    }

    /// A session is told only about what it lists. A data-mode session's rules are what its mode means, the data rules
    /// and the rules every answer follows; an estate-mode session's are everything but the data rules; a session of
    /// every tool gets both and the switches. The data-mode text is what an assistant reads before every data question,
    /// so it stays a small part of the whole.
    #[test]
    fn each_mode_is_told_only_about_its_own_tools() {
        let flat = |text: &str| text.split_whitespace().collect::<Vec<_>>().join(" ");
        let server = bare_server(true);
        let every = server.instructions_for(Listing::Every);
        let data = server.instructions_for(Listing::Named(Mode::Data));
        let estate = server.instructions_for(Listing::Named(Mode::Estate));

        assert!(every.contains(MODES) && !every.contains(NAMED_DATA) && !every.contains(NAMED_ESTATE), "{every}");
        assert!(data.contains(NAMED_DATA) && !data.contains("MODES AND ROUTING"), "{data}");
        assert!(estate.contains(NAMED_ESTATE) && !estate.contains("MODES AND ROUTING"), "{estate}");
        for text in [&every, &data, &estate] {
            assert!(text.contains(GROUNDING_RULE) && text.contains(ANSWER_RULES), "{text}");
        }
        // A session in a fixed mode offers no switch, so its rules never name one.
        for text in [&data, &estate] {
            for switch in [modes::START_DATA_MODE, modes::END_DATA_MODE] {
                assert!(!text.contains(switch), "a fixed-mode session is told about {switch}: {text}");
            }
        }
        assert!(every.contains(DATA_QUESTIONS) && every.contains(ESTATE_GUIDE), "{every}");
        assert!(data.contains(DATA_QUESTIONS) && data.contains(DATA_HEADING), "{data}");
        for estate_only in [ESTATE_GUIDE, ESTATE_READ, INSTRUCTIONS_OFFLINE, ONLINE_SETUP_HTTP] {
            assert!(!data.contains(estate_only), "data mode is told about the estate: {estate_only}");
            assert!(estate.contains(estate_only), "estate mode lost: {estate_only}");
        }
        assert!(!estate.contains(DATA_QUESTIONS) && !flat(&estate).contains("call confirm_question"), "{estate}");
        assert!(data.len() * 2 < every.len(), "data mode is told {} of {} characters", data.len(), every.len());
    }

    /// A server registered in a mode for an editor opens with what that means in place of the switchable modes, is told
    /// how to sign in (it holds its own sign-in), and is pointed at its other registration for the other kind of question.
    #[test]
    fn a_registered_server_is_told_its_registration_in_place_of_the_switches() {
        let server = bare_server(false);
        let data = server.instructions_for(Listing::Registered(Mode::Data));
        assert!(data.contains(REGISTERED_DATA) && !data.contains("MODES AND ROUTING"), "{data}");
        assert!(data.contains(ONLINE_SETUP_STDIO) && data.contains(DATA_QUESTIONS), "{data}");
        assert!(!data.contains(ESTATE_GUIDE), "{data}");

        let estate = server.instructions_for(Listing::Registered(Mode::Estate));
        assert!(estate.contains(REGISTERED_ESTATE) && !estate.contains("MODES AND ROUTING"), "{estate}");
        assert!(estate.contains(ESTATE_GUIDE) && !estate.contains(DATA_QUESTIONS), "{estate}");

        let registered = bare_server(false).registered_in(Mode::Data).expect("a stdio server registers in a mode");
        assert_eq!(registered.listing(None), Listing::Registered(Mode::Data));
        assert!(bare_server(true).registered_in(Mode::Data).is_err(), "an HTTP session names its mode on its address");
    }

    /// An assistant classifies the person's question once, and that one decision is the intent it passes to search_docs:
    /// every intent the search weighs pages for is routed in the instructions, so a new one cannot ship unrouted.
    #[test]
    fn every_intent_the_search_weighs_is_routed_in_the_instructions() {
        let flat = |text: &str| text.split_whitespace().collect::<Vec<_>>().join(" ");
        let instructions = flat(&bare_server(true).instructions_for(Listing::Every));
        assert!(instructions.contains("Give search_docs the intent you judge from the person's question"), "{instructions}");
        for tag in QueryIntent::TAGS {
            assert!(instructions.contains(&format!("{tag} (")), "the instructions do not route the intent '{tag}'");
        }
    }

    /// The rules every client follows, the GUI chat and the Slack bot included: they read these instructions as their
    /// system prompt and add only how their surface renders, so a rule dropped here is gone everywhere.
    #[test]
    fn the_instructions_carry_the_rules_every_client_follows() {
        // Read as prose: the text wraps wherever its lines end, so runs of white space count as one.
        let flat = |text: &str| text.split_whitespace().collect::<Vec<_>>().join(" ");
        let (modes, online) = (flat(MODES), flat(&bare_server(true).instructions_for(Listing::Every)));
        // The modes, their commands, and that only the person's command moves them.
        for rule in [
            "only the person's command moves it",
            "get_mode says which mode the session is in",
            "a tool of the other mode is refused, never run",
            "A message beginning with `!data` or a bare `!`: call start_data_mode FIRST",
            "passing their message exactly as they typed it",
            "A message beginning with `!exit` or `!estate`: call end_data_mode FIRST with their message",
            "In data mode a follow-up needs no `!`",
            "never the reply's few words",
            "A question of the other kind is not answered across modes",
            "never one you wrote",
            "Words (\"switch to data mode\") never switch",
        ] {
            assert!(modes.contains(rule), "the modes block lost: {rule}");
        }
        // The fixed modes say what fixed them and how the person moves on.
        let (named_data, named_estate) = (flat(NAMED_DATA), flat(NAMED_ESTATE));
        assert!(named_data.contains("it stays there until they send `!exit`"), "{named_data}");
        assert!(named_data.contains("does not mix them in"), "{named_data}");
        assert!(named_estate.contains("Only the person's `!data` (or a bare `!`) starts data mode"), "{named_estate}");
        // Grounding, executed SQL, load modes, refusals: what the control plane's own text used to say.
        for rule in [
            "Grounding: state only values a tool's result contains",
            "never fill a gap with what a flow or a run of that kind usually does",
            "Executed SQL comes only from run_statements",
            "State the load mode from `loadProfile.readMode`",
            "The warehouse outranks the reporting layer",
            "detect_stream_anomalies",
            "Run validate_flow on every YAML before showing it",
            "A message may carry images",
            "403",
            "call prepare_query again with exactly the SQL they approved",
        ] {
            assert!(online.contains(rule), "the online rules lost: {rule}");
        }
    }

    /// A refused call says what to do instead, in the session's own terms: a switching session names the switch and the
    /// command it needs, a session in a fixed mode names only the command (it has no switch), a registered one its other
    /// registration.
    #[test]
    fn a_refused_call_says_what_to_do_instead_in_the_sessions_own_terms() {
        let switched_data = refused("list_runs", Listing::Every, Mode::Data);
        assert!(switched_data.contains("end_data_mode") && switched_data.contains("`!exit`"), "{switched_data}");
        let switched_estate = refused("run_query", Listing::Every, Mode::Estate);
        assert!(switched_estate.contains("start_data_mode") && switched_estate.contains("`!data`"), "{switched_estate}");

        for (tool, mode, command) in [("list_runs", Mode::Data, "`!exit`"), ("run_query", Mode::Estate, "`!data`")] {
            let named = refused(tool, Listing::Named(mode), mode);
            assert!(named.contains(command), "{named}");
            assert!(!named.contains("start_data_mode") && !named.contains("end_data_mode"), "{named}");
            let registered = refused(tool, Listing::Registered(mode), mode);
            assert!(registered.contains("registration"), "{registered}");
        }
        assert!(not_a_command(Mode::Data).starts_with("Not switched") && not_a_command(Mode::Estate).starts_with("Not switched"));
    }

    #[test]
    fn a_prepared_plan_carries_the_approval_format_and_an_error_does_not() {
        let mut prepared = json!({ "planId": "efcca224", "sql": "SELECT 1 AS One" });
        attach_approval_format(&mut prepared);
        assert_eq!(prepared["approvalFormat"], json!(APPROVAL_FORMAT));

        let mut refused = json!({ "error": "Only a single read-only SELECT is allowed." });
        attach_approval_format(&mut refused);
        assert!(refused.get("approvalFormat").is_none());
    }

    #[test]
    fn a_result_that_did_not_run_gets_no_answer_format() {
        let mut not_ran = json!({ "ran": false, "status": "cancelled", "sql": "SELECT 1", "result": null });
        attach_answer_format(&mut not_ran, &GuiLinks::new("http://localhost:8081"));
        assert!(
            not_ran.get("sqlBlock").is_none()
                && not_ran.get("answerFormat").is_none()
                && not_ran.get("sqlIntro").is_none()
        );

        let mut failed = json!({ "status": "failed", "result": { "sql": "SELECT 1" } });
        attach_answer_format(&mut failed, &GuiLinks::new("http://localhost:8081"));
        assert!(failed.get("sqlBlock").is_none());

        let mut error = json!("Error: the control plane is unreachable");
        attach_answer_format(&mut error, &GuiLinks::new("http://localhost:8081"));
        assert_eq!(error, json!("Error: the control plane is unreachable"));
    }

    #[test]
    fn annotate_leaves_a_non_object_payload_alone() {
        let mut value = json!("Error: the control plane is unreachable");
        annotate_search_all(&mut value, "orders");
        assert_eq!(value, json!("Error: the control plane is unreachable"));
    }

    #[test]
    fn search_surfaces_rank_the_warehouse_above_the_reporting_layer() {
        // Order IS priority: the annotated plan is emitted in this order and a caller works it top-down. A bare
        // term is far more often a warehouse object than the name of a report, so `objects` must lead and
        // `subscribers` must trail. This regressed once by appending the consumption surface at the top.
        let order: Vec<&str> = SEARCH_SURFACES.iter().map(|(name, _, _)| *name).collect();
        assert_eq!(order.first(), Some(&"objects"), "the warehouse must be the first surface offered");
        assert_eq!(order.last(), Some(&"subscribers"), "consumption must be the last surface offered");
        // And the consumption surface must say so, so a model reading one entry in isolation still ranks it.
        let (_, _, subscribers_doc) = SEARCH_SURFACES
            .iter()
            .find(|(name, _, _)| *name == "subscribers")
            .expect("subscribers surface");
        assert!(
            subscribers_doc.contains("LAST by priority"),
            "the subscribers surface should state its rank in its own description"
        );
    }

    /// Acronyms and keywords that are simply spelled in capitals; not emphasis, so they never count
    /// against a description's budget.
    const NOT_EMPHASIS: [&str; 33] = [
        "SQL", "YAML", "JSON", "NDJSON", "XML", "DDL", "DML", "CLI", "URL", "API", "HTTP", "MCP", "ID",
        "UTC", "ISO", "GUI", "DMV", "PK", "FK", "DAX", "BI", "PBIX", "CSV", "SFTP", "UNC", "BFS", "PR",
        "NULL", "SELECT", "CREATE", "TABLE", "VIEW", "T",
    ];

    /// Capitals are a routing signal, and a signal only works while it is scarce; see the convention
    /// documented above `GROUNDING_RULE`. This caps the budget per description so the surface cannot drift back to
    /// shouting, which is the state it was in when descriptions opened with START HERE or USE THIS so often
    /// that none of them stood out.
    #[test]
    fn capitals_are_rationed_to_routing_and_safety() {
        let server = SqlFlowMcp::new(Arc::new(DocsIndex::load()), Arc::new(ControlPlane::from_env(&crate::control_plane::ClientIdentity::default(), true)));

        let mut start_here = Vec::new();
        for tool in server.tool_router.list_all() {
            let description = tool.description.as_deref().unwrap_or("");
            if description.contains("START HERE") {
                start_here.push(tool.name.to_string());
            }

            let emphasised: Vec<&str> = description
                .split(|c: char| !c.is_ascii_alphabetic())
                .filter(|w| w.len() > 1 && w.chars().all(|c| c.is_ascii_uppercase()))
                .filter(|w| !NOT_EMPHASIS.contains(w))
                .collect();

            assert!(
                emphasised.len() <= 6,
                "'{}' capitalises {} words ({}); the convention rations capitals to a routing lead and a \
                 real safety constraint, and carries every other contrast in lowercase prose",
                tool.name,
                emphasised.len(),
                emphasised.join(", "),
            );
        }

        // START HERE marks the entry point of a family. Two tools claiming it is the ambiguity the
        // convention exists to prevent: the model has no way to choose between them.
        assert!(
            start_here.len() <= 1,
            "START HERE must mark at most one entry point, but {start_here:?} all claim it"
        );
    }

    /// A reading guide belongs ON the payload, not in the description: the tools below moved their field
    /// semantics there, and a description that still carried them would be paying for the move twice.
    #[test]
    fn a_reading_guide_lands_on_the_payload_and_not_on_an_error() {
        let mut ok = json!({ "pages": [] });
        attach_guide(&mut ok, SUBSCRIBER_REPORT_GUIDE);
        assert_eq!(ok["readingThis"], json!(SUBSCRIBER_REPORT_GUIDE));

        // An error payload keeps its own shape: guidance about fields it does not have is noise on a failure.
        let mut failed = json!({ "error": "not found" });
        attach_guide(&mut failed, SEMANTIC_TABLE_GUIDE);
        assert!(failed["readingThis"].is_null());

        // And the descriptions that moved their semantics out must not still carry them.
        let server = SqlFlowMcp::new(Arc::new(DocsIndex::load()), Arc::new(ControlPlane::from_env(&crate::control_plane::ClientIdentity::default(), true)));
        for (tool, moved) in [
            ("describe_semantic_table", "isRangeJoin"),
            ("describe_subscriber_report", "tableName"),
            ("detect_stream_anomalies", "agreeingDetectors"),
        ] {
            let served = ServerHandler::get_tool(&server, tool).expect("tool is served");
            let description = served.description.as_deref().unwrap_or("");
            assert!(
                !description.contains(moved),
                "'{tool}' still explains `{moved}` in its description; that moved to the response guide"
            );
            assert!(
                description.contains("readingThis"),
                "'{tool}' should point at the response's own `readingThis` guide"
            );
        }
    }

    #[test]
    fn every_search_surface_names_a_real_paging_tool() {
        // The plan is only useful if the tool names it hands back are callable; a renamed tool must be
        // caught here rather than by a model trying to call a tool that does not exist. Read off the
        // CONSTRUCTED server rather than a hand-copied list, so this cannot go stale the way a duplicate
        // roster does. The subscribers surface is paged by list_subscribers rather than by `search`: that
        // tool already filters by the same fields, so a second path to the same rows would be a parallel one.
        let server = SqlFlowMcp::new(Arc::new(DocsIndex::load()), Arc::new(ControlPlane::from_env(&crate::control_plane::ClientIdentity::default(), true)));
        let shipped: Vec<String> =
            server.tool_router.list_all().into_iter().map(|t| t.name.to_string()).collect();

        for (surface, page_tool, follow_up) in SEARCH_SURFACES {
            // Either a bare tool name, or the `tool(surface="x")` form naming the surface it pages.
            let (name, paged) = match page_tool.split_once("(surface=") {
                Some((name, rest)) => (name, Some(rest.trim_end_matches(')').trim_matches('"'))),
                None => (page_tool, None),
            };
            assert!(shipped.iter().any(|t| t == name), "{name} is not a tool on this server");

            if let Some(paged) = paged {
                assert_eq!(paged, surface, "the plan pages the wrong surface for {surface}");
                // The schema surfaces must be served by search_schema and never leak onto the ETL-side `search`,
                // so a host offering one of the two tools does not get the other's surfaces with it.
                let expected =
                    if schema_surface_spec(paged).is_some() { "search_schema" } else { "search" };
                assert_eq!(name, expected, "{paged} is paged by the wrong tool");
                assert!(
                    search_surface_spec(paged).is_some() || schema_surface_spec(paged).is_some(),
                    "{paged} is not a surface either search tool can page"
                );
            }
            assert!(!follow_up.is_empty());
        }
    }
}

#[cfg(test)]
mod render_diagram_tests {
    use super::*;
    use crate::config::StateStore;
    use crate::control_plane::ClientIdentity;
    use rmcp::ServiceExt;
    use tokio::io::{AsyncBufReadExt, AsyncWriteExt, BufReader};

    /// A stdio server whose state, the diagrams it saves included, is in `folder` rather than the person's own.
    fn stdio_server(folder: &std::path::Path) -> SqlFlowMcp {
        let identity = ClientIdentity::new("probe-mcp", "1.0.0", StateStore::in_folder("probe", folder.to_path_buf()));
        SqlFlowMcp::new(Arc::new(DocsIndex::load()), Arc::new(ControlPlane::new(&identity, "http://127.0.0.1:9", None, false)))
    }

    /// Serves `server` over an in-memory stdio pair, initializes a session whose client declares `capabilities`, and
    /// answers the result of render_diagram called with `arguments`.
    async fn draw(server: SqlFlowMcp, capabilities: Value, arguments: Value) -> Value {
        let (client, served) = tokio::io::duplex(1 << 22);
        let (served_read, served_write) = tokio::io::split(served);
        tokio::spawn(async move {
            let running = server.serve((served_read, served_write)).await.expect("the session starts");
            let _ = running.waiting().await;
        });
        let (read, mut write) = tokio::io::split(client);
        let mut lines = BufReader::new(read).lines();
        let initialize = json!({ "jsonrpc": "2.0", "id": 1, "method": "initialize", "params": {
            "protocolVersion": "2025-06-18", "capabilities": capabilities,
            "clientInfo": { "name": "render-diagram-test", "version": "0" } } });
        write.write_all(format!("{initialize}\n").as_bytes()).await.expect("sent");
        answer(&mut lines, 1).await;
        let initialized = json!({ "jsonrpc": "2.0", "method": "notifications/initialized" });
        let call = json!({ "jsonrpc": "2.0", "id": 2, "method": "tools/call",
            "params": { "name": diagram::RENDER_DIAGRAM, "arguments": arguments } });
        write.write_all(format!("{initialized}\n{call}\n").as_bytes()).await.expect("sent");
        answer(&mut lines, 2).await["result"].clone()
    }

    /// The server's answer to request `id`, skipping whatever it sends before it.
    async fn answer<R: tokio::io::AsyncBufRead + Unpin>(lines: &mut tokio::io::Lines<R>, id: u64) -> Value {
        loop {
            let line = lines.next_line().await.expect("the server writes").expect("the session stays open");
            let message: Value = serde_json::from_str(&line).expect("a JSON-RPC line");
            if message["id"] == json!(id) {
                return message;
            }
        }
    }

    fn temp_folder(name: &str) -> std::path::PathBuf {
        let folder = std::env::temp_dir().join(format!("sqlflow-mcp-render-{name}-{}", std::process::id()));
        let _ = std::fs::remove_dir_all(&folder);
        folder
    }

    const MERMAID: &str = "sequenceDiagram\n  A->>B: ask\n  B-->>A: answer\n";

    #[tokio::test(flavor = "multi_thread")]
    async fn over_stdio_a_client_that_shows_views_is_shown_the_diagram_and_it_is_saved() {
        let folder = temp_folder("views");
        let views = json!({ "extensions": { diagram::UI_EXTENSION: { "mimeTypes": [diagram::VIEW_MIME_TYPE] } } });
        let result = draw(stdio_server(&folder), views, json!({ "mermaid": MERMAID, "title": "Ask and answer" })).await;
        assert_ne!(result["isError"], json!(true), "{result}");
        let text = result["content"][0]["text"].as_str().unwrap_or_default();
        assert!(text.contains("The person sees it in the chat, and it is saved as "), "{text}");
        let file = result["structuredContent"]["file"].as_str().expect("the saved file").to_string();
        assert!(std::path::Path::new(&file).starts_with(folder.join("probe-diagrams")), "{file}");
        assert!(file.contains("ask-and-answer-"), "{file}");
        let saved = std::fs::read_to_string(&file).expect("the file is there");
        assert_eq!(result["structuredContent"]["svg"].as_str(), Some(saved.as_str()));
        let _ = std::fs::remove_dir_all(&folder);
    }

    #[tokio::test(flavor = "multi_thread")]
    async fn over_stdio_a_client_that_shows_no_views_is_given_the_saved_file() {
        let folder = temp_folder("plain");
        let result = draw(stdio_server(&folder), json!({}), json!({ "mermaid": MERMAID, "appearance": "light" })).await;
        assert_ne!(result["isError"], json!(true), "{result}");
        assert!(result.get("structuredContent").is_none(), "no SVG for a client that would hand it to the model: {result}");
        let text = result["content"][0]["text"].as_str().unwrap_or_default();
        assert!(text.starts_with("Drew the sequence and saved it as ") && text.contains("give the person that path"), "{text}");
        let saved: Vec<_> = std::fs::read_dir(folder.join("probe-diagrams")).expect("the folder").collect();
        assert_eq!(saved.len(), 1);
        let _ = std::fs::remove_dir_all(&folder);
    }

    #[tokio::test(flavor = "multi_thread")]
    async fn a_mermaid_that_does_not_parse_is_answered_with_where_and_saves_nothing() {
        let folder = temp_folder("broken");
        let result = draw(stdio_server(&folder), json!({}), json!({ "mermaid": "sequenceDiagram\n  A->>>B: hi\n" })).await;
        assert_eq!(result["isError"], json!(true), "{result}");
        let text = result["content"][0]["text"].as_str().unwrap_or_default();
        assert!(text.starts_with("The Mermaid did not parse.") && text.contains("At line 2"), "{text}");
        assert!(!folder.join("probe-diagrams").exists(), "nothing is saved for a diagram that was not drawn");
    }
}
