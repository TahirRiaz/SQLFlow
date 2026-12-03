//! The LSP protocol layer over `sqlflow-lang`.
//!
//! Thin by design: it holds a per-document source cache, and every handler
//! delegates to a `sqlflow_lang::features` function, translating the engine's
//! protocol-free result types into `lsp_types`. All position math lives in the
//! engine; this file only reshapes data.
//!
//! Beside the engine's own findings it shows the loader's, when the client names
//! a checker that answers for the loader ([`crate::checks`]): each open file is
//! checked when it opens, again once its edits pause, and every open file again
//! when any file is saved, since a file can refuse another (a flow, a file it
//! names beside it). One check runs at a time, and a check asked for before an edit is
//! passed over for the one asked for after it.

use std::collections::HashMap;
use std::sync::atomic::{AtomicU64, Ordering};
use std::sync::{Arc, OnceLock};
use std::time::Duration;

use sqlflow_lang::features::{
    self, CompletionKind, SemanticTokenKind, Severity, SymbolKind as EngineSymbolKind,
};
use sqlflow_lang::text::{Position as EPos, Range as ERange};
use sqlflow_lang::FlowDocument;
use tokio::sync::{mpsc, Mutex};
use tower_lsp::jsonrpc::Result as RpcResult;
use tower_lsp::lsp_types::*;
use tower_lsp::{Client, LanguageServer};

use crate::checks::{self, CheckFailure, Checker, CheckerCommand, Finding};

/// How long the edits of a document pause before the loader is asked about it.
const CHECK_AFTER_EDITS: Duration = Duration::from_millis(400);

pub struct SqlFlowLsp {
    shared: Arc<Shared>,
    /// What loading the module census files the client named did, told to the client once it is initialized.
    census_loaded: Mutex<Vec<crate::census_dirs::Loaded>>,
    /// The checker the client named and the checks asked for until it starts, or why the one it named cannot be used;
    /// read at initialize, started once the client is initialized.
    checker: Mutex<Option<NamedChecker>>,
    /// Where checks are asked for. Set at initialize, before the client may open a document: the client's
    /// notifications are handled side by side, so a document can open while `initialized` is still running, and its
    /// check waits here for the checker instead of being lost.
    checks: OnceLock<mpsc::UnboundedSender<Work>>,
}

/// The checker the client named, with the checks asked for until it starts; or why the one it named cannot be used.
type NamedChecker = Result<(CheckerCommand, mpsc::UnboundedReceiver<Work>), String>;

/// What the handlers and the checks share.
struct Shared {
    client: Client,
    documents: Mutex<HashMap<Url, OpenDocument>>,
    /// Held while a document's findings are published, so an older publish never lands after a newer one.
    publishing: Mutex<()>,
    /// The last revision given to a document's text.
    revisions: AtomicU64,
}

/// An open document as the client last sent it, with what the loader last said about it.
struct OpenDocument {
    text: String,
    version: i32,
    /// The document's revision: a number the server gives each text it is sent, open or edited, never the same twice,
    /// so a check asked for one text is passed over once the document holds another (reopened, too).
    revision: u64,
    /// The loader's findings from its last answer on this document, each held at the node it names.
    findings: Vec<Finding>,
}

/// What the checks are asked to do.
enum Work {
    /// Check the document at `uri` as it stands at `revision`; `again` checks it even when that text was checked
    /// already (another file was saved, and can change what the loader says of this one).
    Check { uri: Url, revision: u64, again: bool },
    /// Stop the checker: the client is shutting the server down.
    Stop,
}

impl Shared {
    /// A revision no text has had before.
    fn next_revision(&self) -> u64 {
        self.revisions.fetch_add(1, Ordering::Relaxed) + 1
    }
}

impl SqlFlowLsp {
    pub fn new(client: Client) -> Self {
        SqlFlowLsp {
            shared: Arc::new(Shared {
                client,
                documents: Mutex::new(HashMap::new()),
                publishing: Mutex::new(()),
                revisions: AtomicU64::new(0),
            }),
            census_loaded: Mutex::new(Vec::new()),
            checker: Mutex::new(None),
            checks: OnceLock::new(),
        }
    }

