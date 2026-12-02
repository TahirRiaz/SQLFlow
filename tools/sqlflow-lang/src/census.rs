//! The key census: SQLFlow's machine-readable `.flow.yaml` model.
//!
//! The `keys*.json` files under `docs/reference/flow/` describe every
//! attribute of every flow document kind, and of the subscriber and schedule
//! libraries. They are embedded here at compile time (`include_str!`) so the
//! analysis engine ships as a single binary with no runtime file dependency.
//! Each flow kind's file is selected by the open document's `flowType`; the
//! shared file (`keys.shared.json`) is merged into every kind that runs because
//! its blocks (`connections`, `servicePrincipals`, the invoke hooks) are reused
//! across kinds, and so are the envelope keys the document loader reads for
//! every such kind (`schedule`, `mode`). The kinds that are never run as a flow
//! (`lin`, `rpt`) take neither: each is its own keys. A library is selected by
//! its root key.
//!
//! A census `path` is a dot-path with three segment shapes:
//!   * a plain key            `source.options.header`
//!   * a list element `[]`    `transform.columns[].name`
//!   * a dotted literal key    `source.options["fileDate.from"]`
//!   * an open-dict wildcard   `connections.<name>.provider`
//!
//! These are parsed into [`Seg`] sequences so an authored YAML path can be
//! matched structurally rather than by fragile string equality.
//!
//! A host module registers census files of its own at run time ([`register`]):
//! one for each flow kind it adds, by `flowType`, and one for each document of
//! its own, by `documentType`. A document of a registered kind is analysed
//! against that census exactly as SQLFlow's own flows are against theirs.

use serde::Deserialize;
use std::collections::BTreeMap;

/// One census attribute as stored in a `keys*.json` file.
#[derive(Debug, Clone, Deserialize)]
pub struct KeyEntry {
    pub path: String,
    #[serde(rename = "type")]
    pub ty: String,
    /// `required` in the JSON is either a bool or a prose string for a
    /// conditional requirement ("single-endpoint form only ..."); a non-empty
    /// string counts as required. A strict bool here used to fail the whole
    /// file's parse and silently EMPTY the census for that flow kind.
    #[serde(default, deserialize_with = "required_flag")]
    pub required: bool,
    #[serde(default)]
    pub default: Option<String>,
    #[serde(default, rename = "enumValues")]
    pub enum_values: Option<Vec<String>>,
    #[serde(default)]
    pub description: String,
    #[serde(default, rename = "appliesWhen")]
    pub applies_when: Option<String>,
    #[serde(default, rename = "definedIn")]
    pub defined_in: Option<String>,
    #[serde(default)]
    pub validation: Option<String>,
    /// True for an attribute whose value is free-form: any key at any depth below it is valid (a literal JSON
    /// object an author writes whole, say), so nothing under it is flagged as unknown.
    #[serde(default, rename = "freeForm")]
    pub free_form: bool,
    /// Parsed structural form of `path`, computed once at load time.
    #[serde(skip)]
    pub segs: Vec<Seg>,
}

/// The kind of single value an attribute takes, when its census type names exactly one that the loader converts the
/// written text to, and refuses the document over when the text is not one.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum ScalarType {
    /// A whole number (`int`, `integer`).
    Integer,
    /// A number, whole or not (`number`, `double`, `decimal`, `float`).
    Number,
    /// True or false (`bool`, `boolean`).
    Boolean,
}

impl KeyEntry {
    /// The single kind of value this attribute takes, or None when its type is text, a block, a list, or one of several
    /// (`string|object`), which the census cannot hold a written value against.
    pub fn scalar_type(&self) -> Option<ScalarType> {
        match self.ty.trim() {
            "int" | "integer" => Some(ScalarType::Integer),
            "number" | "double" | "decimal" | "float" => Some(ScalarType::Number),
            "bool" | "boolean" => Some(ScalarType::Boolean),
            _ => None,
        }
    }
}

/// Deserialize the census `required` field: a bool passes through; a prose
/// string (a conditional requirement) is required-when-present, so non-empty
/// maps to `true`; null/absent maps to `false`.
fn required_flag<'de, D>(deserializer: D) -> Result<bool, D::Error>
where
    D: serde::Deserializer<'de>,
{
    #[derive(Deserialize)]
    #[serde(untagged)]
    enum Flag {
        Bool(bool),
        Text(String),
        Null,
    }
    Ok(match Flag::deserialize(deserializer)? {
        Flag::Bool(b) => b,
        Flag::Text(s) => !s.trim().is_empty(),
        Flag::Null => false,
    })
}

/// A single segment of a census path.
#[derive(Debug, Clone, PartialEq, Eq)]
pub enum Seg {
    /// A fixed key, e.g. `source` or the dotted literal `fileDate.from`.
    Key(String),
    /// A sequence element, written `[]` in the census.
    List,
    /// An arbitrary dictionary key, written `<name>` / `<param>` in the census.
    Wild,
}

/// A segment of a path reconstructed from an authored document.
#[derive(Debug, Clone, PartialEq, Eq)]
pub enum AuthoredSeg {
    Key(String),
    List,
}

/// Parse a census `path` string into structural segments.
///
/// Single-pass scanner: it never splits on `.` blindly, because a dotted
/// literal such as `["fileDate.from"]` legitimately contains a `.`.
pub fn parse_path(path: &str) -> Vec<Seg> {
    let mut segs = Vec::new();
    let mut ident = String::new();
    let mut chars = path.chars().peekable();

    // Flush the accumulated identifier as a Key (or Wild for `<...>`).
    fn flush(ident: &mut String, segs: &mut Vec<Seg>) {
        if ident.is_empty() {
            return;
        }
        if ident.starts_with('<') && ident.ends_with('>') {
            segs.push(Seg::Wild);
        } else {
            segs.push(Seg::Key(std::mem::take(ident)));
        }
        ident.clear();
    }

    while let Some(c) = chars.next() {
        match c {
            '.' => flush(&mut ident, &mut segs),
            '[' => {
                flush(&mut ident, &mut segs);
                match chars.peek() {
                    Some(']') => {
                        chars.next();
                        segs.push(Seg::List);
                    }
                    Some('"') | Some('\'') => {
                        let quote = chars.next().unwrap();
                        let mut lit = String::new();
                        for qc in chars.by_ref() {
                            if qc == quote {
                                break;
                            }
                            lit.push(qc);
                        }
                        // consume the trailing ']'
                        while let Some(&nc) = chars.peek() {
                            chars.next();
                            if nc == ']' {
                                break;
                            }
                        }
                        segs.push(Seg::Key(lit));
                    }
                    _ => {
                        // Unbracketed index form is not used by the census, but
                        // treat any `[...]` we do not recognise as a list.
                        for nc in chars.by_ref() {
                            if nc == ']' {
                                break;
                            }
                        }
                        segs.push(Seg::List);
                    }
                }
            }
            other => ident.push(other),
        }
    }
    flush(&mut ident, &mut segs);
    segs
}

