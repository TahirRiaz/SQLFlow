//! Parsing a `.flow.yaml` document into a position-indexed model.
//!
//! We read it with [`crate::yaml`] (which keeps each node's place in the text and reads anchors and aliases as the
//! loaders do), detect the document's `flowType`, and flatten the tree into a list of [`Located`] nodes: every mapping
//! key and list element with its authored census path and its source range. Hover, diagnostics, and symbols all read
//! from this index; only completion (which must work on half-typed, unparseable lines) falls back to the text heuristics
//! in `context.rs`.
//!
//! A node an alias (`*name`) brings in is indexed where the alias stands, so its keys are checked under the path the
//! loader reads them at, and a finding about one of them is shown on the alias ([`Located::aliased`]).
//!
//! A document that does not parse is still indexed up to the line its syntax
//! error is on: the text before that line is parsed on its own, so the keys
//! above a half-typed line keep their checks and colours while it is typed.

use crate::census::AuthoredSeg;
use crate::text::{LineIndex, Position, Range};
use crate::yaml::{self, YamlError, YamlKey, YamlNode, YamlValue, ALIASED_NODES_ALLOWED};

/// One step of the concrete path to a node: a key, or an element of a list by its position (from 0).
#[derive(Debug, Clone, PartialEq, Eq, Hash)]
pub enum Step {
    Key(String),
    Index(usize),
}

/// The kind of value sitting under a key (or the kind of a list element).
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum NodeKind {
    Scalar,
    Mapping,
    Sequence,
}

/// One located node: a mapping key or a list element, with its path and ranges.
#[derive(Debug, Clone)]
pub struct Located {
    /// Authored census path to this node.
    pub path: Vec<AuthoredSeg>,
    /// The concrete path to this node: the same keys as `path`, and each list element by its position, so a finding
    /// that names `partitions[1].name` finds the second partition's name and not the first's.
    pub steps: Vec<Step>,
    /// Range of the key token, when this node is a mapping entry.
    pub key_range: Option<Range>,
    /// Range of the value (for a mapping entry) or of the element (for a list).
    pub value_range: Range,
    /// The scalar text of the value/element, when it is a scalar.
    pub value: Option<String>,
    /// The kind of the value/element.
    pub value_kind: NodeKind,
    /// Brought in by an alias (`*name`): a copy of what its anchor marks, whose key and value ranges are the alias's,
    /// since that is where it stands in the document, while its text is written at the anchor. Checked where it stands;
    /// the text's own colours, outline and hover are the anchor's.
    pub aliased: bool,
}

/// A parse failure with a location, surfaced as a diagnostic.
#[derive(Debug, Clone)]
pub struct ParseError {
    pub message: String,
    pub range: Range,
}

/// Which SQLFlow document kind a file is. A flow document is discriminated by its `flowType` (absent means
/// the file flow), but a subscriber library has no `flowType` at all: it is a library of consumers, not a
/// pipeline. Without this distinction a `subscribers.yaml` would be analysed against the file-flow census and
/// every one of its keys reported as unknown.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum DocumentKind {
    /// A flow document: `flowType` selects the census, `None` meaning the file flow.
    Flow,
    /// A subscriber library: `subscribers.yaml` or `*.subscribers.yaml`, detected by its root key.
    Subscribers,
    /// A schedule library: `schedules.yaml` or `*.schedules.yaml`, detected by its root `schedules:` key. It defines
    /// named schedules that flows join, and is analysed against its own census rather than the file flow's.
    Schedules,
    /// An AI context file: `ai-context.yaml` or `*.ai-context.yaml`, detected by its root `aiContext:` key, which also
    /// names the context. It proposes what an AI assistant may use, and is analysed against its own strict census.
    AiContext,
    /// A document that is not a flow, named by its root `documentType`: a module's own document kind, analysed
    /// against the census the module registered for it, and left unchecked when none is registered.
    Document,
}

/// A fully analysed flow document.
pub struct FlowDocument {
    pub source: String,
    pub line_index: LineIndex,
    pub kind: DocumentKind,
    pub flow_type: Option<String>,
    /// The root `documentType` of a document that is not a flow; None for a flow or a subscriber library.
    pub document_type: Option<String>,
    /// Every key and list element, in document order. When the document does not parse, only those of the lines
    /// before its syntax error (see [`FlowDocument::is_complete`]).
    pub locations: Vec<Located>,
    pub parse_error: Option<ParseError>,
    /// The first key written twice in one block, when the document has one. YAML keeps only one of the two values, so
    /// the other is lost without a word; the index above holds only the one that is kept.
    pub repeated_key: Option<RepeatedKey>,
}