    async fn source_of(&self, uri: &Url) -> Option<String> {
        self.shared.documents.lock().await.get(uri).map(|d| d.text.clone())
    }

    /// Asks for a check of the document at `uri` once `after` has passed, when a checker runs.
    fn ask_check(&self, uri: Url, revision: u64, after: Duration, again: bool) {
        let Some(sender) = self.checks.get() else {
            return;
        };
        let sender = sender.clone();
        let work = Work::Check { uri, revision, again };
        if after.is_zero() {
            if sender.send(work).is_err() {
                tracing::debug!("the checks have stopped; nothing is checked");
            }
            return;
        }
        tokio::spawn(async move {
            tokio::time::sleep(after).await;
            if sender.send(work).is_err() {
                tracing::debug!("the checks have stopped; nothing is checked");
            }
        });
    }
}

/// Publishes the engine's findings on the document at `uri` and the loader's, as the document stands now.
async fn publish(shared: &Shared, uri: &Url) {
    let _in_order = shared.publishing.lock().await;
    let snapshot = {
        let documents = shared.documents.lock().await;
        documents.get(uri).map(|d| (d.text.clone(), d.version, d.findings.clone()))
    };
    let Some((text, version, findings)) = snapshot else {
        return;
    };
    let doc = FlowDocument::parse(&text);
    let shown = checks::merge(&doc, features::diagnostics(&doc), &findings)
        .into_iter()
        .map(to_lsp_diagnostic)
        .collect();
    shared.client.publish_diagnostics(uri.clone(), shown, Some(version)).await;
}

/// What a check leaves the document's findings as.
enum Checked {
    /// The loader's findings on the text checked.
    Found(Vec<Finding>),
    /// Nothing to ask the loader about: the findings stay as they are.
    Unchanged,
}

/// Runs the checks one at a time, in the order asked, until it is stopped or the server goes away.
async fn run_checks(shared: Arc<Shared>, mut checker: Checker, mut work: mpsc::UnboundedReceiver<Work>) {
    let client = shared.client.clone();
    match checker.start() {
        Ok(Some(pid)) => {
            client
                .log_message(MessageType::INFO, format!("[checks] the loader's checks run through {} (process {pid})", checker.command()))
                .await;
        }
        Ok(None) => {}
        Err(failure) => {
            client
                .log_message(MessageType::WARNING, format!("[checks] {} {failure}; it is started again for the next check", checker.command()))
                .await;
        }
    }

    let mut checked: HashMap<Url, u64> = HashMap::new();
    let mut said_given_up = false;
    while let Some(next) = work.recv().await {
        let (uri, revision, again) = match next {
            Work::Check { uri, revision, again } => (uri, revision, again),
            Work::Stop => break,
        };
        let text = {
            let documents = shared.documents.lock().await;
            match documents.get(&uri) {
                Some(d) if d.revision == revision => d.text.clone(),
                // Edited since: the request asked for after that edit covers it.
                Some(_) => continue,
                None => {
                    checked.remove(&uri);
                    continue;
                }
            }
        };
        if !again && checked.get(&uri) == Some(&revision) {
            continue;
        }
        checked.insert(uri.clone(), revision);

        let outcome = check_one(&mut checker, &uri, &text).await;
        let findings = match outcome {
            Ok(Checked::Unchanged) => continue,
            Ok(Checked::Found(findings)) => findings,
            Err(CheckFailure::GivenUp(why)) => {
                if !said_given_up {
                    said_given_up = true;
                    client.log_message(MessageType::ERROR, format!("[checks] the loader's checks are off: {why}")).await;
                    client
                        .show_message(
                            MessageType::WARNING,
                            "The loader's checks of open files stopped, so only the editor's own checks are shown. The output of the language server says why; reload the window to start them again.",
                        )
                        .await;
                }
                Vec::new()
            }
            Err(failure) => {
                let path = uri.to_file_path().map(|p| p.display().to_string()).unwrap_or_else(|_| uri.to_string());
                client.log_message(MessageType::WARNING, format!("[checks] {} {failure} (checking {path})", checker.command())).await;
                Vec::new()
            }
        };

        {
            let mut documents = shared.documents.lock().await;
            match documents.get_mut(&uri) {
                Some(d) if d.revision == revision => d.findings = findings,
                _ => continue,
            }
        }
        publish(&shared, &uri).await;
    }
    tracing::debug!("the checks have stopped");
}