impl Seg {
    fn matches(&self, authored: &AuthoredSeg) -> bool {
        match (self, authored) {
            (Seg::Key(k), AuthoredSeg::Key(a)) => k == a,
            (Seg::Wild, AuthoredSeg::Key(_)) => true,
            (Seg::List, AuthoredSeg::List) => true,
            _ => false,
        }
    }
}

/// A resolved key census for one document kind (the flowType file merged with
/// the shared file).
#[derive(Debug, Clone, Default)]
pub struct Census {
    pub entries: Vec<KeyEntry>,
    /// True when the loader of this kind refuses a document carrying an undocumented key, rather than
    /// ignoring the key, so a diagnostic can say which of the two will happen.
    pub strict: bool,
}

/// Outcome of resolving an authored path against the census.
pub enum Resolution<'a> {
    /// The path names a documented attribute.
    Exact(&'a KeyEntry),
    /// The path is a valid container (a strict prefix of documented attributes)
    /// but has no leaf entry of its own.
    Container,
    /// The path is a member of an open dictionary (`<name>`), so any key is
    /// valid here.
    OpenDictMember,
    /// The path matches nothing in the census.
    Unknown,
}

impl Census {
    /// Deserialize a `keys*.json` body, parsing every path into segments.
    pub fn parse(json: &str) -> Result<Vec<KeyEntry>, serde_json::Error> {
        #[derive(Deserialize)]
        struct File {
            #[serde(default)]
            keys: Vec<KeyEntry>,
        }
        let mut file: File = serde_json::from_str(json)?;
        for e in &mut file.keys {
            e.segs = parse_path(&e.path);
        }
        Ok(file.keys)
    }

    /// Build the census for a given `flowType` (None/"" selects the file flow),
    /// merging in the shared cross-cutting blocks.
    /// The census for a parsed document. A subscriber or schedule library is not discriminated by `flowType`,
    /// so it cannot be selected by [`Census::for_flow_type`]; analysing one against the file-flow census would
    /// report every key it has as unknown.
    pub fn for_document(doc: &crate::document::FlowDocument) -> Census {
        match doc.kind {
            crate::document::DocumentKind::Subscribers => Census::for_subscribers(),
            crate::document::DocumentKind::Schedules => Census::for_schedules(),
            crate::document::DocumentKind::AiContext => Census::for_ai_context(),
            crate::document::DocumentKind::Flow => Census::for_flow_type(doc.flow_type.as_deref()),
            crate::document::DocumentKind::Document => doc
                .document_type
                .as_deref()
                .and_then(Census::for_document_type)
                .unwrap_or_default(),
        }
    }

    /// The census a module registered for a `documentType`, or None when none is registered: such a
    /// document is not a flow, so no census of SQLFlow's own describes it.
    pub fn for_document_type(document_type: &str) -> Option<Census> {
        let kind = CensusKind::DocumentType(document_type.trim().to_string());
        let module = registered_census(&kind)?;
        let mut entries = module.entries;
        if !entries.iter().any(|e| e.path == "documentType") {
            entries.push(discriminator_entry("documentType", &kind));
        }
        Some(Census { entries, strict: module.strict })
    }

    /// The subscriber library census: the library's own keys plus the shared `connections` block, which a
    /// library uses exactly as a flow document does and which is therefore defined once, in keys.shared.json.
    /// The other shared blocks (the invoke hooks, the service principals) are deliberately left out: they
    /// belong to a pipeline, and a library declares none.
    pub fn for_subscribers() -> Census {
        let mut entries = Census::parse(SUBSCRIBERS).unwrap_or_default();
        entries.extend(
            Census::parse(SHARED)
                .unwrap_or_default()
                .into_iter()
                .filter(|e| e.path == "connections" || e.path.starts_with("connections.")),
        );
        Census { entries, strict: false }
    }

