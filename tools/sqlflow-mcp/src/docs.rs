//! The embedded reference corpus and its search surface.
//!
//! `manifest.json` (the machine index) and every page body are compiled into
//! the binary (see `build.rs`). This module parses the manifest once at startup
//! and answers the doc tools the reference README prescribes: `search_docs`,
//! `get_doc`, `get_doc_by_yaml_path`, `get_doc_by_cli_command`, `related_docs`,
//! and `list_docs`.
//!
//! A host module adds reference pages of its own ([`DocPage`], [`DocsIndex::add`]):
//! they are indexed beside the embedded corpus and answered by the same tools.
//!
//! The search ([`DocsIndex::rank`]) reads what a question asks for ([`QueryIntent`]) as well as what it is about, and
//! ranks a page by how well its text matches times how well its kind ([`DocKind`]) answers that kind of question. The
//! index is composed once (load, add, remove) and then shared by every session: what the ranking derives from the pages
//! is built on the first search, behind a `OnceLock`, and never changes after.

mod query;
mod rank;

use serde::Deserialize;
use std::collections::HashMap;
use std::sync::OnceLock;

pub use query::QueryIntent;
use rank::Ranker;

// Generated: `pub static DOC_BODIES: &[(&str, &str)]`.
include!(concat!(env!("OUT_DIR"), "/docs_bodies.rs"));

const MANIFEST_JSON: &str = include_str!("../../../docs/reference/manifest.json");

#[derive(Debug, Clone, Deserialize)]
pub struct DocMeta {
    pub id: String,
    pub path: String,
    pub title: String,
    #[serde(rename = "type")]
    pub doc_type: String,
    #[serde(default)]
    pub summary: String,
    #[serde(default)]
    pub keywords: Vec<String>,
    /// The keys the page documents, as a reader sees them written.
    #[serde(default, rename = "yamlPath")]
    pub yaml_path: Option<String>,
    /// The keys the page documents, as `build_manifest.py` reads them from `yaml_path`: what leads a key to its page.
    #[serde(default, rename = "yamlKeys")]
    pub yaml_keys: Vec<YamlKey>,
    #[serde(default, rename = "cliCommand")]
    pub cli_command: Option<String>,
    #[serde(default)]
    pub related: Vec<String>,
    /// Traceability back to the code each fact was verified against. Retained
    /// from the manifest so it can be surfaced on demand.
    #[serde(default, rename = "sourceRefs")]
    #[allow(dead_code)]
    pub source_refs: Vec<String>,
}

impl DocMeta {
    /// The metadata of a page a host module adds: its id (unique across the whole index), title,
    /// type (one of [`DOC_TYPES`]), the path it is shown under, its one-line summary, and the keywords a search matches
    /// it on (a keyword of several words is also matched as a phrase).
    pub fn page(id: &str, title: &str, doc_type: &str, path: &str, summary: &str, keywords: &[&str]) -> DocMeta {
        DocMeta {
            id: id.to_string(),
            path: path.to_string(),
            title: title.to_string(),
            doc_type: doc_type.to_string(),
            summary: summary.to_string(),
            keywords: keywords.iter().map(|k| k.to_string()).collect(),
            yaml_path: None,
            yaml_keys: Vec::new(),
            cli_command: None,
            related: Vec::new(),
            source_refs: Vec::new(),
        }
    }

    /// The `.flow.yaml` key path the page documents, for every document kind, so `get_doc_by_yaml_path` finds it.
    pub fn for_yaml_path(mut self, yaml_path: &str) -> DocMeta {
        self.yaml_path = Some(yaml_path.to_string());
        self.yaml_keys = vec![YamlKey { path: yaml_path.to_string(), ..YamlKey::default() }];
        self
    }

    /// The top-level CLI command the page documents, so `get_doc_by_cli_command` finds it.
    pub fn for_cli_command(mut self, command: &str) -> DocMeta {
        self.cli_command = Some(command.to_string());
        self
    }

    /// The ids of the pages `related_docs` lists for this one.
    pub fn related_to(mut self, ids: &[&str]) -> DocMeta {
        self.related = ids.iter().map(|id| id.to_string()).collect();
        self
    }
}

/// A key a page documents: its path from the document's root (empty for the root itself), with `<name>` for a key the
/// document names itself and `[]` after a list, and the document kinds and source types it is documented for (none: all).
#[derive(Debug, Clone, Default, PartialEq, Eq, Deserialize)]
pub struct YamlKey {
    pub path: String,
    #[serde(default, rename = "flowTypes")]
    pub flow_types: Vec<String>,
    #[serde(default, rename = "documentTypes")]
    pub document_types: Vec<String>,
    #[serde(default, rename = "sourceTypes")]
    pub source_types: Vec<String>,
}