/// Asks the loader about one document, as the file it is: a document that is not a file on this machine (one not saved
/// yet) has no folder to read what it names from, and one that does not parse has its syntax error to fix first.
async fn check_one(checker: &mut Checker, uri: &Url, text: &str) -> Result<Checked, CheckFailure> {
    let Ok(path) = uri.to_file_path() else {
        return Ok(Checked::Found(Vec::new()));
    };
    if text.len() > checks::LARGEST_DOCUMENT {
        tracing::debug!("{} holds more than {} bytes and is left to the editor's own checks", path.display(), checks::LARGEST_DOCUMENT);
        return Ok(Checked::Found(Vec::new()));
    }
    let doc = FlowDocument::parse(text);
    if !doc.is_complete() {
        return Ok(Checked::Unchanged);
    }
    let problems = checker.check(&path.to_string_lossy(), text).await?;
    Ok(Checked::Found(problems.iter().map(|p| checks::place(&doc, p)).collect()))
}

/// The folder a checker runs in: the first workspace folder, else the root the client opened.
fn workspace_folder(params: &InitializeParams) -> Option<std::path::PathBuf> {
    if let Some(folder) = params.workspace_folders.as_ref().and_then(|f| f.first()) {
        return folder.uri.to_file_path().ok();
    }
    #[allow(deprecated)]
    params.root_uri.as_ref().and_then(|u| u.to_file_path().ok())
}

#[tower_lsp::async_trait]
impl LanguageServer for SqlFlowLsp {
    async fn initialize(&self, params: InitializeParams) -> RpcResult<InitializeResult> {
        // The census files of the modules the client's build carries: their flow kinds and documents become
        // known before the first document is analysed.
        let directories = crate::census_dirs::directories(params.initialization_options.as_ref());
        *self.census_loaded.lock().await = crate::census_dirs::load(&directories);
        // The checker that answers for the loader, when the client names one.
        *self.checker.lock().await = match checks::command_from(params.initialization_options.as_ref(), workspace_folder(&params)) {
            Ok(Some(command)) => {
                let (sender, receiver) = mpsc::unbounded_channel();
                match self.checks.set(sender) {
                    Ok(()) => Some(Ok((command, receiver))),
                    Err(_) => Some(Err("the client initialized the server twice; the first checker is kept".to_string())),
                }
            }
            Ok(None) => None,
            Err(why) => Some(Err(why)),
        };

        Ok(InitializeResult {
            server_info: Some(ServerInfo {
                name: "sqlflow-lsp".to_string(),
                version: Some(sqlflow_lang::version().to_string()),
            }),
            capabilities: ServerCapabilities {
                text_document_sync: Some(TextDocumentSyncCapability::Options(TextDocumentSyncOptions {
                    open_close: Some(true),
                    change: Some(TextDocumentSyncKind::FULL),
                    save: Some(TextDocumentSyncSaveOptions::SaveOptions(SaveOptions { include_text: Some(false) })),
                    ..Default::default()
                })),
                completion_provider: Some(CompletionOptions {
                    trigger_characters: Some(vec![
                        ":".to_string(),
                        " ".to_string(),
                        "-".to_string(),
                    ]),
                    resolve_provider: Some(false),
                    ..Default::default()
                }),
                hover_provider: Some(HoverProviderCapability::Simple(true)),
                document_symbol_provider: Some(OneOf::Left(true)),
                code_action_provider: Some(CodeActionProviderCapability::Simple(true)),
                semantic_tokens_provider: Some(
                    SemanticTokensServerCapabilities::SemanticTokensOptions(SemanticTokensOptions {
                        legend: SemanticTokensLegend {
                            token_types: semantic_token_legend(),
                            token_modifiers: Vec::new(),
                        },
                        full: Some(SemanticTokensFullOptions::Bool(true)),
                        range: Some(false),
                        ..Default::default()
                    }),
                ),
                ..Default::default()
            },
        })
    }