    pub fn for_flow_type(flow_type: Option<&str>) -> Census {
        let ft = flow_type.map(str::trim).filter(|s| !s.is_empty());
        // A flow kind a module registered is described by the module's census alone, with SQLFlow's shared
        // blocks when the module says its kind takes them.
        if let Some(module) = ft.and_then(|t| registered_census(&CensusKind::FlowType(t.to_string()))) {
            let mut entries = module.entries;
            if !entries.iter().any(|e| e.path == "flowType") {
                entries.push(discriminator_entry("flowType", &module.kind));
            }
            if module.envelope {
                let have: std::collections::HashSet<String> = entries.iter().map(|e| e.path.clone()).collect();
                entries.extend(Census::parse(FILE_FLOW).unwrap_or_default().into_iter().filter(|e| {
                    !have.contains(&e.path) && matches!(e.segs.first(), Some(Seg::Key(k)) if ENVELOPE_KEYS.contains(&k.as_str()))
                }));
            }
            if module.shared {
                let have: std::collections::HashSet<String> = entries.iter().map(|e| e.path.clone()).collect();
                entries.extend(Census::parse(SHARED).unwrap_or_default().into_iter().filter(|e| !have.contains(&e.path)));
            }
            return Census { entries, strict: module.strict };
        }

        let primary = match ft {
            None => FILE_FLOW,
            Some("ing") => ING,
            Some("exp") => EXP,
            Some("sp") => SP,
            Some("inv") => INV,
            Some("hc") => HC,
            Some("scm") => SCM,
            Some("sch") => SCH,
            Some("batch") => BATCH,
            Some("api") => API,
            Some("cpy") => CPY,
            Some("sftp") => SFTP,
            Some("cal") => CAL,
            Some("trl") => TRL,
            Some("lin") => LIN,
            Some("rpt") => RPT,
            // Unknown flowType: fall back to the file flow so hover/completion
            // still work on the shared and root keys while diagnostics flag the
            // bad discriminator.
            Some(_) => FILE_FLOW,
        };
        let mut entries = Census::parse(primary).unwrap_or_default();
        // The `flowType` discriminator is documented once, centrally, in the
        // file-flow census and intentionally not repeated in the per-kind
        // files. Ensure it is always present so it is never mis-flagged as an
        // unknown key on a typed document.
        if ft.is_some() {
            // The `flowType` discriminator is a document-envelope key the loader parses before it dispatches on the
            // kind, documented once, in the file-flow census. A typed census gets it unless it defines it itself. The
            // other envelope keys the loader reads (`schedule`, `mode`) are merged below, into every kind but batch.
            let have: std::collections::HashSet<String> = entries.iter().map(|e| e.path.clone()).collect();
            let envelope: Vec<KeyEntry> = Census::parse(FILE_FLOW)
                .unwrap_or_default()
                .into_iter()
                .filter(|e| e.path == "flowType" && !have.contains(&e.path))
                .collect();
            entries.extend(envelope);
        }
        // A document that is never run as a flow: a lineage description (flowType: lin), which is metadata, and a
        // report (flowType: rpt), whose read-only queries a person runs from the report's page. Neither takes a
        // connections block, a service principal or an invoke hook, and the loader of each refuses a schedule, a mode
        // or a lifecycle. Its census is its own keys and nothing merged in, and it is strict as its loader is, so a
        // key that would keep the document from loading is an error here too.
        if ft.is_some_and(|t| NEVER_RUN_FLOW_TYPES.contains(&t)) {
            return Census { entries, strict: true };
        }
        // Merge shared blocks that the primary file does not already define.
        let shared = Census::parse(SHARED).unwrap_or_default();
        let have: std::collections::HashSet<&str> =
            entries.iter().map(|e| e.path.as_str()).collect::<std::collections::HashSet<_>>();
        let extra: Vec<KeyEntry> = shared
            .into_iter()
            .filter(|e| !have.contains(e.path.as_str()))
            .collect();
        entries.extend(extra);
        // The document loader reads `schedule:` and `mode:` from the envelope of every built-in document, whatever
        // its kind (YamlDocumentLoader's probe), so they are documented once, in the file-flow census, and merged
        // into every built-in kind that does not carry its own entries. A batch is the exception: it projects no
        // pipeline, so a schedule or a mode on it is parsed and then has no effect, and flagging them is right.
        if ft != Some("batch") {
            let have: std::collections::HashSet<String> = entries.iter().map(|e| e.path.clone()).collect();
            entries.extend(Census::parse(FILE_FLOW).unwrap_or_default().into_iter().filter(|e| {
                !have.contains(&e.path)
                    && matches!(e.segs.first(), Some(Seg::Key(k)) if PROBED_ENVELOPE_KEYS.contains(&k.as_str()))
            }));
        }
        Census { entries, strict: false }
    }

    /// The schedule library census (`schedules.yaml`, `*.schedules.yaml`): the library's own keys. A library is not
    /// a flow and takes none of the shared blocks.
    pub fn for_schedules() -> Census {
        Census { entries: Census::parse(SCHEDULES).unwrap_or_default(), strict: false }
    }

    /// The AI context census (`ai-context.yaml`, `*.ai-context.yaml`). Strict, as its loader is: an undocumented key
    /// keeps the version from being approved rather than being ignored.
    pub fn for_ai_context() -> Census {
        Census { entries: Census::parse(AI_CONTEXT).unwrap_or_default(), strict: true }
    }

    /// Resolve an authored path to a census entry, container, or unknown.
    pub fn resolve(&self, authored: &[AuthoredSeg]) -> Resolution<'_> {
        // Exact match (wildcards and list markers included).
        if let Some(e) = self.entries.iter().find(|e| segs_match(&e.segs, authored)) {
            return Resolution::Exact(e);
        }
        // A strict prefix of any documented path: this is a valid container.
        if self
            .entries
            .iter()
            .any(|e| e.segs.len() > authored.len() && segs_match(&e.segs[..authored.len()], authored))
        {
            return Resolution::Container;
        }
        // Anything below a free-form attribute is the author's own content.
        if (1..authored.len()).any(|depth| {
            self.entries
                .iter()
                .any(|e| e.free_form && segs_match(&e.segs, &authored[..depth]))
        }) {
            return Resolution::OpenDictMember;
        }
        // Parent is an open dictionary: entry == parent ++ [Wild].
        if !authored.is_empty() {
            let parent = &authored[..authored.len() - 1];
            let wants_wild = self.entries.iter().any(|e| {
                e.segs.len() == parent.len() + 1
                    && segs_match(&e.segs[..parent.len()], parent)
                    && e.segs[parent.len()] == Seg::Wild
            });
            if wants_wild {
                return Resolution::OpenDictMember;
            }
        }
        Resolution::Unknown
    }

    /// Child keys available one segment below `parent`, for completion.
    ///
    /// Returns fixed keys only (wildcards and list elements cannot be offered as
    /// concrete completions). Each child is returned with the deepest entry that
    /// documents it so the item can carry detail/documentation.
    pub fn children_of(&self, parent: &[AuthoredSeg]) -> Vec<ChildKey<'_>> {
        let depth = parent.len();
        let mut seen: BTreeMap<String, &KeyEntry> = BTreeMap::new();
        for e in &self.entries {
            if e.segs.len() <= depth {
                continue;
            }
            if !segs_match(&e.segs[..depth], parent) {
                continue;
            }
            if let Seg::Key(k) = &e.segs[depth] {
                // Prefer the entry whose path ends exactly at this child (the
                // child's own documentation) over a deeper descendant.
                let is_leaf_here = e.segs.len() == depth + 1;
                seen.entry(k.clone())
                    .and_modify(|cur| {
                        if is_leaf_here && cur.segs.len() != depth + 1 {
                            *cur = e;
                        }
                    })
                    .or_insert(e);
            }
        }
        seen.into_iter()
            .map(|(name, entry)| ChildKey { name, entry })
            .collect()
    }

    /// Every documented attribute whose immediate parent is `parent` and which
    /// carries a `default`, for the insert-defaults code action.
    pub fn defaults_at(&self, parent: &[AuthoredSeg]) -> Vec<&KeyEntry> {
        let depth = parent.len();
        self.entries
            .iter()
            .filter(|e| {
                e.segs.len() == depth + 1
                    && matches!(e.segs.last(), Some(Seg::Key(_)))
                    && segs_match(&e.segs[..depth], parent)
                    && e.default.is_some()
            })
            .collect()
    }

    /// Required attributes at the top level (segment depth 1), for diagnostics.
    pub fn required_top_level(&self) -> Vec<&KeyEntry> {
        self.entries
            .iter()
            .filter(|e| e.required && e.segs.len() == 1 && matches!(e.segs.first(), Some(Seg::Key(_))))
            .collect()
    }
}

