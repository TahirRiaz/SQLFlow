//! Parsing a `.flow.yaml` document into a position-indexed model.
//!
//! We parse with `marked-yaml` (which preserves source spans), detect the
//! document's `flowType`, and flatten the tree into a list of [`Located`]
//! nodes: every mapping key and list element with its authored census path and
//! its source range. Hover, diagnostics, and symbols all read from this index;
//! only completion (which must work on half-typed, unparseable lines) falls
//! back to the text heuristics in `context.rs`.
//!
//! A document that does not parse is still indexed up to the line its syntax
//! error is on: the text before that line is parsed on its own, so the keys
//! above a half-typed line keep their checks and colours while it is typed.

use crate::census::AuthoredSeg;
use crate::text::{LineIndex, Position, Range};
use marked_yaml::types::{MarkedScalarNode, Node};
use marked_yaml::Span;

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
    fn of_node(node: &Node) -> Self {
        match node.as_mapping() {
            Some(map) => Self::read(
                |key| map.get_scalar(key).map(|s| s.as_str().to_string()),
                |key| map.get_node(key).is_some(),
            ),
            None => Self::read(|_| None, |_| false),
        }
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
        let mut locations = Vec::new();

        let (discriminators, parse_error, repeated_key) = match marked_yaml::parse_yaml(0, source) {
            Ok(node) => {
                let discriminators = Discriminators::of_node(&node);
                if node.as_mapping().is_some() {
                    walk_mapping(&node, &[], &[], &line_index, &mut locations);
                }
                (discriminators, None, repeated_key(source, &line_index))
            }
            Err(err) => {
                let error = load_error(&err, &line_index);
                locations = lines_before(source, &line_index, error.range.start.line);
                (Discriminators::of_text(source), Some(error), None)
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
    pub fn locate(&self, char_offset: usize) -> Option<&Located> {
        let mut best: Option<&Located> = None;
        for loc in &self.locations {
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

/// Character offset of a node's span start (0 if the span is blank).
fn start_offset(span: &Span) -> usize {
    span.start().map(|m| m.character()).unwrap_or(0)
}

/// Range of a scalar token, whose span carries only a start marker: the end is
/// computed from the token's character length.
fn scalar_range(node: &MarkedScalarNode, idx: &LineIndex) -> Range {
    let start = start_offset(node.span());
    let len = node.as_str().chars().count();
    idx.range_of(start, (start + len).min(idx.char_len()))
}

/// Range of any node: scalars use their token length, collections use their
/// span (which carries both markers).
fn node_range(node: &Node, idx: &LineIndex) -> Range {
    match node {
        Node::Scalar(s) => scalar_range(s, idx),
        other => {
            let span = other.span();
            let start = start_offset(span);
            let end = span.end().map(|m| m.character()).unwrap_or(start + 1);
            idx.range_of(start, end.min(idx.char_len()))
        }
    }
}

fn node_kind(node: &Node) -> NodeKind {
    match node {
        Node::Scalar(_) => NodeKind::Scalar,
        Node::Mapping(_) => NodeKind::Mapping,
        Node::Sequence(_) => NodeKind::Sequence,
    }
}

/// Walk a mapping node, recording a `Located` per entry and recursing.
fn walk_mapping(node: &Node, prefix: &[AuthoredSeg], steps: &[Step], idx: &LineIndex, out: &mut Vec<Located>) {
    let Some(map) = node.as_mapping() else {
        return;
    };
    for (key, value) in map.iter() {
        let key_str = key.as_str().to_string();
        let mut path = prefix.to_vec();
        path.push(AuthoredSeg::Key(key_str.clone()));
        let mut key_steps = steps.to_vec();
        key_steps.push(Step::Key(key_str));

        let key_start = start_offset(key.span());
        let key_len = key.as_str().chars().count();
        let key_range = idx.range_of(key_start, (key_start + key_len).min(idx.char_len()));

        out.push(Located {
            path: path.clone(),
            steps: key_steps.clone(),
            key_range: Some(key_range),
            value_range: node_range(value, idx),
            value: value.as_scalar().map(|s| s.as_str().to_string()),
            value_kind: node_kind(value),
        });

        match value {
            Node::Mapping(_) => walk_mapping(value, &path, &key_steps, idx, out),
            Node::Sequence(seq) => walk_sequence(seq, &path, &key_steps, idx, out),
            Node::Scalar(_) => {}
        }
    }
}

/// Walk a sequence, appending a `List` segment for its elements.
fn walk_sequence(
    seq: &marked_yaml::types::MarkedSequenceNode,
    prefix: &[AuthoredSeg],
    steps: &[Step],
    idx: &LineIndex,
    out: &mut Vec<Located>,
) {
    let mut path = prefix.to_vec();
    path.push(AuthoredSeg::List);
    for (position, element) in seq.iter().enumerate() {
        let mut element_steps = steps.to_vec();
        element_steps.push(Step::Index(position));
        match element {
            Node::Mapping(_) => walk_mapping(element, &path, &element_steps, idx, out),
            Node::Sequence(inner) => walk_sequence(inner, &path, &element_steps, idx, out),
            Node::Scalar(s) => {
                out.push(Located {
                    path: path.clone(),
                    steps: element_steps,
                    key_range: None,
                    value_range: scalar_range(s, idx),
                    value: Some(s.as_str().to_string()),
                    value_kind: NodeKind::Scalar,
                });
            }
        }
    }
}

/// The first key written twice in one block of a document that parses: read again with repeated keys refused, which
/// is the only way to see them, since a parse that allows them keeps one value and drops the other.
fn repeated_key(source: &str, idx: &LineIndex) -> Option<RepeatedKey> {
    let options = marked_yaml::LoaderOptions::default().error_on_duplicate_keys(true);
    match marked_yaml::parse_yaml_with_options(0, source, options) {
        Err(marked_yaml::LoadError::DuplicateKey(inner)) => {
            let range_of = |key: &MarkedScalarNode| {
                let start = start_offset(key.span());
                idx.range_of(start, (start + key.as_str().chars().count()).min(idx.char_len()))
            };
            Some(RepeatedKey {
                key: inner.key.as_str().to_string(),
                range: range_of(&inner.key),
                first: range_of(&inner.prev_key),
            })
        }
        // The same text parsed a moment ago with repeated keys allowed, so refusing them is the only new refusal.
        _ => None,
    }
}

/// The keys and elements of the lines before `line`, read from that part of the text alone: the index of a document
/// whose syntax error is on `line`. Empty when the error is on the first line, or when the text before it does not
/// parse on its own either (a quoted value or a bracket left open above the error).
fn lines_before(source: &str, idx: &LineIndex, line: u32) -> Vec<Located> {
    if line == 0 {
        return Vec::new();
    }
    let cut = idx.offset_of(Position { line, character: 0 });
    let end = source.char_indices().nth(cut).map(|(byte, _)| byte).unwrap_or(source.len());
    let mut out = Vec::new();
    // The part is a prefix of the document, so its character offsets are the document's and `idx` maps them.
    if let Ok(node) = marked_yaml::parse_yaml(0, &source[..end]) {
        if node.as_mapping().is_some() {
            walk_mapping(&node, &[], &[], idx, &mut out);
        }
    }
    out
}

/// Map a marked-yaml load error to a positioned diagnostic: the whole line the parser stopped on, so a syntax error in
/// a long file is seen at a glance, and the parser's own words without the position it prefixes them with, which the
/// editor shows already.
fn load_error(err: &marked_yaml::LoadError, idx: &LineIndex) -> ParseError {
    use marked_yaml::LoadError::*;
    let (marker, words) = match err {
        TopLevelMustBeMapping(m) => (Some(*m), "the document must be a set of keys (key: value) at its top level".to_string()),
        TopLevelMustBeSequence(m) => (Some(*m), "the document must be a list at its top level".to_string()),
        UnexpectedAnchor(m) => (Some(*m), "an anchor (&name) is not read here".to_string()),
        MappingKeyMustBeScalar(m) => (Some(*m), "a key must be a single value, not a list or a block of keys".to_string()),
        UnexpectedTag(m) => (Some(*m), "a tag (!name) is not read here".to_string()),
        ScanError(m, e) => (Some(*m), e.info().to_string()),
        DuplicateKey(inner) => (
            inner.key.span().start().copied(),
            format!("the key '{}' is written twice in this block", inner.key.as_str()),
        ),
    };
    let line = marker
        .map(|m| idx.position_of(m.character()).line as usize)
        .and_then(|line| idx.nearest_content_line(line))
        .unwrap_or(0);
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
    fn locates_key_under_cursor() {
        let src = "name: demo\nsource:\n  type: csv\n";
        let doc = FlowDocument::parse(src);
        let off = src.find("type").unwrap();
        let loc = doc.locate(off).expect("should locate a node at 'type'");
        assert_eq!(loc.path.last(), Some(&AuthoredSeg::Key("type".into())));
    }
}