/// A key written twice in the same block.
#[derive(Debug, Clone)]
pub struct RepeatedKey {
    pub key: String,
    /// The second time it is written.
    pub range: Range,
    /// The first time it is written.
    pub first: Range,
}

/// What a document is, read from its root keys: its kind, its `flowType` and its `documentType`.
struct Discriminators {
    kind: DocumentKind,
    flow_type: Option<String>,
    document_type: Option<String>,
}

impl Discriminators {
    /// The discriminators of a document whose root scalar keys `scalar` reads and whose root keys `has` tells.
    fn read(scalar: impl Fn(&str) -> Option<String>, has: impl Fn(&str) -> bool) -> Self {
        let non_empty = |key: &str| scalar(key).map(|v| v.trim().to_string()).filter(|v| !v.is_empty());
        // The document loader matches a built-in kind whatever its letter case, so `ING` is read as `ing` here too,
        // and every check that names a kind sees the one spelling.
        let flow_type = non_empty("flowType").map(|ft| {
            crate::census::BUILT_IN_FLOW_TYPES
                .iter()
                .find(|t| t.eq_ignore_ascii_case(&ft))
                .map_or(ft, |t| (*t).to_string())
        });
        let mut kind = DocumentKind::Flow;
        let mut document_type = None;
        // The root `subscribers:` key is the discriminator, not the file name: the engine analyses buffers whose name
        // it may not know, and a library is a library wherever it is saved. A document carrying a flowType stays a
        // flow even if something is called `subscribers`, so a flow with a genuine `subscribers` attribute could never
        // be misread as a library.
        if flow_type.is_none() && has("subscribers") {
            kind = DocumentKind::Subscribers;
        }
        // A schedule library is recognised the same way, by its root `schedules:` key: a flow's own schedule is the
        // singular `schedule:`, so a flow is never misread as a library.
        if flow_type.is_none() && has("schedules") {
            kind = DocumentKind::Schedules;
        }
        // An AI context file is recognised by its root `aiContext:` key, which no flow takes.
        if flow_type.is_none() && has("aiContext") {
            kind = DocumentKind::AiContext;
        }
        // A root `documentType` names a document that is not a flow; a flowType still wins, so a flow is never
        // analysed as anything else.
        if flow_type.is_none() {
            if let Some(dt) = non_empty("documentType") {
                document_type = Some(dt);
                kind = DocumentKind::Document;
            }
        }
        Discriminators { kind, flow_type, document_type }
    }

    /// The discriminators of a parsed root mapping.
    fn of_node(node: &YamlNode) -> Self {
        Self::read(
            |key| node.get(key).and_then(YamlNode::as_scalar).map(str::to_string),
            |key| node.get(key).is_some(),
        )
    }

    /// The discriminators of a document that does not parse, read from its text: a root key is a line that starts
    /// with it at the first column, as the extension recognises a document, so a syntax error anywhere in the file
    /// does not change what the file is analysed as.
    fn of_text(source: &str) -> Self {
        let keys = root_keys_of_text(source);
        Self::read(
            |key| keys.iter().find(|(k, _)| k == key).map(|(_, v)| v.clone()),
            |key| keys.iter().any(|(k, _)| k == key),
        )
    }
}

/// Each `key: value` written at the first column of a line, the value without its quotes or trailing comment. Comments,
/// list items, document markers and indented lines are not root keys.
fn root_keys_of_text(source: &str) -> Vec<(String, String)> {
    let mut keys = Vec::new();
    for line in source.lines() {
        let line = line.trim_end_matches('\r');
        let Some(first) = line.chars().next() else {
            continue;
        };
        if first.is_whitespace() || matches!(first, '#' | '-' | '.' | '[' | '{' | '\'' | '"' | '%') {
            continue;
        }
        let Some(colon) = line.find(':') else {
            continue;
        };
        let after = &line[colon + 1..];
        // `key:` must be followed by nothing or a space, as YAML reads a mapping key; `http://x` is not one.
        if !(after.is_empty() || after.starts_with(' ') || after.starts_with('\t')) {
            continue;
        }
        let key = line[..colon].trim_end().to_string();
        let mut value = after.trim();
        if let Some(comment) = value.find(" #") {
            value = value[..comment].trim_end();
        }
        if value.starts_with('#') {
            value = "";
        }
        let unquoted = value
            .strip_prefix('"')
            .and_then(|v| v.strip_suffix('"'))
            .or_else(|| value.strip_prefix('\'').and_then(|v| v.strip_suffix('\'')))
            .unwrap_or(value);
        keys.push((key, unquoted.to_string()));
    }
    keys
}