/// A completion candidate: a child key plus the entry documenting it.
pub struct ChildKey<'a> {
    pub name: String,
    pub entry: &'a KeyEntry,
}

fn segs_match(census: &[Seg], authored: &[AuthoredSeg]) -> bool {
    census.len() == authored.len() && census.iter().zip(authored).all(|(c, a)| c.matches(a))
}

// --- Module census registry -------------------------------------------------
// SQLFlow's own document kinds are compiled in below. A module that adds flow kinds, or documents of its own,
// supplies a census file for each at run time: the language server reads them from the directories its client
// names, and the WebAssembly engine takes them through a registration call. A file names what it describes with a
// top-level `flowType` or `documentType`, beside the `keys` every census file carries.

/// What a module's census file describes: a flow kind, by its `flowType`, or another document, by its
/// `documentType`.
#[derive(Debug, Clone, PartialEq, Eq, PartialOrd, Ord, Hash)]
pub enum CensusKind {
    FlowType(String),
    DocumentType(String),
}

impl std::fmt::Display for CensusKind {
    fn fmt(&self, f: &mut std::fmt::Formatter<'_>) -> std::fmt::Result {
        match self {
            CensusKind::FlowType(t) => write!(f, "flowType '{t}'"),
            CensusKind::DocumentType(t) => write!(f, "documentType '{t}'"),
        }
    }
}

/// A census a module registered.
#[derive(Debug, Clone)]
pub struct ModuleCensus {
    pub kind: CensusKind,
    pub entries: Vec<KeyEntry>,
    /// True when the kind's loader refuses a document with an undocumented key.
    pub strict: bool,
    /// True when SQLFlow's shared blocks (connections, service principals, the invoke hooks) belong to the kind.
    pub shared: bool,
    /// True when the platform envelope every flow carries (name, description, batch, schedule, mode, lifecycle)
    /// belongs to the kind, documented as SQLFlow documents it for the file flow.
    pub envelope: bool,
}

/// The top-level keys of the platform envelope the host reads from every flow document, whatever its kind.
const ENVELOPE_KEYS: &[&str] = &["name", "description", "batch", "schedule", "mode", "lifecycle"];

/// The envelope keys the document loader reads for every built-in flow kind itself, rather than each kind's own
/// loader: whatever a kind's census says, they are never ignored on it.
const PROBED_ENVELOPE_KEYS: &[&str] = &["schedule", "mode"];

/// The flow kinds SQLFlow compiles in; a module cannot register a census for one of them.
pub const BUILT_IN_FLOW_TYPES: &[&str] =
    &["ing", "exp", "sp", "inv", "hc", "scm", "sch", "batch", "api", "cpy", "sftp", "cal", "trl", "lin", "rpt"];

/// The built-in kinds that are documents and never run as a flow: a lineage description and a report. Each is read by
/// a strict loader of its own, and takes none of what a running flow takes (the shared blocks, the probed envelope).
pub const NEVER_RUN_FLOW_TYPES: &[&str] = &["lin", "rpt"];

fn registry() -> &'static std::sync::RwLock<BTreeMap<CensusKind, ModuleCensus>> {
    static REGISTRY: std::sync::OnceLock<std::sync::RwLock<BTreeMap<CensusKind, ModuleCensus>>> = std::sync::OnceLock::new();
    REGISTRY.get_or_init(|| std::sync::RwLock::new(BTreeMap::new()))
}

/// Registers a module's census file, replacing any census registered earlier for the same kind, and returns
/// the kind it describes. A file is refused, with the reason, when it is not a census, names neither or both of
/// `flowType` and `documentType`, names one of SQLFlow's own flow kinds, or documents no key.
pub fn register(json: &str) -> Result<CensusKind, String> {
    #[derive(Deserialize)]
    struct ModuleFile {
        #[serde(default, rename = "flowType")]
        flow_type: Option<String>,
        #[serde(default, rename = "documentType")]
        document_type: Option<String>,
        #[serde(default)]
        keys: Vec<KeyEntry>,
        #[serde(default, rename = "strictKeys")]
        strict_keys: bool,
        #[serde(default, rename = "includeShared")]
        include_shared: bool,
        #[serde(default, rename = "includeEnvelope")]
        include_envelope: bool,
    }

    let file: ModuleFile = serde_json::from_str(json).map_err(|e| format!("not a census file: {e}"))?;
    let named = |value: Option<String>| value.map(|v| v.trim().to_string()).filter(|v| !v.is_empty());
    let kind = match (named(file.flow_type), named(file.document_type)) {
        (Some(flow_type), None) => {
            if BUILT_IN_FLOW_TYPES.contains(&flow_type.as_str()) {
                return Err(format!("flowType '{flow_type}' is one of SQLFlow's own flow kinds, whose census is built in"));
            }
            CensusKind::FlowType(flow_type)
        }
        (None, Some(document_type)) => CensusKind::DocumentType(document_type),
        (Some(_), Some(_)) => return Err("a census file names either a flowType or a documentType, not both".to_string()),
        (None, None) => return Err("a census file names the flowType or the documentType it describes".to_string()),
    };
    if file.keys.is_empty() {
        return Err(format!("the census for {kind} documents no key"));
    }

    let mut entries = file.keys;
    for entry in &mut entries {
        entry.segs = parse_path(&entry.path);
        if entry.segs.is_empty() {
            return Err(format!("the census for {kind} has an entry with an empty path"));
        }
    }

    let census = ModuleCensus {
        kind: kind.clone(),
        entries,
        strict: file.strict_keys,
        shared: file.include_shared,
        envelope: file.include_envelope,
    };
    registry()
        .write()
        .map_err(|_| "the census registry is unavailable".to_string())?
        .insert(kind.clone(), census);
    Ok(kind)
}

/// Removes the census registered for `kind`; true when there was one.
pub fn unregister(kind: &CensusKind) -> bool {
    registry().write().map(|mut r| r.remove(kind).is_some()).unwrap_or(false)
}

/// Every kind a module has registered a census for, in order.
pub fn registered_kinds() -> Vec<CensusKind> {
    registry().read().map(|r| r.keys().cloned().collect()).unwrap_or_default()
}

/// The flow kinds modules registered, beside SQLFlow's own.
pub fn registered_flow_types() -> Vec<String> {
    registered_kinds()
        .into_iter()
        .filter_map(|k| match k {
            CensusKind::FlowType(t) => Some(t),
            CensusKind::DocumentType(_) => None,
        })
        .collect()
}