    async fn initialized(&self, _: InitializedParams) {
        let loaded = std::mem::take(&mut *self.census_loaded.lock().await);
        for outcome in loaded {
            let (kind, message) = match outcome {
                crate::census_dirs::Loaded::Registered { file, kind } => {
                    (MessageType::INFO, format!("registered the census for {kind} from {}", file.display()))
                }
                crate::census_dirs::Loaded::Skipped { path, reason } => {
                    (MessageType::WARNING, format!("skipped the census at {}: {reason}", path.display()))
                }
            };
            self.shared.client.log_message(kind, message).await;
        }

        let checker = self.checker.lock().await.take();
        match checker {
            Some(Ok((command, receiver))) => {
                tokio::spawn(run_checks(Arc::clone(&self.shared), Checker::new(command), receiver));
            }
            Some(Err(why)) => {
                self.shared
                    .client
                    .log_message(MessageType::WARNING, format!("[checks] the loader's checks are off: {why}"))
                    .await;
            }
            None => {
                self.shared
                    .client
                    .log_message(MessageType::INFO, "[checks] no checker is named, so only the editor's own checks run")
                    .await;
            }
        }

        self.shared
            .client
            .log_message(MessageType::INFO, "SQLFlow language server ready")
            .await;
    }

    async fn shutdown(&self) -> RpcResult<()> {
        if let Some(sender) = self.checks.get() {
            if sender.send(Work::Stop).is_err() {
                tracing::debug!("the checks had stopped already");
            }
        }
        Ok(())
    }

    async fn did_open(&self, params: DidOpenTextDocumentParams) {
        let uri = params.text_document.uri;
        let revision = self.shared.next_revision();
        self.shared.documents.lock().await.insert(
            uri.clone(),
            OpenDocument {
                text: params.text_document.text,
                version: params.text_document.version,
                revision,
                findings: Vec::new(),
            },
        );
        publish(&self.shared, &uri).await;
        self.ask_check(uri, revision, Duration::ZERO, false);
    }

    async fn did_change(&self, mut params: DidChangeTextDocumentParams) {
        // FULL sync: the last change contains the whole document.
        let Some(change) = params.content_changes.pop() else {
            return;
        };
        let uri = params.text_document.uri;
        let revision = self.shared.next_revision();
        {
            let mut documents = self.shared.documents.lock().await;
            let Some(document) = documents.get_mut(&uri) else {
                return;
            };
            document.text = change.text;
            document.version = params.text_document.version;
            document.revision = revision;
        }
        publish(&self.shared, &uri).await;
        self.ask_check(uri, revision, CHECK_AFTER_EDITS, false);
    }

    async fn did_save(&self, _: DidSaveTextDocumentParams) {
        let open: Vec<(Url, u64)> = self
            .shared
            .documents
            .lock()
            .await
            .iter()
            .map(|(uri, d)| (uri.clone(), d.revision))
            .collect();
        for (uri, revision) in open {
            self.ask_check(uri, revision, Duration::ZERO, true);
        }
    }

    async fn did_close(&self, params: DidCloseTextDocumentParams) {
        let uri = params.text_document.uri;
        self.shared.documents.lock().await.remove(&uri);
        let _in_order = self.shared.publishing.lock().await;
        self.shared.client.publish_diagnostics(uri, Vec::new(), None).await;
    }


    async fn completion(&self, params: CompletionParams) -> RpcResult<Option<CompletionResponse>> {
        let uri = params.text_document_position.text_document.uri;
        let Some(source) = self.source_of(&uri).await else {
            return Ok(None);
        };
        let doc = FlowDocument::parse(&source);
        let pos = from_lsp_pos(params.text_document_position.position);
        let items = features::completion(&doc, pos)
            .into_iter()
            .map(to_lsp_completion)
            .collect::<Vec<_>>();
        Ok(Some(CompletionResponse::Array(items)))
    }

    async fn hover(&self, params: HoverParams) -> RpcResult<Option<Hover>> {
        let uri = params.text_document_position_params.text_document.uri;
        let Some(source) = self.source_of(&uri).await else {
            return Ok(None);
        };
        let doc = FlowDocument::parse(&source);
        let pos = from_lsp_pos(params.text_document_position_params.position);
        Ok(features::hover(&doc, pos).map(|h| Hover {
            contents: HoverContents::Markup(MarkupContent {
                kind: MarkupKind::Markdown,
                value: h.markdown,
            }),
            range: h.range.map(to_lsp_range),
        }))
    }