impl FlowDocument {
    pub fn parse(source: &str) -> FlowDocument {
        let line_index = LineIndex::new(source);

        // One read gives the tree and the first key written twice, and the index takes the tree's text without a copy.
        let (discriminators, locations, parse_error, repeated_key) = match yaml::parse(line_index.chars()) {
            Ok(parsed) => {
                let discriminators = Discriminators::of_node(&parsed.root);
                let repeated = parsed.repeated.map(|r| RepeatedKey {
                    range: key_range(&r.key, &line_index),
                    first: key_range(&r.first, &line_index),
                    key: r.key.text,
                });
                (discriminators, index(parsed.root, &line_index), None, repeated)
            }
            Err(err) => {
                let error = load_error(&err, &line_index);
                let above = lines_before(&line_index, error.range.start.line);
                (Discriminators::of_text(source), above, Some(error), None)
            }
        };

        FlowDocument {
            source: source.to_string(),
            line_index,
            kind: discriminators.kind,
            flow_type: discriminators.flow_type,
            document_type: discriminators.document_type,
            locations,
            parse_error,
            repeated_key,
        }
    }

    /// Whether the whole document parsed. When it did not, `locations` index only the lines before the syntax error,
    /// so a check that needs the whole document (a key missing from it, say) cannot be made.
    pub fn is_complete(&self) -> bool {
        self.parse_error.is_none()
    }

    /// Where a finding about the document as a whole is shown: on its `flowType` or `documentType` key, which decide
    /// what it must hold, else on its first key, else on its first line with any text.
    pub fn document_range(&self) -> Range {
        let root = |name: &str| {
            self.locations
                .iter()
                .find(|l| l.path.len() == 1 && l.path[0] == AuthoredSeg::Key(name.to_string()))
                .and_then(|l| l.key_range)
        };
        if let Some(range) = root("flowType").or_else(|| root("documentType")) {
            return range;
        }
        if let Some(range) = self.locations.iter().find_map(|l| l.key_range) {
            return range;
        }
        let line = self.line_index.nearest_content_line(0).unwrap_or(0);
        self.line_index.content_range(line)
    }

    /// The located node whose key or value range contains `offset`, if any.
    /// A containing key wins over a containing value so hover shows the key doc.
    /// A node an alias brings in is not written at its range: the alias under the offset is the value of the key it is
    /// written under.
    pub fn locate(&self, char_offset: usize) -> Option<&Located> {
        let mut best: Option<&Located> = None;
        for loc in self.locations.iter().filter(|loc| !loc.aliased) {
            if let Some(kr) = loc.key_range {
                if contains(kr, char_offset, &self.line_index) {
                    return Some(loc);
                }
            }
            if contains(loc.value_range, char_offset, &self.line_index) {
                // Prefer the deepest (most specific) containing value.
                best = Some(match best {
                    Some(prev) if prev.path.len() >= loc.path.len() => prev,
                    _ => loc,
                });
            }
        }
        best
    }
}

fn contains(range: Range, offset: usize, idx: &LineIndex) -> bool {
    let start = idx.offset_of(range.start);
    let end = idx.offset_of(range.end);
    offset >= start && offset < end.max(start + 1)
}

/// The range `[start, end)` of the text, within it.
fn char_range(start: usize, end: usize, idx: &LineIndex) -> Range {
    idx.range_of(start.min(idx.char_len()), end.min(idx.char_len()))
}

fn key_range(key: &YamlKey, idx: &LineIndex) -> Range {
    char_range(key.start, key.end, idx)
}

/// The index of a document's tree: a `Located` per key and per list element, in document order. The tree is taken, so
/// each value's text moves into the index rather than being copied, and the path to the node being walked is one stack,
/// pushed and popped as the walk goes down and back, which each `Located` copies once.
fn index(root: YamlNode, idx: &LineIndex) -> Vec<Located> {
    let mut walk = Walk { idx, path: Vec::new(), steps: Vec::new(), out: Vec::new() };
    if let YamlValue::Mapping(entries) = root.value {
        walk.mapping(entries);
    }
    walk.out
}