/// The documents modules registered a census for, by their `documentType`.
pub fn registered_document_types() -> Vec<String> {
    registered_kinds()
        .into_iter()
        .filter_map(|k| match k {
            CensusKind::DocumentType(t) => Some(t),
            CensusKind::FlowType(_) => None,
        })
        .collect()
}

fn registered_census(kind: &CensusKind) -> Option<ModuleCensus> {
    registry().read().ok()?.get(kind).cloned()
}

/// The entry documenting a discriminator (`flowType`, `documentType`) a module's census leaves undocumented.
fn discriminator_entry(path: &str, kind: &CensusKind) -> KeyEntry {
    let value = match kind {
        CensusKind::FlowType(t) | CensusKind::DocumentType(t) => t.clone(),
    };
    KeyEntry {
        path: path.to_string(),
        ty: "string".to_string(),
        required: true,
        default: None,
        enum_values: Some(vec![value]),
        description: format!("The document kind: {kind}, as the module that reads it names it."),
        applies_when: None,
        defined_in: None,
        validation: None,
        free_form: false,
        segs: parse_path(path),
    }
}

// --- Embedded census files -------------------------------------------------
// Paths are relative to this source file: tools/sqlflow-lang/src/ -> repo root.
const FILE_FLOW: &str = include_str!("../../../docs/reference/flow/keys.json");
const ING: &str = include_str!("../../../docs/reference/flow/keys.ing.json");
const EXP: &str = include_str!("../../../docs/reference/flow/keys.exp.json");
const SP: &str = include_str!("../../../docs/reference/flow/keys.sp.json");
const INV: &str = include_str!("../../../docs/reference/flow/keys.inv.json");
const HC: &str = include_str!("../../../docs/reference/flow/keys.hc.json");
const SCM: &str = include_str!("../../../docs/reference/flow/keys.scm.json");
const SCH: &str = include_str!("../../../docs/reference/flow/keys.sch.json");
const BATCH: &str = include_str!("../../../docs/reference/flow/keys.batch.json");
const API: &str = include_str!("../../../docs/reference/flow/keys.api.json");
const CPY: &str = include_str!("../../../docs/reference/flow/keys.cpy.json");
const SFTP: &str = include_str!("../../../docs/reference/flow/keys.sftp.json");
const CAL: &str = include_str!("../../../docs/reference/flow/keys.cal.json");
const TRL: &str = include_str!("../../../docs/reference/flow/keys.trl.json");
const LIN: &str = include_str!("../../../docs/reference/flow/keys.lin.json");
const RPT: &str = include_str!("../../../docs/reference/flow/keys.rpt.json");
const SHARED: &str = include_str!("../../../docs/reference/flow/keys.shared.json");
const SUBSCRIBERS: &str = include_str!("../../../docs/reference/flow/keys.subscribers.json");
const SCHEDULES: &str = include_str!("../../../docs/reference/flow/keys.schedules.json");
const AI_CONTEXT: &str = include_str!("../../../docs/reference/flow/keys.ai-context.json");

#[cfg(test)]
mod tests {
    use super::*;

    fn ak(parts: &[&str]) -> Vec<AuthoredSeg> {
        parts.iter().map(|p| AuthoredSeg::Key(p.to_string())).collect()
    }

    #[test]
    fn parses_plain_list_and_dict_paths() {
        assert_eq!(parse_path("source.options.header"),
            vec![Seg::Key("source".into()), Seg::Key("options".into()), Seg::Key("header".into())]);
        assert_eq!(parse_path("transform.columns[].name"),
            vec![Seg::Key("transform".into()), Seg::Key("columns".into()), Seg::List, Seg::Key("name".into())]);
        assert_eq!(parse_path("source.options[\"fileDate.from\"]"),
            vec![Seg::Key("source".into()), Seg::Key("options".into()), Seg::Key("fileDate.from".into())]);
        assert_eq!(parse_path("connections.<name>.provider"),
            vec![Seg::Key("connections".into()), Seg::Wild, Seg::Key("provider".into())]);
    }

    #[test]
    fn file_flow_census_loads_and_resolves() {
        let c = Census::for_flow_type(None);
        assert!(c.entries.len() > 100, "file flow census should be large");
        // A known attribute resolves exactly.
        assert!(matches!(c.resolve(&ak(&["source", "type"])), Resolution::Exact(_) | Resolution::Container));
        // A container resolves as a container or exact.
        assert!(!matches!(c.resolve(&ak(&["transform"])), Resolution::Unknown));
        // An open-dict member (arbitrary connection name) is accepted.
        assert!(matches!(
            c.resolve(&ak(&["connections", "myConn", "provider"])),
            Resolution::Exact(_)
        ));
        // Gibberish at the root is unknown.
        assert!(matches!(c.resolve(&ak(&["totallyBogusRootKey"])), Resolution::Unknown));
    }

    #[test]
    fn exp_census_resolves_the_legacy_delivery_keys() {
        let c = Census::for_flow_type(Some("exp"));
        // A shape mismatch in keys.exp.json empties the census silently rather than failing the parse, so
        // assert it actually loaded before trusting anything it says about a key.
        assert!(c.entries.len() > 20, "exp census should load, got {}", c.entries.len());

        // The keys that carry a legacy export's byte format. Each was in the model but unreachable from YAML
        // until they were exposed, so the census is what tells the editor they are real.
        for path in [
            vec!["source", "withHint"],
            vec!["target", "valueFormat"],
            vec!["target", "zip"],
        ] {
            assert!(
                matches!(c.resolve(&ak(&path)), Resolution::Exact(_)),
                "exp census should document {}",
                path.join(".")
            );
        }

        // The BOM-bearing UTF-8 the legacy writer always emitted has to be an accepted enum value, or the
        // editor flags the one encoding a ported delivery actually needs.
        let Resolution::Exact(encoding) = c.resolve(&ak(&["target", "encoding"])) else {
            panic!("exp census should document target.encoding");
        };
        let values = encoding.enum_values.as_ref().expect("target.encoding is an enum");
        assert!(values.iter().any(|v| v == "utf8bom"), "target.encoding should accept utf8bom, got {values:?}");
    }