/// What a document a key is looked up from says it is: its `flowType` or its `documentType`, and a file flow's
/// `source.type`. Each is optional: a lookup that knows none of them takes the page that documents the key for every kind.
#[derive(Debug, Clone, Copy, Default)]
pub struct KeyContext<'a> {
    pub flow_type: Option<&'a str>,
    pub document_type: Option<&'a str>,
    pub source_type: Option<&'a str>,
}

/// What a page is, from its type, and so which kind of question it answers best (see [`QueryIntent`]).
#[derive(Debug, Clone, Copy, PartialEq, Eq, Hash)]
pub enum DocKind {
    /// Says exactly what a verb, key, source option or table takes and does.
    Reference,
    /// Explains how a part works.
    Concept,
    /// Walks through a task end to end, or maps a problem to the shape that solves it.
    Guide,
    /// Says why it is this way, how pieces fit, what broke.
    Rationale,
}

impl DocKind {
    pub const ALL: [DocKind; 4] = [DocKind::Reference, DocKind::Concept, DocKind::Guide, DocKind::Rationale];

    pub fn tag(self) -> &'static str {
        match self {
            DocKind::Reference => "reference",
            DocKind::Concept => "concept",
            DocKind::Guide => "guide",
            DocKind::Rationale => "rationale",
        }
    }

    /// The kind of a page type, in any case; none for a type the index does not take.
    pub fn of_type(doc_type: &str) -> Option<DocKind> {
        DOC_TYPES.iter().find(|(t, _)| t.eq_ignore_ascii_case(doc_type)).map(|(_, kind)| *kind)
    }
}

/// Every page type the index takes, and its kind: the reference corpus's types, then the wiki's.
pub const DOC_TYPES: &[(&str, DocKind)] = &[
    ("cli-command", DocKind::Reference),
    ("flow-reference", DocKind::Reference),
    ("source-type", DocKind::Reference),
    ("table", DocKind::Reference),
    ("concept", DocKind::Concept),
    ("guide", DocKind::Guide),
    ("pattern", DocKind::Guide),
    ("decision", DocKind::Rationale),
    ("narrative", DocKind::Rationale),
    ("incident", DocKind::Rationale),
    ("map", DocKind::Rationale),
];

/// A reference page with its body: what a host module adds to the index. The body is compiled into
/// the module's own binary (`include_str!`), as the embedded corpus is compiled into this one.
#[derive(Debug, Clone)]
pub struct DocPage {
    pub meta: DocMeta,
    pub body: &'static str,
}

#[derive(Deserialize)]
struct Manifest {
    #[serde(default)]
    product: String,
    #[serde(default)]
    docs: Vec<DocMeta>,
}

/// A search hit: the page, its kind, and its score (comparable only within one search).
pub struct Hit<'a> {
    pub meta: &'a DocMeta,
    pub kind: DocKind,
    pub score: f64,
}

/// A question ranked: what it was read as asking for, and the pages that answer it, best first.
pub struct Ranking<'a> {
    /// The intent the pages were weighed for: the caller's, or the one the question's words ask for.
    pub intent: QueryIntent,
    /// What the question is about, as it was searched for.
    pub topic: String,
    /// The question as it was searched for when nothing matched it as written: each word no page holds replaced by
    /// the nearest one that pages do.
    pub corrected: Option<String>,
    pub hits: Vec<Hit<'a>>,
}

/// The page types a search reaches only when its type filter names them. A `table` page documents one
/// table of a product's database, and a product keeps dozens whose columns share the words of every
/// task question, so an untyped search would rank them above the page that answers it. They are still
/// listed, fetched and related like any page, and a search with `type: table` ranks them alone.
pub const ON_REQUEST_TYPES: &[&str] = &["table"];

/// The loaded corpus: metadata plus page bodies keyed by id, and the ranking built from them on the first search.
pub struct DocsIndex {
    pub product: String,
    docs: Vec<DocMeta>,
    bodies: HashMap<String, &'static str>,
    ranker: OnceLock<Ranker>,
}

// Every session searches one index at the same time: a field that cannot be shared must fail the build, not a session.
const _: () = {
    const fn shared<T: Send + Sync>() {}
    shared::<DocsIndex>();
};

impl DocsIndex {
    /// Parse the embedded manifest and index the embedded bodies.
    pub fn load() -> DocsIndex {
        let manifest: Manifest =
            serde_json::from_str(MANIFEST_JSON).expect("embedded manifest.json is invalid");
        for doc in &manifest.docs {
            assert!(
                DocKind::of_type(&doc.doc_type).is_some(),
                "embedded manifest.json gives the page '{}' the type '{}', which is not one of {}",
                doc.id,
                doc.doc_type,
                type_names()
            );
        }
        let bodies = DOC_BODIES.iter().map(|(id, body)| (id.to_string(), *body)).collect();
        DocsIndex {
            product: manifest.product,
            docs: manifest.docs,
            bodies,
            ranker: OnceLock::new(),
        }
    }