struct Walk<'a> {
    idx: &'a LineIndex,
    /// The census path of the node being walked.
    path: Vec<AuthoredSeg>,
    /// Its concrete path.
    steps: Vec<Step>,
    out: Vec<Located>,
}

impl Walk<'_> {
    fn located(&mut self, key_range: Option<Range>, value: YamlNode, aliased: bool) -> Option<YamlValue> {
        let value_range = char_range(value.start, value.end, self.idx);
        let (text, kind, inner) = match value.value {
            YamlValue::Scalar(text) => (Some(text), NodeKind::Scalar, None),
            inner @ YamlValue::Mapping(_) => (None, NodeKind::Mapping, Some(inner)),
            inner @ YamlValue::Sequence(_) => (None, NodeKind::Sequence, Some(inner)),
        };
        self.out.push(Located {
            path: self.path.clone(),
            steps: self.steps.clone(),
            key_range,
            value_range,
            value: text,
            value_kind: kind,
            aliased,
        });
        inner
    }

    /// The entries of a block of keys, each with what it holds.
    fn mapping(&mut self, entries: Vec<(YamlKey, YamlNode)>) {
        for (key, value) in entries {
            let range = key_range(&key, self.idx);
            self.path.push(AuthoredSeg::Key(key.text.clone()));
            self.steps.push(Step::Key(key.text));
            if let Some(inner) = self.located(Some(range), value, key.aliased) {
                self.inner(inner);
            }
            self.path.pop();
            self.steps.pop();
        }
    }

    /// The elements of a list: a scalar is indexed itself, a block of keys or a list by what it holds.
    fn sequence(&mut self, items: Vec<YamlNode>) {
        self.path.push(AuthoredSeg::List);
        for (position, element) in items.into_iter().enumerate() {
            self.steps.push(Step::Index(position));
            match element.value {
                YamlValue::Scalar(_) => {
                    let aliased = element.aliased;
                    self.located(None, element, aliased);
                }
                inner => self.inner(inner),
            }
            self.steps.pop();
        }
        self.path.pop();
    }

    fn inner(&mut self, inner: YamlValue) {
        match inner {
            YamlValue::Mapping(entries) => self.mapping(entries),
            YamlValue::Sequence(items) => self.sequence(items),
            YamlValue::Scalar(_) => {}
        }
    }
}

/// The keys and elements of the lines before `line`, read from that part of the text alone: the index of a document
/// whose syntax error is on `line`. Empty when the error is on the first line, or when the text before it does not
/// parse on its own either (a quoted value or a bracket left open above the error).
fn lines_before(idx: &LineIndex, line: u32) -> Vec<Located> {
    if line == 0 {
        return Vec::new();
    }
    let cut = idx.offset_of(Position { line, character: 0 });
    // The part is a prefix of the document, so its character offsets are the document's and `idx` maps them.
    yaml::parse(&idx.chars()[..cut]).map(|parsed| index(parsed.root, idx)).unwrap_or_default()
}

/// Map a load error to a positioned diagnostic: the whole line the parser stopped on, so a syntax error in a long file
/// is seen at a glance, and the parser's own words without the position it prefixes them with, which the editor shows
/// already.
fn load_error(err: &YamlError, idx: &LineIndex) -> ParseError {
    let words = match err {
        YamlError::Syntax { words, .. } => words.clone(),
        YamlError::TopLevelNotMapping { .. } => "the document must be a set of keys (key: value) at its top level".to_string(),
        YamlError::KeyNotScalar { .. } => "a key must be a single value, not a list or a block of keys".to_string(),
        YamlError::Tag { .. } => "a tag (!name) is not read here".to_string(),
        YamlError::AliasInsideItsAnchor { .. } => {
            "this alias (*name) is inside the block its anchor (&name) marks, so the block would hold itself".to_string()
        }
        YamlError::TooManyAliasedNodes { .. } => format!(
            "the aliases (*name) up to here repeat more than {ALIASED_NODES_ALLOWED} values; an alias of a block that \
             holds aliases repeats all of them, so write a block out rather than alias it"
        ),
    };
    let line = idx.nearest_content_line(idx.position_of(err.at()).line as usize).unwrap_or(0);
    ParseError {
        message: format!("invalid YAML: {words}{}", syntax_hint(&words)),
        range: idx.content_range(line),
    }
}