    #[test]
    fn subscriber_census_resolves_the_library_format() {
        let c = Census::for_subscribers();
        assert!(!c.entries.is_empty(), "subscriber census should load");
        // The root block, an open-dict member, the new notes key, and a list element all resolve.
        assert!(!matches!(c.resolve(&ak(&["subscribers"])), Resolution::Unknown));
        assert!(matches!(
            c.resolve(&ak(&["subscribers", "Dashboard_Salg", "type"])),
            Resolution::Exact(_)
        ));
        assert!(matches!(
            c.resolve(&ak(&["subscribers", "Dashboard_Salg", "notes"])),
            Resolution::Exact(_)
        ));
        assert!(matches!(
            c.resolve(&[
                AuthoredSeg::Key("subscribers".into()),
                AuthoredSeg::Key("Dashboard_Salg".into()),
                AuthoredSeg::Key("queries".into()),
                AuthoredSeg::List,
                AuthoredSeg::Key("sql".into())
            ]),
            Resolution::Exact(_)
        ));
        // A flow-only key is NOT known here: a library is not a pipeline.
        assert!(matches!(c.resolve(&ak(&["source"])), Resolution::Unknown));
    }

    #[test]
    fn flow_type_key_is_known_in_every_census() {
        // The discriminator lives only in keys.json but must resolve for all kinds.
        for ft in [Some("ing"), Some("exp"), Some("batch"), Some("hc"), Some("api"), Some("sch"), None] {
            let c = Census::for_flow_type(ft);
            assert!(
                matches!(c.resolve(&ak(&["flowType"])), Resolution::Exact(_)),
                "flowType should be known for flowType={ft:?}"
            );
        }
    }

    #[test]
    fn schedule_children_are_known_in_every_typed_census() {
        // The schedule block is envelope-level, documented once in keys.json, and valid on every kind.
        for ft in [Some("ing"), Some("scm"), Some("sch"), Some("cal"), Some("api")] {
            let c = Census::for_flow_type(ft);
            for leaf in ["name", "cron", "timezone"] {
                assert!(
                    matches!(c.resolve(&ak(&["schedule", leaf])), Resolution::Exact(_)),
                    "schedule.{leaf} should be known for flowType={ft:?}"
                );
            }
        }
    }

    #[test]
    fn schema_registration_census_resolves_its_attributes() {
        let c = Census::for_flow_type(Some("sch"));
        assert!(matches!(c.resolve(&ak(&["source", "database"])), Resolution::Exact(_)));
        assert!(matches!(
            c.resolve(&[
                AuthoredSeg::Key("objects".into()),
                AuthoredSeg::Key("includeSchemas".into()),
                AuthoredSeg::List,
            ]),
            Resolution::Exact(_)
        ));
        assert!(matches!(c.resolve(&ak(&["repository"])), Resolution::Unknown));
    }

    #[test]
    fn lineage_description_census_is_its_own_keys_and_strict() {
        let c = Census::for_flow_type(Some("lin"));
        assert!(c.strict, "a lineage description's loader refuses an unknown key, so its census is strict");
        for leaf in ["flowType", "name", "system", "unit", "evidence", "reads", "writes", "context"] {
            assert!(matches!(c.resolve(&ak(&[leaf])), Resolution::Exact(_)), "{leaf} should be known");
        }
        assert!(matches!(
            c.resolve(&[AuthoredSeg::Key("reads".into()), AuthoredSeg::List, AuthoredSeg::Key("fedBy".into())]),
            Resolution::Exact(_)
        ));
        // A column is named by the author, and its value is a source, a list of them, or a mapping.
        let column = [
            AuthoredSeg::Key("writes".into()),
            AuthoredSeg::List,
            AuthoredSeg::Key("columns".into()),
            AuthoredSeg::Key("order_id".into()),
        ];
        assert!(matches!(c.resolve(&column), Resolution::Exact(_)));
        let mut from = column.to_vec();
        from.push(AuthoredSeg::Key("from".into()));
        assert!(matches!(c.resolve(&from), Resolution::Exact(_)));
        // The short form of an evidence entry is a path on its own.
        assert!(matches!(c.resolve(&[AuthoredSeg::Key("evidence".into()), AuthoredSeg::List]), Resolution::Exact(_)));

        // Nothing a running flow takes is merged in: no envelope, no connections, no invoke hooks.
        for foreign in ["schedule", "mode", "connections", "servicePrincipals", "lifecycle"] {
            assert!(matches!(c.resolve(&ak(&[foreign])), Resolution::Unknown), "{foreign} should be unknown on lin");
        }
        assert!(BUILT_IN_FLOW_TYPES.contains(&"lin"));
    }