    /// Indexes a host module's pages beside the embedded corpus. Nothing is added unless every page
    /// can be: an id has to be a non-empty token and unique across the whole index (it is what
    /// `get_doc` fetches by), a page needs a title, a type of [`DOC_TYPES`] and a body, and every key it documents a
    /// key path.
    pub fn add(&mut self, pages: Vec<DocPage>) -> Result<(), String> {
        let mut seen: Vec<&str> = Vec::with_capacity(pages.len());
        for page in &pages {
            let id = page.meta.id.as_str();
            if id.is_empty() || id.chars().any(|c| c.is_whitespace() || c.is_control()) {
                return Err(format!("a reference page has the id '{id}', which is not one token"));
            }
            if self.bodies.contains_key(id) || self.docs.iter().any(|d| d.id == id) || seen.contains(&id) {
                return Err(format!("the reference page id '{id}' is already indexed; a page's id is its own"));
            }
            if page.meta.title.trim().is_empty() || page.meta.doc_type.trim().is_empty() {
                return Err(format!("the reference page '{id}' has no title or no type"));
            }
            if DocKind::of_type(&page.meta.doc_type).is_none() {
                return Err(format!(
                    "the reference page '{id}' has the type '{}', which is not one of {}",
                    page.meta.doc_type,
                    type_names()
                ));
            }
            if page.body.trim().is_empty() {
                return Err(format!("the reference page '{id}' has no body"));
            }
            if let Some(key) = page.meta.yaml_keys.iter().find(|key| !is_key_path(&key.path)) {
                return Err(format!(
                    "the reference page '{id}' documents '{}', which is not a key path (keys joined by '.', a list's \
                     key followed by [], a key the document names itself written <name>)",
                    key.path
                ));
            }
            seen.push(id);
        }
        for page in pages {
            self.bodies.insert(page.meta.id.clone(), page.body);
            self.docs.push(page.meta);
        }
        self.ranker = OnceLock::new();
        Ok(())
    }

    /// Takes the page `id` out of the index: it is no longer listed, searched or fetched, and a related list naming it
    /// leaves it out. True when the index held it.
    pub fn remove(&mut self, id: &str) -> bool {
        let before = self.docs.len();
        self.docs.retain(|d| d.id != id);
        let body = self.bodies.remove(id).is_some();
        self.ranker = OnceLock::new();
        body || self.docs.len() != before
    }

    pub fn len(&self) -> usize {
        self.docs.len()
    }

    pub fn is_empty(&self) -> bool {
        self.docs.is_empty()
    }

    /// The product label from the manifest (e.g. "SQLFlow V3").
    pub fn product(&self) -> &str {
        &self.product
    }

    pub fn all(&self) -> &[DocMeta] {
        &self.docs
    }

    pub fn get_meta(&self, id: &str) -> Option<&DocMeta> {
        self.docs.iter().find(|d| d.id == id)
    }