/// What usually causes the parser's most common complaints, which name the parser's state rather than the mistake.
fn syntax_hint(words: &str) -> &'static str {
    if words.contains("did not find expected key") || words.contains("mapping values are not allowed") {
        ". Check this line's indentation against the key it belongs under, and that each key has one colon followed by a space"
    } else if words.contains("found character that cannot start any token") {
        ". A tab cannot indent YAML, and a value starting with @ or ` must be quoted"
    } else if words.contains("did not find expected ',' or ']'") || words.contains("did not find expected ',' or '}'") {
        ". A list or block written inline in [ ] or { } is not closed, or a value in it needs quotes"
    } else if words.contains("quoted scalar") {
        ". A quoted value is not closed on this line, or its closing quote is missing further down"
    } else {
        ""
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn detects_flow_type_and_indexes_keys() {
        let src = "flowType: ing\nname: demo\nsource:\n  type: mssql\n";
        let doc = FlowDocument::parse(src);
        assert_eq!(doc.flow_type.as_deref(), Some("ing"));
        assert!(doc.parse_error.is_none());
        // source.type must be indexed as a nested key.
        let has_source_type = doc.locations.iter().any(|l| {
            l.path == vec![AuthoredSeg::Key("source".into()), AuthoredSeg::Key("type".into())]
        });
        assert!(has_source_type, "expected source.type in the index");
    }

    #[test]
    fn file_flow_has_no_flow_type() {
        let doc = FlowDocument::parse("name: demo\nsource:\n  type: csv\n");
        assert_eq!(doc.flow_type, None);
        assert_eq!(doc.document_type, None);
        assert_eq!(doc.kind, DocumentKind::Flow);
    }

    #[test]
    fn a_document_type_names_a_document_that_is_not_a_flow() {
        let doc = FlowDocument::parse("documentType: glossary\nname: terms\n");
        assert_eq!(doc.kind, DocumentKind::Document);
        assert_eq!(doc.document_type.as_deref(), Some("glossary"));

        // A flowType wins over a documentType, so a flow is never read as anything else.
        let flow = FlowDocument::parse("flowType: ing\ndocumentType: glossary\n");
        assert_eq!(flow.kind, DocumentKind::Flow);
        assert_eq!(flow.document_type, None);
    }

    #[test]
    fn reports_parse_error() {
        let doc = FlowDocument::parse("name: demo\n  bad: : :\n:\n");
        assert!(doc.parse_error.is_some());
    }

    #[test]
    fn an_aliased_block_is_indexed_where_its_alias_stands() {
        let src = "flowType: lin\nwrites:\n  - name: curated.orders\n    columns:\n      amount_eur:\n        from: &amount\n          - src.amount\n          - fx.rate\n      amount_usd:\n        from: *amount\n";
        let doc = FlowDocument::parse(src);
        assert!(doc.parse_error.is_none(), "{:?}", doc.parse_error);
        let alias = doc.line_index.range_of(src.find("*amount").unwrap(), src.find("*amount").unwrap() + 7);
        let at = |steps: &[Step]| doc.locations.iter().find(|l| l.steps == steps).expect("indexed");
        let key = |k: &str| Step::Key(k.to_string());
        let column = |name: &str| vec![key("writes"), Step::Index(0), key("columns"), key(name), key("from")];

        let anchored = at(&[column("amount_eur"), vec![Step::Index(0)]].concat());
        assert!(!anchored.aliased);
        assert_eq!(anchored.value.as_deref(), Some("src.amount"));
        assert_eq!(anchored.value_range.start.line, 6, "written at the anchor");

        let holding = at(&column("amount_usd"));
        assert!(!holding.aliased, "the key is written where it is");
        assert_eq!(holding.value_range, alias);
        for position in 0..2 {
            let copied = at(&[column("amount_usd"), vec![Step::Index(position)]].concat());
            assert!(copied.aliased);
            assert_eq!(copied.value_range, alias, "stands on the alias");
        }

        // Under the alias is the key it is written under, not what it brings in.
        let located = doc.locate(src.find("*amount").unwrap() + 2).expect("a node");
        assert_eq!(located.steps, holding.steps);
    }

    #[test]
    fn locates_key_under_cursor() {
        let src = "name: demo\nsource:\n  type: csv\n";
        let doc = FlowDocument::parse(src);
        let off = src.find("type").unwrap();
        let loc = doc.locate(off).expect("should locate a node at 'type'");
        assert_eq!(loc.path.last(), Some(&AuthoredSeg::Key("type".into())));
    }
}