    #[test]
    fn report_census_is_its_own_keys_and_strict() {
        let c = Census::for_flow_type(Some("rpt"));
        assert!(c.strict, "a report's loader refuses an unknown key, so its census is strict");
        // A shape mismatch in keys.rpt.json empties the census silently, so assert it loaded before trusting it.
        assert!(c.entries.len() > 50, "the report census should load, got {}", c.entries.len());
        for leaf in [
            "flowType", "name", "title", "description", "batch", "connection", "database", "pool", "timeoutSeconds",
            "maxRows", "parameters", "queries",
        ] {
            assert!(matches!(c.resolve(&ak(&[leaf])), Resolution::Exact(_)), "{leaf} should be known");
        }

        // A parameter and a query are named by the author, so their keys resolve under any name.
        assert!(matches!(c.resolve(&ak(&["parameters", "source"])), Resolution::Exact(_)));
        for leaf in ["label", "description", "type", "default", "required", "choices", "choicesFrom"] {
            assert!(
                matches!(c.resolve(&ak(&["parameters", "days_back", leaf])), Resolution::Exact(_)),
                "parameters.<parameter>.{leaf} should be known"
            );
        }
        // A choice is a value on its own, or a mapping with a value and a label.
        let choice = [AuthoredSeg::Key("parameters".into()), AuthoredSeg::Key("source".into()), AuthoredSeg::Key("choices".into()), AuthoredSeg::List];
        assert!(matches!(c.resolve(&choice), Resolution::Exact(_)));
        for leaf in ["value", "label"] {
            let mut path = choice.to_vec();
            path.push(AuthoredSeg::Key(leaf.into()));
            assert!(matches!(c.resolve(&path), Resolution::Exact(_)), "choices[].{leaf} should be known");
        }
        for leaf in ["title", "description", "section", "connection", "database", "timeoutSeconds", "maxRows", "sql", "show", "columns"] {
            assert!(
                matches!(c.resolve(&ak(&["queries", "by-source", leaf])), Resolution::Exact(_)),
                "queries.<query>.{leaf} should be known"
            );
        }

        // A view is one mapping under show, or an entry of a list under it; a view key resolves in both forms.
        let show = [AuthoredSeg::Key("queries".into()), AuthoredSeg::Key("by-source".into()), AuthoredSeg::Key("show".into())];
        let mut listed = show.to_vec();
        listed.push(AuthoredSeg::List);
        assert!(matches!(c.resolve(&listed), Resolution::Exact(_)), "the short form of a listed view is a type on its own");
        for leaf in ["type", "title", "description", "width", "by", "values", "series", "across", "stacked", "top", "selects"] {
            for form in [&show[..], &listed[..]] {
                let mut path = form.to_vec();
                path.push(AuthoredSeg::Key(leaf.into()));
                assert!(matches!(c.resolve(&path), Resolution::Exact(_)), "the view key {leaf} should be known in both forms");
            }
        }
        // The short form of show cannot be a matrix, which needs a mapping; the mapping's type can.
        let Resolution::Exact(short) = c.resolve(&show) else {
            panic!("queries.<query>.show should be a documented attribute");
        };
        let short = short.enum_values.as_ref().expect("show lists the view types its short form takes");
        assert!(short.iter().any(|v| v == "none") && !short.iter().any(|v| v == "matrix"), "{short:?}");
        let mut view_type = show.to_vec();
        view_type.push(AuthoredSeg::Key("type".into()));
        let Resolution::Exact(view_type) = c.resolve(&view_type) else {
            panic!("queries.<query>.show.type should be a documented attribute");
        };
        assert!(view_type.enum_values.as_ref().is_some_and(|v| v.iter().any(|t| t == "matrix")));

        // A column is named by the author, and its value is a format or a mapping.
        let column = ak(&["queries", "by-source", "columns", "Staged"]);
        assert!(matches!(c.resolve(&column), Resolution::Exact(_)));
        for leaf in ["label", "format", "decimals", "unit"] {
            let mut path = column.clone();
            path.push(AuthoredSeg::Key(leaf.into()));
            assert!(matches!(c.resolve(&path), Resolution::Exact(_)), "columns.<column>.{leaf} should be known");
        }

        // A key no part of a report takes is unknown under a free name too.
        assert!(matches!(c.resolve(&ak(&["parameters", "source", "values"])), Resolution::Unknown));
        assert!(matches!(c.resolve(&ak(&["queries", "by-source", "query"])), Resolution::Unknown));
        assert!(matches!(c.resolve(&ak(&["queries", "by-source", "columns", "Staged", "width"])), Resolution::Unknown));

        // Nothing a running flow takes is merged in: no envelope, no connections, no invoke hooks.
        for foreign in ["schedule", "mode", "connections", "servicePrincipals", "lifecycle", "preInvoke"] {
            assert!(matches!(c.resolve(&ak(&[foreign])), Resolution::Unknown), "{foreign} should be unknown on rpt");
        }
        // What a report must have, and nothing conditional: a key needed only beside another is not required alone.
        let mut required: Vec<&str> = c.required_top_level().iter().map(|e| e.path.as_str()).collect();
        required.sort_unstable();
        assert_eq!(required, ["connection", "name", "queries"]);
        assert!(BUILT_IN_FLOW_TYPES.contains(&"rpt"));
        assert!(NEVER_RUN_FLOW_TYPES.iter().all(|t| BUILT_IN_FLOW_TYPES.contains(t)));
    }

    #[test]
    fn acquisition_census_resolves_its_attributes() {
        let c = Census::for_flow_type(Some("api"));
        // A scalar leaf, a nested leaf, a list attribute, and an open-dict member.
        assert!(matches!(c.resolve(&ak(&["landing", "pathTemplate"])), Resolution::Exact(_)));
        assert!(matches!(c.resolve(&ak(&["source", "auth", "token", "tokenPath"])), Resolution::Exact(_)));
        assert!(matches!(
            c.resolve(&[
                AuthoredSeg::Key("source".into()),
                AuthoredSeg::Key("iterate".into()),
                AuthoredSeg::List,
                AuthoredSeg::Key("granularity".into())
            ]),
            Resolution::Exact(_)
        ));
        // params.<name> is an open-dict wildcard entry: any declared parameter name resolves to it (never Unknown).
        assert!(!matches!(
            c.resolve(&ak(&["params", "anyDeclaredName"])),
            Resolution::Unknown
        ));
        // The pagination strategy carries its enum for value validation.
        if let Resolution::Exact(entry) = c.resolve(&ak(&["source", "pagination", "strategy"])) {
            let values = entry.enum_values.as_ref().expect("strategy declares enum values");
            assert!(values.iter().any(|v| v == "link_header"));
        } else {
            panic!("source.pagination.strategy should be a documented attribute");
        }
        // The landing-time data-protection rules are census-known list attributes.
        assert!(matches!(
            c.resolve(&[
                AuthoredSeg::Key("landing".into()),
                AuthoredSeg::Key("protect".into()),
                AuthoredSeg::List,
                AuthoredSeg::Key("path".into())
            ]),
            Resolution::Exact(_)
        ));
        if let Resolution::Exact(entry) = c.resolve(&[
            AuthoredSeg::Key("landing".into()),
            AuthoredSeg::Key("protect".into()),
            AuthoredSeg::List,
            AuthoredSeg::Key("action".into()),
        ]) {
            let values = entry.enum_values.as_ref().expect("protect action declares enum values");
            assert!(values.iter().any(|v| v == "hmac"));
        } else {
            panic!("landing.protect[].action should be a documented attribute");
        }
    }

    #[test]
    fn ingestion_census_has_list_attributes() {
        let c = Census::for_flow_type(Some("ing"));
        assert!(matches!(
            c.resolve(&[AuthoredSeg::Key("assertions".into()), AuthoredSeg::List, AuthoredSeg::Key("name".into())]),
            Resolution::Exact(_)
        ));
    }

    #[test]
    fn copy_census_resolves_its_attributes() {
        let c = Census::for_flow_type(Some("cpy"));
        assert!(matches!(c.resolve(&ak(&["source", "location"])), Resolution::Exact(_)));
        assert!(matches!(c.resolve(&ak(&["target", "location"])), Resolution::Exact(_)));
        assert!(matches!(c.resolve(&ak(&["options", "zipName"])), Resolution::Exact(_)));
        assert!(matches!(c.resolve(&ak(&["source", "accountKeyRef"])), Resolution::Exact(_)));
        if let Resolution::Exact(entry) = c.resolve(&ak(&["operation"])) {
            let values = entry.enum_values.as_ref().expect("operation declares enum values");
            assert!(values.iter().any(|v| v == "zip"));
        } else {
            panic!("operation should be a documented attribute");
        }
        assert!(matches!(c.resolve(&ak(&["bogusRootKey"])), Resolution::Unknown));
    }