    async fn document_symbol(
        &self,
        params: DocumentSymbolParams,
    ) -> RpcResult<Option<DocumentSymbolResponse>> {
        let uri = params.text_document.uri;
        let Some(source) = self.source_of(&uri).await else {
            return Ok(None);
        };
        let doc = FlowDocument::parse(&source);
        let symbols = features::document_symbols(&doc)
            .into_iter()
            .map(to_lsp_symbol)
            .collect::<Vec<_>>();
        Ok(Some(DocumentSymbolResponse::Nested(symbols)))
    }

    async fn code_action(
        &self,
        params: CodeActionParams,
    ) -> RpcResult<Option<CodeActionResponse>> {
        let uri = params.text_document.uri.clone();
        let Some(source) = self.source_of(&uri).await else {
            return Ok(None);
        };
        let doc = FlowDocument::parse(&source);
        let range = from_lsp_range(params.range);
        let actions = features::code_actions(&doc, range)
            .into_iter()
            .map(|a| {
                let mut changes = HashMap::new();
                changes.insert(
                    uri.clone(),
                    a.edits
                        .into_iter()
                        .map(|e| TextEdit {
                            range: to_lsp_range(e.range),
                            new_text: e.new_text,
                        })
                        .collect(),
                );
                CodeActionOrCommand::CodeAction(CodeAction {
                    title: a.title,
                    kind: Some(CodeActionKind::REFACTOR),
                    edit: Some(WorkspaceEdit {
                        changes: Some(changes),
                        ..Default::default()
                    }),
                    ..Default::default()
                })
            })
            .collect::<Vec<_>>();
        Ok(Some(actions))
    }

    async fn semantic_tokens_full(
        &self,
        params: SemanticTokensParams,
    ) -> RpcResult<Option<SemanticTokensResult>> {
        let uri = params.text_document.uri;
        let Some(source) = self.source_of(&uri).await else {
            return Ok(None);
        };
        let doc = FlowDocument::parse(&source);
        let data = encode_semantic_tokens(features::semantic_tokens(&doc));
        Ok(Some(SemanticTokensResult::Tokens(SemanticTokens {
            result_id: None,
            data,
        })))
    }
}

// --- Conversions -----------------------------------------------------------

fn from_lsp_pos(p: Position) -> EPos {
    EPos {
        line: p.line,
        character: p.character,
    }
}

fn to_lsp_pos(p: EPos) -> Position {
    Position {
        line: p.line,
        character: p.character,
    }
}

fn from_lsp_range(r: Range) -> ERange {
    ERange::new(from_lsp_pos(r.start), from_lsp_pos(r.end))
}

fn to_lsp_range(r: ERange) -> Range {
    Range {
        start: to_lsp_pos(r.start),
        end: to_lsp_pos(r.end),
    }
}

fn to_lsp_diagnostic(d: features::Diagnostic) -> Diagnostic {
    Diagnostic {
        range: to_lsp_range(d.range),
        severity: Some(match d.severity {
            Severity::Error => DiagnosticSeverity::ERROR,
            Severity::Warning => DiagnosticSeverity::WARNING,
            Severity::Information => DiagnosticSeverity::INFORMATION,
            Severity::Hint => DiagnosticSeverity::HINT,
        }),
        code: d.code.map(NumberOrString::String),
        source: Some("sqlflow".to_string()),
        message: d.message,
        ..Default::default()
    }
}

fn to_lsp_completion(c: features::CompletionItem) -> CompletionItem {
    CompletionItem {
        label: c.label,
        kind: Some(match c.kind {
            CompletionKind::Field => CompletionItemKind::FIELD,
            CompletionKind::EnumMember => CompletionItemKind::ENUM_MEMBER,
            CompletionKind::Snippet => CompletionItemKind::SNIPPET,
        }),
        detail: c.detail,
        documentation: c.documentation.map(|d| {
            Documentation::MarkupContent(MarkupContent {
                kind: MarkupKind::Markdown,
                value: d,
            })
        }),
        insert_text: Some(c.insert_text),
        insert_text_format: Some(if c.is_snippet {
            InsertTextFormat::SNIPPET
        } else {
            InsertTextFormat::PLAIN_TEXT
        }),
        sort_text: Some(c.sort_text),
        ..Default::default()
    }
}