    pub fn body(&self, id: &str) -> Option<&'static str> {
        self.bodies.get(id).copied()
    }

    /// Ranks the pages for a question, the question's own words deciding what kind of answer it asks for; see
    /// [`DocsIndex::rank`]. An optional `type` filter narrows the corpus; without one, the pages of the types in
    /// [`ON_REQUEST_TYPES`] are left out.
    pub fn search(&self, query: &str, doc_type: Option<&str>, limit: usize) -> Vec<Hit<'_>> {
        self.rank(query, doc_type, None, limit).hits
    }

    /// Ranks the pages for a question: a stemmed BM25 over each page's title, keywords, summary and text, a page whose
    /// address or name the question is lifted, a keyword phrase the question holds counted, and the sum weighed by how
    /// well the page's kind answers the intent (the caller's, or the one the question's words ask for). When no page
    /// matches, the question is searched once more with each word no page holds corrected to the nearest one that does.
    pub fn rank(&self, query: &str, doc_type: Option<&str>, intent: Option<QueryIntent>, limit: usize) -> Ranking<'_> {
        let ranker = self.ranker();
        let mut ranked = ranker.rank(&self.docs, query, doc_type, intent);
        let mut corrected = None;
        if ranked.hits.is_empty() {
            if let Some(fixed) = ranker.correct(query) {
                let again = ranker.rank(&self.docs, &fixed, doc_type, intent);
                if !again.hits.is_empty() {
                    ranked = again;
                    corrected = Some(fixed);
                }
            }
        }
        let hits = ranked
            .hits
            .into_iter()
            .take(limit)
            .map(|(doc, score)| Hit { meta: &self.docs[doc], kind: ranker.kind(doc), score })
            .collect();
        Ranking { intent: ranked.intent, topic: ranked.topic, corrected, hits }
    }

    /// The ranking data, built from the pages on the first search; a search arriving meanwhile waits for it.
    fn ranker(&self) -> &Ranker {
        self.ranker.get_or_init(|| {
            Ranker::build(&self.docs, |id| {
                self.bodies.get(id).copied().expect("every indexed page has a body: load embeds one, add requires one")
            })
        })
    }

    /// The page that documents a key, looked up from a document of the kind `context` names. A key matches segment by
    /// segment (a `<name>` matching any one, `[]` and an index ignored, any case). The page whose key matches the whole
    /// path comes first, then one whose key is the longest documented prefix (so `source.options.header` falls back to
    /// the page of `source.options`). Among those, a page documenting it for the document's own kind or source type
    /// comes before one documenting it for every kind, which comes before one documenting it for a kind the lookup does
    /// not know; a page documenting it for another kind is left out. A page that documents a kind's root answers any
    /// key of that kind no page documents.
    pub fn by_yaml_path(&self, yaml_path: &str, context: KeyContext<'_>) -> Option<&DocMeta> {
        let wanted = key_segments(yaml_path);
        let mut best: Option<(KeyRank, &DocMeta)> = None;
        for doc in &self.docs {
            for key in &doc.yaml_keys {
                let Some(fit) = key_fit(key, context) else {
                    continue;
                };
                let segments = key_segments(&key.path);
                if segments.len() > wanted.len() || !segments.iter().zip(&wanted).all(|(k, w)| segment_matches(k, w)) {
                    continue;
                }
                let exact = segments.len() == wanted.len();
                if segments.is_empty() && !exact && fit < 2 {
                    continue;
                }
                let placeholders = segments.iter().filter(|s| s.starts_with('<')).count();
                let rank = (exact, segments.len(), fit, std::cmp::Reverse(placeholders));
                if best.as_ref().is_none_or(|(held, _)| rank > *held) {
                    best = Some((rank, doc));
                }
            }
        }
        best.map(|(_, doc)| doc)
    }

    /// Find the doc for a CLI command (e.g. `run`, `lineage`).
    pub fn by_cli_command(&self, command: &str) -> Option<&DocMeta> {
        self.docs
            .iter()
            .find(|d| d.cli_command.as_deref() == Some(command))
    }

    /// Resolve the `related` ids of a doc to their metadata.
    pub fn related(&self, id: &str) -> Vec<&DocMeta> {
        let Some(meta) = self.get_meta(id) else {
            return Vec::new();
        };
        meta.related
            .iter()
            .filter_map(|rid| self.get_meta(rid))
            .collect()
    }
}

/// How well a documented key answers a lookup, best highest: whether it matches the whole path, how many segments it
/// matches, how well its kinds fit the document's (see [`key_fit`]), and the fewer placeholders it needed.
type KeyRank = (bool, usize, u8, std::cmp::Reverse<usize>);

fn type_names() -> String {
    DOC_TYPES.iter().map(|(t, _)| *t).collect::<Vec<_>>().join(", ")
}

/// A key path's segments, a list's `[]` or an index left off, empty segments dropped.
fn key_segments(path: &str) -> Vec<&str> {
    path.split('.')
        .map(|segment| segment.find('[').map_or(segment, |at| &segment[..at]).trim())
        .filter(|segment| !segment.is_empty())
        .collect()
}

fn segment_matches(key: &str, wanted: &str) -> bool {
    (key.starts_with('<') && key.ends_with('>')) || key.eq_ignore_ascii_case(wanted)
}

/// How well a key's kinds fit what a lookup knows of its document: 2 when it is documented for the document's own kind
/// or source type, 1 when for every kind, 0 when for a kind the lookup does not know; none when for another kind.
fn key_fit(key: &YamlKey, context: KeyContext<'_>) -> Option<u8> {
    let contains = |list: &[String], value: &str| list.iter().any(|item| item.eq_ignore_ascii_case(value));
    let mut named = false;
    let mut unknown = false;
    if !key.flow_types.is_empty() || !key.document_types.is_empty() {
        match (context.flow_type, context.document_type) {
            (None, None) => unknown = true,
            (flow, document) => {
                if flow.is_some_and(|f| contains(&key.flow_types, f)) || document.is_some_and(|d| contains(&key.document_types, d)) {
                    named = true;
                } else {
                    return None;
                }
            }
        }
    }
    if !key.source_types.is_empty() {
        match context.source_type {
            None => unknown = true,
            Some(source) if contains(&key.source_types, source) => named = true,
            Some(_) => return None,
        }
    }
    Some(if unknown { 0 } else if named { 2 } else { 1 })
}