    #[test]
    fn sftp_census_resolves_its_attributes() {
        let c = Census::for_flow_type(Some("sftp"));
        assert!(matches!(c.resolve(&ak(&["server", "host"])), Resolution::Exact(_)));
        assert!(matches!(c.resolve(&ak(&["server", "passwordRef"])), Resolution::Exact(_)));
        assert!(matches!(c.resolve(&ak(&["local"])), Resolution::Exact(_)));
        assert!(matches!(c.resolve(&ak(&["remotePath"])), Resolution::Exact(_)));
        if let Resolution::Exact(entry) = c.resolve(&ak(&["direction"])) {
            let values = entry.enum_values.as_ref().expect("direction declares enum values");
            assert!(values.iter().any(|v| v == "upload"));
        } else {
            panic!("direction should be a documented attribute");
        }
    }

    #[test]
    fn copy_and_sftp_census_resolve_items_list_keys() {
        // The multi-copy/multi-transfer items list and its per-step leaves resolve through the `[]` marker.
        let cpy = Census::for_flow_type(Some("cpy"));
        assert!(matches!(
            cpy.resolve(&[AuthoredSeg::Key("items".into()), AuthoredSeg::List, AuthoredSeg::Key("source".into()), AuthoredSeg::Key("location".into())]),
            Resolution::Exact(_)
        ));
        assert!(matches!(
            cpy.resolve(&[AuthoredSeg::Key("items".into()), AuthoredSeg::List, AuthoredSeg::Key("target".into()), AuthoredSeg::Key("location".into())]),
            Resolution::Exact(_)
        ));

        let sftp = Census::for_flow_type(Some("sftp"));
        assert!(matches!(
            sftp.resolve(&[AuthoredSeg::Key("items".into()), AuthoredSeg::List, AuthoredSeg::Key("local".into())]),
            Resolution::Exact(_)
        ));
        assert!(matches!(
            sftp.resolve(&[AuthoredSeg::Key("items".into()), AuthoredSeg::List, AuthoredSeg::Key("remotePath".into())]),
            Resolution::Exact(_)
        ));
    }

    #[test]
    fn copy_and_sftp_census_resolve_declared_output_keys() {
        // cpy and sftp share the root-level output/outputs declaration used to build lineage.
        for kind in ["cpy", "sftp"] {
            let c = Census::for_flow_type(Some(kind));
            assert!(matches!(c.resolve(&ak(&["output", "location"])), Resolution::Exact(_)));
            assert!(matches!(c.resolve(&ak(&["output", "srcFile"])), Resolution::Exact(_)));
            assert!(matches!(c.resolve(&ak(&["output", "srcPathMask"])), Resolution::Exact(_)));
            assert!(matches!(
                c.resolve(&[AuthoredSeg::Key("outputs".into()), AuthoredSeg::List, AuthoredSeg::Key("location".into())]),
                Resolution::Exact(_)
            ));
            assert!(matches!(
                c.resolve(&[AuthoredSeg::Key("outputs".into()), AuthoredSeg::List, AuthoredSeg::Key("srcPathMask".into())]),
                Resolution::Exact(_)
            ));
        }
    }

    #[test]
    fn invoke_census_resolves_output_and_outputs_keys() {
        let c = Census::for_flow_type(Some("inv"));
        // The singular output block and its documented leaves resolve exactly.
        assert!(matches!(c.resolve(&ak(&["invoke", "output"])), Resolution::Exact(_) | Resolution::Container));
        assert!(matches!(c.resolve(&ak(&["invoke", "output", "location"])), Resolution::Exact(_)));
        assert!(matches!(c.resolve(&ak(&["invoke", "output", "srcFile"])), Resolution::Exact(_)));
        assert!(matches!(c.resolve(&ak(&["invoke", "output", "srcPathMask"])), Resolution::Exact(_)));
        // The plural outputs list element resolves through the `[]` marker.
        assert!(matches!(
            c.resolve(&[AuthoredSeg::Key("invoke".into()), AuthoredSeg::Key("outputs".into()), AuthoredSeg::List, AuthoredSeg::Key("location".into())]),
            Resolution::Exact(_)
        ));
        // An undocumented child of the fixed-shape output block is still flagged.
        assert!(matches!(c.resolve(&ak(&["invoke", "output", "bogusKey"])), Resolution::Unknown));
    }

    #[test]
    fn ing_census_resolves_the_temporal_versioning_block() {
        // versioning.temporal is what drives editor completion and hover for system-versioned history; the
        // legacy temporalHistory shorthand must keep resolving alongside it, since ported flows carry it.
        let c = Census::for_flow_type(Some("ing"));
        assert!(matches!(c.resolve(&ak(&["versioning", "temporalHistory"])), Resolution::Exact(_)));
        assert!(matches!(c.resolve(&ak(&["versioning", "temporal"])), Resolution::Exact(_) | Resolution::Container));
        for leaf in [
            "enabled",
            "historySchema",
            "historyTable",
            "validFromColumn",
            "validToColumn",
            "hiddenPeriodColumns",
            "periodPrecision",
            "retentionDays",
        ] {
            assert!(
                matches!(c.resolve(&ak(&["versioning", "temporal", leaf])), Resolution::Exact(_)),
                "versioning.temporal.{leaf} should be a documented attribute"
            );
        }

        // A boolean leaf offers true/false in value position, and an undocumented child is still flagged.
        if let Resolution::Exact(entry) = c.resolve(&ak(&["versioning", "temporal", "enabled"])) {
            assert!(entry.ty.to_lowercase().starts_with("bool"));
        } else {
            panic!("versioning.temporal.enabled should be a documented attribute");
        }
        assert!(matches!(c.resolve(&ak(&["versioning", "temporal", "bogusKey"])), Resolution::Unknown));
    }

    #[test]
    fn shared_invoke_hook_resolves_output_keys() {
        // Inline invokes: hooks (ing/exp/sp) accept output/outputs via the shared census.
        let c = Census::for_flow_type(Some("ing"));
        assert!(matches!(
            c.resolve(&[AuthoredSeg::Key("invokes".into()), AuthoredSeg::Key("pull".into()), AuthoredSeg::Key("output".into()), AuthoredSeg::Key("location".into())]),
            Resolution::Exact(_)
        ));
        assert!(matches!(
            c.resolve(&[AuthoredSeg::Key("invokes".into()), AuthoredSeg::Key("pull".into()), AuthoredSeg::Key("outputs".into()), AuthoredSeg::List, AuthoredSeg::Key("srcFile".into())]),
            Resolution::Exact(_)
        ));
    }
}