/// The semantic-token legend, in the index order the encoder relies on.
///
/// An editor that speaks LSP colours YAML with a grammar of its own, which already
/// tells a key from a value from a comment in the colours of the editor's theme.
/// A token sent here paints over that colour, so only what the grammar cannot know
/// is sent: that a value is one of the values its key allows. Every key is not
/// sent as a `property`, which a theme colours as a variable (or not at all), and
/// an unknown key or a value outside its set is not sent either: no theme colours
/// such a token, so it would only take the grammar's colour away, and each is a
/// diagnostic already, underlined where it is.
fn semantic_token_legend() -> Vec<SemanticTokenType> {
    vec![SemanticTokenType::ENUM_MEMBER]
}

/// Index of a token kind into [`semantic_token_legend`], for the kinds that are sent.
fn semantic_token_type(kind: SemanticTokenKind) -> Option<u32> {
    match kind {
        SemanticTokenKind::EnumMember => Some(0),
        SemanticTokenKind::Property | SemanticTokenKind::UnknownKey | SemanticTokenKind::InvalidValue => None,
    }
}

/// Encode engine tokens (already sorted, single-line, non-overlapping) into the
/// LSP delta form: each token is relative to the previous one. A token of a kind
/// that is not sent is left out.
fn encode_semantic_tokens(tokens: Vec<features::SemanticToken>) -> Vec<SemanticToken> {
    let mut data = Vec::with_capacity(tokens.len());
    let mut prev_line = 0u32;
    let mut prev_start = 0u32;
    for tok in tokens {
        let Some(token_type) = semantic_token_type(tok.kind) else {
            continue;
        };
        let line = tok.range.start.line;
        let start = tok.range.start.character;
        // Engine tokens never span lines, so end.character is on the same line.
        let length = tok.range.end.character.saturating_sub(start);
        let delta_line = line - prev_line;
        let delta_start = if delta_line == 0 { start - prev_start } else { start };
        data.push(SemanticToken {
            delta_line,
            delta_start,
            length,
            token_type,
            token_modifiers_bitset: 0,
        });
        prev_line = line;
        prev_start = start;
    }
    data
}

fn to_lsp_symbol(s: features::DocumentSymbol) -> DocumentSymbol {
    #[allow(deprecated)]
    DocumentSymbol {
        name: s.name,
        detail: s.detail,
        kind: match s.kind {
            EngineSymbolKind::Object => SymbolKind::OBJECT,
            EngineSymbolKind::Array => SymbolKind::ARRAY,
            EngineSymbolKind::Field => SymbolKind::FIELD,
        },
        tags: None,
        deprecated: None,
        range: to_lsp_range(s.range),
        selection_range: to_lsp_range(s.selection_range),
        children: Some(s.children.into_iter().map(to_lsp_symbol).collect()),
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn only_a_value_its_key_allows_is_coloured_and_the_grammar_keeps_every_key() {
        let doc = FlowDocument::parse("name: demo\nsource:\n  type: csv\n  notAKey: 1\nload:\n  mode: sideways\n");
        let engine = features::semantic_tokens(&doc);
        assert!(engine.iter().any(|t| t.kind == SemanticTokenKind::Property));
        assert!(engine.iter().any(|t| t.kind == SemanticTokenKind::UnknownKey));
        assert!(engine.iter().any(|t| t.kind == SemanticTokenKind::InvalidValue));

        let sent = encode_semantic_tokens(engine);
        assert_eq!(semantic_token_legend(), vec![SemanticTokenType::ENUM_MEMBER]);
        assert_eq!(sent.len(), 1, "only `csv`: {sent:?}");
        assert_eq!((sent[0].delta_line, sent[0].delta_start, sent[0].length, sent[0].token_type), (2, 8, 3, 0));
    }
}