/// Whether a documented key is a key path: empty for the document's root, else keys joined by `.`, each a name, a `$`
/// name or a `<name>` placeholder, followed by `[]` for a list.
fn is_key_path(path: &str) -> bool {
    let name = |s: &str| {
        let mut chars = s.chars();
        chars.next().is_some_and(|c| c.is_ascii_alphabetic() || c == '_')
            && chars.all(|c| c.is_ascii_alphanumeric() || c == '_' || c == '-')
    };
    path.is_empty()
        || path.split('.').all(|segment| {
            let segment = segment.strip_suffix("[]").unwrap_or(segment);
            match segment.strip_prefix('<').and_then(|s| s.strip_suffix('>')) {
                Some(inner) => name(inner),
                None => name(segment.strip_prefix('$').unwrap_or(segment)),
            }
        })
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::sync::Arc;

    fn ids(hits: &[Hit<'_>]) -> Vec<String> {
        hits.iter().map(|hit| hit.meta.id.clone()).collect()
    }

    #[test]
    fn loads_every_page_body() {
        let idx = DocsIndex::load();
        assert!(idx.len() >= 70, "expected the full corpus");
        for meta in idx.all() {
            assert!(idx.body(&meta.id).is_some(), "missing body for {}", meta.id);
        }
    }

    #[test]
    fn searches_and_resolves() {
        let idx = DocsIndex::load();
        let hits = idx.search("lineage", None, 10);
        assert!(!hits.is_empty());
        // yamlPath fallback to the longest documented prefix.
        assert!(idx.by_yaml_path("source.options.header", KeyContext::default()).is_some());
    }

    #[test]
    fn every_page_has_the_kind_of_its_type() {
        let idx = DocsIndex::load();
        let kind = |id: &str| {
            let meta = idx.get_meta(id).unwrap_or_else(|| panic!("{id} is a page of SQLFlow's corpus"));
            DocKind::of_type(&meta.doc_type)
        };
        assert_eq!(kind("cli-run"), Some(DocKind::Reference));
        assert_eq!(kind("flow-ing"), Some(DocKind::Reference));
        assert_eq!(kind("source-type-csv"), Some(DocKind::Reference));
        assert_eq!(kind("concept-lineage-tiers"), Some(DocKind::Concept));
        assert_eq!(kind("guide-write-a-report"), Some(DocKind::Guide));
        assert_eq!(kind("wiki-string-first-landing"), Some(DocKind::Rationale));
        for meta in idx.all() {
            assert!(DocKind::of_type(&meta.doc_type).is_some(), "{} has the type {}", meta.id, meta.doc_type);
        }
        assert_eq!(DocKind::of_type("TABLE"), Some(DocKind::Reference));
        assert_eq!(DocKind::of_type("tables"), None);
        assert_eq!(DocKind::ALL.map(|k| k as usize), [0, 1, 2, 3], "the weights are read by a kind's position");
    }

    /// What a person or an assistant asks about lineage beyond the estate, and the page that answers each. A lineage
    /// description is only as useful as it is findable, so its pages are held to the questions they were written for.
    #[test]
    fn a_question_about_lineage_beyond_the_estate_finds_its_page() {
        let idx = DocsIndex::load();
        let questions: &[(&str, &[&str])] = &[
            ("where does a landed file come from before the drop-off zone", &["flow-lin", "concept-described-lineage", "guide-describe-an-upstream-step"]),
            ("describe a step another system runs", &["flow-lin", "guide-describe-an-upstream-step"]),
            ("flowType lin keys", &["flow-lin"]),
            ("source to target column mapping of a described step", &["flow-lin-columns"]),
            ("why are described steps not shown in the lineage graph by default", &["concept-described-lineage", "guide-lineage-graph"]),
            ("write a lineage description for a databricks job", &["guide-describe-an-upstream-step", "flow-lin"]),
            ("trace a column back to its source", &["concept-column-trace"]),
            ("where does this column come from and what is missing", &["concept-column-trace", "flow-lin-columns"]),
        ];
        let mut missed = Vec::new();
        for (question, answers) in questions {
            let top: Vec<String> = ids(&idx.search(question, None, 5));
            if !answers.iter().any(|answer| top.iter().any(|id| id == answer)) {
                missed.push(format!("'{question}' found {top:?}, not any of {answers:?}"));
            }
        }
        assert!(missed.is_empty(), "questions whose answer is not in the top five:\n{}", missed.join("\n"));
        assert_eq!(
            idx.by_yaml_path("writes[].columns", KeyContext::default()).map(|page| page.id.as_str()),
            Some("flow-lin-columns")
        );
    }

    /// What a person or an assistant asks about reports (`flowType: rpt`), and the page that answers each. A report is
    /// written by whoever wants to look at their data, so its pages are held to the questions that person arrives with.
    #[test]
    fn a_question_about_a_report_finds_its_page() {
        let idx = DocsIndex::load();
        let questions: &[(&str, &[&str])] = &[
            ("how do I see how many rows the staging area holds per source", &["guide-write-a-report", "flow-rpt"]),
            ("flowType rpt keys", &["flow-rpt"]),
            ("show a query as a bar chart", &["flow-rpt-views"]),
            ("filter a report by a parameter", &["flow-rpt", "guide-write-a-report"]),
            ("why can a report not be scheduled", &["concept-reports", "flow-rpt"]),
            ("write a report", &["guide-write-a-report"]),
            ("who may run a report query and what is recorded", &["concept-reports"]),
            ("click a bar to set a parameter", &["flow-rpt-views", "guide-write-a-report"]),
        ];
        let mut missed = Vec::new();
        for (question, answers) in questions {
            let top: Vec<String> = ids(&idx.search(question, None, 5));
            if !answers.iter().any(|answer| top.iter().any(|id| id == answer)) {
                missed.push(format!("'{question}' found {top:?}, not any of {answers:?}"));
            }
        }
        assert!(missed.is_empty(), "questions whose answer is not in the top five:\n{}", missed.join("\n"));
        assert_eq!(
            idx.by_yaml_path("queries.<query>.show", KeyContext::default()).map(|page| page.id.as_str()),
            Some("flow-rpt-views")
        );
    }

    #[test]
    fn a_documented_key_leads_to_its_page_for_the_documents_kind() {
        let idx = DocsIndex::load();
        let page = |path: &str, flow_type: Option<&str>, source_type: Option<&str>| {
            idx.by_yaml_path(path, KeyContext { flow_type, document_type: None, source_type })
                .map(|meta| meta.id.clone())
        };
        let ing = Some("ing");
        assert_eq!(page("load", None, None).as_deref(), Some("flow-load"));
        assert_eq!(page("load", ing, None).as_deref(), Some("flow-ing-load"));
        assert_eq!(page("matchKeys.thresholdPercent", ing, None).as_deref(), Some("flow-ing-match-keys-threshold"));
        assert_eq!(page("matchKeys.thresholdPercent", None, None).as_deref(), Some("flow-ing-match-keys-threshold"));
        assert_eq!(page("source.options.rowXPath", None, Some("xml")).as_deref(), Some("source-type-xml"));
        assert_eq!(page("source.options.header", None, Some("CSV")).as_deref(), Some("source-type-csv"));
        assert_eq!(page("source.options.header", None, Some("parquet")).as_deref(), Some("source-type-parquet"));
        assert_eq!(page("source.type", None, None).as_deref(), Some("flow-source"));
        // A key no page documents falls back to the root of its kind's page; without a kind, to nothing.
        assert_eq!(page("nothing.documents.this", ing, None).as_deref(), Some("flow-ing"));
        assert_eq!(page("nothing.documents.this", None, None), None);
        assert_eq!(page("", Some("rpt"), None).as_deref(), Some("flow-rpt"));
        assert_eq!(page("LOAD", None, None).as_deref(), Some("flow-load"));
        assert_eq!(page("writes[0].columns", None, None).as_deref(), Some("flow-lin-columns"));
    }

    #[test]
    fn every_documented_key_leads_back_to_its_page() {
        let idx = DocsIndex::load();
        let mut lost = Vec::new();
        for meta in idx.all() {
            for key in &meta.yaml_keys {
                let path: Vec<&str> =
                    key.path.split('.').map(|s| if s.starts_with('<') { "someName" } else { s }).collect();
                let context = KeyContext {
                    flow_type: key.flow_types.first().map(String::as_str),
                    document_type: key.document_types.first().map(String::as_str),
                    source_type: key.source_types.first().map(String::as_str),
                };
                let found = idx.by_yaml_path(&path.join("."), context).map(|page| page.id.as_str());
                if found != Some(meta.id.as_str()) {
                    lost.push(format!("{} documents {key:?}, which leads to {found:?}", meta.id));
                }
            }
        }
        assert!(lost.is_empty(), "{}", lost.join("\n"));
    }

    #[test]
    fn a_key_path_is_keys_joined_by_dots() {
        for good in ["", "load", "writes[].columns", "terms.<term>.$see", "queries.<query>.show", "a_b.c-d"] {
            assert!(is_key_path(good), "{good}");
        }
        for bad in ["load and mode", "schema.columns (table)", "a..b", "<>", "$", "a.<b c>", "9load"] {
            assert!(!is_key_path(bad), "{bad}");
        }
    }

    fn page(id: &str, body: &'static str) -> DocPage {
        DocPage {
            meta: DocMeta::page(id, "Probe targets", "concept", "probe/targets.md", "What a probe target is.", &["probe", "target"])
                .for_yaml_path("probe.target")
                .for_cli_command("probe")
                .related_to(&["cli-run"]),
            body,
        }
    }

    #[test]
    fn a_module_page_is_answered_by_every_doc_lookup() {
        let mut idx = DocsIndex::load();
        let before = idx.len();
        idx.add(vec![page("probe-targets", "# Probe targets")]).expect("the page is added");

        assert_eq!(idx.len(), before + 1);
        assert_eq!(idx.body("probe-targets"), Some("# Probe targets"));
        assert_eq!(idx.get_meta("probe-targets").map(|m| m.path.as_str()), Some("probe/targets.md"));
        assert_eq!(idx.search("probe target", None, 3)[0].meta.id, "probe-targets");
        assert_eq!(idx.search("probe", Some("concept"), 3)[0].meta.id, "probe-targets");
        assert_eq!(
            idx.by_yaml_path("probe.target.timeout", KeyContext::default()).map(|m| m.id.as_str()),
            Some("probe-targets")
        );
        assert_eq!(idx.by_cli_command("probe").map(|m| m.id.as_str()), Some("probe-targets"));
        assert_eq!(idx.related("probe-targets").iter().map(|m| m.id.as_str()).collect::<Vec<_>>(), ["cli-run"]);
        // The embedded corpus is untouched.
        assert!(idx.body("cli-run").is_some());
    }

    #[test]
    fn a_page_is_found_by_a_word_only_its_text_holds() {
        let mut idx = DocsIndex::load();
        assert!(idx.search("zanzibarquux", None, 5).is_empty());
        idx.add(vec![page("probe-targets", "# Probe targets\n\nThe zanzibarQuux option holds a probe back.")])
            .expect("the page is added");
        assert_eq!(ids(&idx.search("zanzibarQuux", None, 5)), ["probe-targets"]);
        // A page taken out is no longer searched, though the ranking was built before.
        assert!(idx.remove("probe-targets"));
        assert!(idx.search("zanzibarquux", None, 5).is_empty());
    }

    #[test]
    fn a_page_that_cannot_be_indexed_adds_nothing() {
        let mut idx = DocsIndex::load();
        let before = idx.len();

        // One good page beside one that takes an embedded page's id: neither is added.
        let refused = idx.add(vec![page("probe-targets", "# ok"), page("cli-run", "# clash")]).unwrap_err();
        assert!(refused.contains("'cli-run' is already indexed"), "{refused}");
        assert_eq!(idx.len(), before);
        assert!(idx.body("probe-targets").is_none());

        assert!(idx.add(vec![page("probe-a", "# a"), page("probe-a", "# b")]).unwrap_err().contains("already indexed"));
        assert!(idx.add(vec![page("probe targets", "# a")]).unwrap_err().contains("not one token"));
        assert!(idx.add(vec![page("", "# a")]).unwrap_err().contains("not one token"));
        assert!(idx.add(vec![page("probe-empty", "  ")]).unwrap_err().contains("has no body"));
        let mut untitled = page("probe-untitled", "# a");
        untitled.meta.title = " ".to_string();
        assert!(idx.add(vec![untitled]).unwrap_err().contains("no title"));
        let mut untyped = page("probe-untyped", "# a");
        untyped.meta.doc_type = "tables".to_string();
        let refused = idx.add(vec![untyped]).unwrap_err();
        assert!(refused.contains("has the type 'tables', which is not one of cli-command"), "{refused}");
        let mut prose = page("probe-prose", "# a");
        prose.meta = prose.meta.for_yaml_path("probe.target and probe.timeout");
        assert!(idx.add(vec![prose]).unwrap_err().contains("which is not a key path"));
        assert_eq!(idx.len(), before);
    }

    #[test]
    fn a_table_page_is_searched_only_when_the_search_asks_for_tables() {
        let mut idx = DocsIndex::load();
        let table = DocPage {
            meta: DocMeta::page(
                "probe-table-attempt",
                "probe.Attempt: every probe attempt, its outcome and its error",
                "table",
                "tables/attempt.md",
                "One row per probe attempt: the target probed, the outcome and the error.",
                &["probe attempt", "probe table"],
            ),
            body: "# probe.Attempt",
        };
        idx.add(vec![table, page("probe-targets", "# Probe targets")]).expect("the pages are added");

        let untyped: Vec<String> = ids(&idx.search("probe attempt outcome", None, 50));
        assert!(untyped.iter().any(|id| id == "probe-targets"), "{untyped:?}");
        assert!(!untyped.iter().any(|id| id == "probe-table-attempt"), "an untyped search left the table page in: {untyped:?}");

        let tables = idx.search("probe attempt outcome", Some("table"), 5);
        assert_eq!(tables.first().map(|h| h.meta.id.as_str()), Some("probe-table-attempt"));
        assert!(tables.iter().all(|h| h.meta.doc_type == "table"));

        // Still fetched, listed and related like any page.
        assert_eq!(idx.body("probe-table-attempt"), Some("# probe.Attempt"));
        assert!(idx.all().iter().any(|d| d.id == "probe-table-attempt"));
    }

    #[test]
    fn a_question_is_read_for_what_it_asks_and_what_it_is_about() {
        let idx = DocsIndex::load();
        let ranking = idx.rank("show me an example of a report", None, None, 5);
        assert_eq!(ranking.intent, QueryIntent::Howto);
        assert_eq!(ranking.topic, "report");
        assert_eq!(ranking.corrected, None);
        assert_eq!(ranking.hits.first().map(|h| (h.meta.id.as_str(), h.kind)), Some(("guide-write-a-report", DocKind::Guide)));

        // The caller's intent is the one the pages are weighed for.
        let given = idx.rank("report", None, Some(QueryIntent::Reference), 5);
        assert_eq!(given.intent, QueryIntent::Reference);
        assert_eq!(given.hits.first().map(|h| h.kind), Some(DocKind::Reference));

        // A question that is a page's address asks for that page.
        let named = idx.rank("sqlflow run", None, None, 5);
        assert_eq!(named.intent, QueryIntent::Reference);
        assert_eq!(named.hits.first().map(|h| h.meta.id.as_str()), Some("cli-run"));
        let by_kind = idx.rank("flowType: ing", None, None, 5);
        assert_eq!(by_kind.hits.first().map(|h| h.meta.id.as_str()), Some("flow-ing"));
    }

    #[test]
    fn a_misspelt_question_is_searched_as_corrected() {
        let idx = DocsIndex::load();
        let ranking = idx.rank("schedulle", None, None, 5);
        assert_eq!(ranking.corrected.as_deref(), Some("schedule"));
        assert_eq!(ranking.hits.first().map(|h| h.meta.id.as_str()), Some("flow-schedule"));
        // A question that matches as written is not corrected, and one no correction helps finds nothing.
        assert_eq!(idx.rank("schedule", None, None, 5).corrected, None);
        let nothing = idx.rank("qqqqqqqq zzzzzzzz", None, None, 5);
        assert!(nothing.hits.is_empty());
        assert_eq!(nothing.corrected, None);
    }

    #[test]
    fn edge_questions_answer_without_failing() {
        let idx = DocsIndex::load();
        assert!(idx.search("", None, 10).is_empty());
        assert!(idx.search("   ", None, 10).is_empty());
        assert!(idx.search("?!", None, 10).is_empty());
        assert!(idx.search("lineage", None, 0).is_empty());
        assert!(idx.search("lineage", Some("no-such-type"), 10).is_empty());
        assert!(!idx.search("load: { mode: upsert, keyColumns: [Id] } -- SELECT * FROM t WHERE a = 'b'", None, 10).is_empty());
        assert!(!idx.search(&"lineage graph ".repeat(5_000), None, 10).is_empty());
        assert!(!idx.search("LINEAGE", None, 10).is_empty());
        assert!(idx.search("Ærø søknad over 120 tegn", None, 10).len() <= 10);
        let scores: Vec<f64> = idx.search("lineage", None, 50).iter().map(|h| h.score).collect();
        assert!(scores.windows(2).all(|pair| pair[0] >= pair[1]), "best first: {scores:?}");
        assert!(scores.iter().all(|score| score.is_finite() && *score > 0.0), "{scores:?}");
    }

    /// The index is shared by every session: sixteen threads race the first search, which builds the ranking, and every
    /// answer equals the one a single thread gets from an index of its own.
    #[test]
    fn searches_from_many_threads_agree() {
        const QUESTIONS: &[&str] = &[
            "what are lineage tiers",
            "sqlflow run",
            "show me an example of a report",
            "why are sql modules kept in the repository",
            "csv source options",
            "lineag",
            "run failed with invalid column name",
        ];
        let answer = |idx: &DocsIndex| -> Vec<Vec<(String, u64)>> {
            QUESTIONS
                .iter()
                .map(|q| idx.search(q, None, 20).iter().map(|h| (h.meta.id.clone(), h.score.to_bits())).collect())
                .collect()
        };
        let alone = answer(&DocsIndex::load());
        let shared = Arc::new(DocsIndex::load());
        let answers: Vec<Vec<Vec<(String, u64)>>> = std::thread::scope(|scope| {
            let handles: Vec<_> = (0..16).map(|_| scope.spawn(|| answer(&shared))).collect();
            handles.into_iter().map(|h| h.join().expect("a searching thread")).collect()
        });
        for (thread, got) in answers.iter().enumerate() {
            assert_eq!(got, &alone, "thread {thread} ranked differently");
        }
    }
}
