//! Where a finding written as a sentence belongs in a document.
//!
//! The loader that runs a document refuses it with a sentence, and names the node it refuses by its path in that
//! sentence: `'export.size' must be at least 1, got 0.`, `transform.columns[2] is missing 'name'.`,
//! `transform.columns['amount'] is virtual and must declare an 'expr'.`, `'items[1].target' is required.` An editor has
//! to show it on a line. This reads the paths a sentence writes, finds the node each names in the document the sentence
//! was written about, and answers the concrete path ([`Step`]s) of the first one the document holds: a path rather than
//! a position, so the finding stays on its node while lines above it are added or removed, until the loader is asked
//! again.
//!
//! The rules keep prose from being read as a path. A path of two or more steps (`source.type`, `items[2]`) is one
//! wherever it appears; a single word is one only where a sentence makes it its subject (its first word) or quotes it,
//! since `name`, `source` and `target` are also plain words. A path is matched from its first step at the document's
//! root, so `output.acl.owners` (a path in what the document makes, not in the document) matches nothing. A quoted key
//! of a list (`columns['amount']`) is the element whose `name` it is. When the document holds only the start of a path
//! (`export` of `'export.keyColumn' is required`), that start is the place: the block the missing key belongs in.
//! A node an alias (`*name`) brings in is placed on the alias, where it stands in the document.

use crate::document::{FlowDocument, Located, Step};
use crate::text::{Position, Range};

/// A step of a path as a sentence writes it: a key, an element by position, or `[]` for any element.
#[derive(Debug, Clone, PartialEq, Eq)]
enum Written {
    Key(String),
    Index(usize),
    AnyIndex,
}

/// A path a sentence writes, and where: the character position it starts at, and whether it stands in quotes.
#[derive(Debug, Clone)]
struct WrittenPath {
    steps: Vec<Written>,
    start: usize,
    quoted: bool,
}

/// The node a sentence about `doc` names, as its concrete path; None when it names none the document holds.
pub fn path_in_message(doc: &FlowDocument, message: &str) -> Option<Vec<Step>> {
    let chars: Vec<char> = message.chars().collect();
    let written = written_paths(&chars);
    let subject_start = chars.iter().position(|c| !c.is_whitespace() && !matches!(c, '\'' | '"' | '`'));

    for (index, path) in written.iter().enumerate() {
        let is_subject = Some(path.start) == subject_start;
        if path.steps.len() == 1 && !(path.quoted || is_subject) {
            continue;
        }
        let Some((found, complete)) = resolve(doc, &[], &path.steps) else {
            continue;
        };
        if path.steps.len() == 1 && !complete {
            continue;
        }
        // A sentence that names a node and then one of the node's own settings (`rows.Total is marked $whenMissing`,
        // `columns['placed'] must declare an 'expr'` where it does) is about that setting: it is the line to change.
        if complete {
            let setting = written[index + 1..]
                .iter()
                .filter(|later| later.quoted || later.steps.len() > 1 || starts_with_marker(&later.steps))
                .find_map(|later| match resolve(doc, &found, &later.steps) {
                    Some((deeper, true)) => Some(deeper),
                    _ => None,
                });
            if let Some(deeper) = setting {
                return Some(deeper);
            }
        }
        return Some(found);
    }

    quoted_value(doc, &chars)
}

/// The node at `steps`, or its first key when it is an element of a list that has none of its own (an element that is
/// a block of keys). None when the document holds nothing there.
pub fn node_at<'a>(doc: &'a FlowDocument, steps: &[Step]) -> Option<&'a Located> {
    doc.locations
        .iter()
        .find(|loc| loc.steps.len() >= steps.len() && loc.steps[..steps.len()] == *steps)
}

/// The range to mark for the node at `steps`: its key, or the element itself for a value in a list.
pub fn range_of(doc: &FlowDocument, steps: &[Step]) -> Option<Range> {
    node_at(doc, steps).map(|loc| loc.key_range.unwrap_or(loc.value_range))
}

/// The node at a position, as its concrete path: the key or value under it when that node is written on the position's
/// line, else the last node written on that line before it (the line's key, for a position past it), else the block the
/// position is inside. None outside every node (a comment or a blank line at the top level). What an alias brings in is
/// not written at a position: the alias is the value of the key it is written under.
pub fn path_at(doc: &FlowDocument, position: Position) -> Option<Vec<Step>> {
    let offset = doc.line_index.offset_of(position);
    let start = |loc: &Located| loc.key_range.unwrap_or(loc.value_range).start;
    let under = doc.locate(offset);
    if let Some(loc) = under.filter(|loc| start(loc).line == position.line) {
        return Some(loc.steps.clone());
    }
    doc.locations
        .iter()
        .rev()
        .filter(|loc| !loc.aliased)
        .find(|loc| start(loc).line == position.line && start(loc).character <= position.character)
        .or(under)
        .map(|loc| loc.steps.clone())
}

/// Whether a path starts with a word of a module's document language (`$from`, `$whenMissing`): a setting of the node
/// before it, never a word of the sentence.
fn starts_with_marker(steps: &[Written]) -> bool {
    matches!(steps.first(), Some(Written::Key(key)) if key.starts_with('$'))
}

/// The longest start of `steps` the document holds below `base`, as a concrete path, and whether that is all of it.
/// None when the document holds not even its first step.
fn resolve(doc: &FlowDocument, base: &[Step], steps: &[Written]) -> Option<(Vec<Step>, bool)> {
    let mut at = base.to_vec();
    let mut held = 0;
    for step in steps {
        let next = match step {
            Written::Key(key) => {
                let mut keyed = at.clone();
                keyed.push(Step::Key(key.clone()));
                if node_at(doc, &keyed).is_some() {
                    Some(keyed)
                } else {
                    named_element(doc, &at, key)
                }
            }
            Written::Index(position) => {
                let mut element = at.clone();
                element.push(Step::Index(*position));
                node_at(doc, &element).map(|_| element)
            }
            Written::AnyIndex => {
                let mut first = at.clone();
                first.push(Step::Index(0));
                node_at(doc, &first).map(|_| first)
            }
        };
        match next {
            Some(path) => {
                at = path;
                held += 1;
            }
            None => break,
        }
    }
    let complete = held == steps.len();
    (held > 0).then_some((at, complete))
}

/// The element of the list at `list` whose `name` is `name`: how a sentence names an element of a list of named blocks
/// (`transform.columns['amount']`).
fn named_element(doc: &FlowDocument, list: &[Step], name: &str) -> Option<Vec<Step>> {
    doc.locations.iter().find_map(|loc| match loc.steps.split_last() {
        Some((Step::Key(key), element))
            if key == "name"
                && loc.value.as_deref() == Some(name)
                && element.len() == list.len() + 1
                && element[..list.len()] == *list
                && matches!(element.last(), Some(Step::Index(_))) =>
        {
            Some(element.to_vec())
        }
        _ => None,
    })
}

/// The node whose value a sentence quotes, when exactly one node of the document holds that value: `connection
/// 'warehouse' is not declared` is about the line that says `warehouse`. A value several nodes hold is no place, and
/// neither is a quoted text of fewer than two characters. A value an alias repeats is held where it is written, at its
/// anchor.
fn quoted_value(doc: &FlowDocument, chars: &[char]) -> Option<Vec<Step>> {
    let mut index = 0;
    while index < chars.len() {
        let quote = chars[index];
        if quote == '\'' || quote == '"' {
            if let Some(length) = chars[index + 1..].iter().position(|&c| c == quote) {
                let text: String = chars[index + 1..index + 1 + length].iter().collect();
                if text.chars().count() >= 2 {
                    let mut holding =
                        doc.locations.iter().filter(|loc| !loc.aliased && loc.value.as_deref() == Some(text.as_str()));
                    if let (Some(only), None) = (holding.next(), holding.next()) {
                        return Some(only.steps.clone());
                    }
                }
                index += length + 2;
                continue;
            }
        }
        index += 1;
    }
    None
}

fn is_key_start(c: char) -> bool {
    c.is_alphabetic() || c == '_' || c == '$'
}

fn is_key_char(c: char) -> bool {
    c.is_alphanumeric() || c == '_' || c == '$' || c == '-'
}

/// Every path a sentence writes, in the order it writes them.
fn written_paths(chars: &[char]) -> Vec<WrittenPath> {
    let mut out = Vec::new();
    let mut index = 0;
    while index < chars.len() {
        let previous = index.checked_sub(1).map(|i| chars[i]);
        let continues_a_word = previous.is_some_and(|p| is_key_char(p) || p == '.' || p == '@' || p == '{');
        if is_key_start(chars[index]) && !continues_a_word {
            let (steps, end) = read_path(chars, index);
            let quote = |c: Option<char>| matches!(c, Some('\'' | '"' | '`'));
            let quoted = quote(previous) && chars.get(end).copied() == previous;
            if !steps.is_empty() {
                out.push(WrittenPath { steps, start: index, quoted });
            }
            index = end.max(index + 1);
            continue;
        }
        index += 1;
    }
    out
}

/// The path written from `start`: keys joined by dots, each followed by any number of `[2]`, `[]` and `['key']`
/// steps. Answers the steps and the position just past them; a trailing dot or hyphen ends a sentence, not a path.
fn read_path(chars: &[char], start: usize) -> (Vec<Written>, usize) {
    let mut steps = Vec::new();
    let mut index = start;
    loop {
        let key_start = index;
        while index < chars.len() && is_key_char(chars[index]) {
            index += 1;
        }
        while index > key_start && chars[index - 1] == '-' {
            index -= 1;
        }
        if index == key_start {
            break;
        }
        steps.push(Written::Key(chars[key_start..index].iter().collect()));

        while chars.get(index) == Some(&'[') {
            match read_bracket(chars, index) {
                Some((step, end)) => {
                    steps.push(step);
                    index = end;
                }
                None => break,
            }
        }

        let next_is_key = chars.get(index + 1).is_some_and(|&c| is_key_start(c));
        if chars.get(index) == Some(&'.') && next_is_key {
            index += 1;
            continue;
        }
        break;
    }
    (steps, index)
}

/// One bracketed step at `start` (which holds `[`): `[]`, `[2]`, `['key']` or `["key"]`, with `\'` escapes in a quoted
/// key. None when the bracket holds anything else, which ends the path before it.
fn read_bracket(chars: &[char], start: usize) -> Option<(Written, usize)> {
    let mut index = start + 1;
    match chars.get(index)? {
        ']' => Some((Written::AnyIndex, index + 1)),
        c if c.is_ascii_digit() => {
            let digits_start = index;
            while chars.get(index).is_some_and(|c| c.is_ascii_digit()) {
                index += 1;
            }
            if chars.get(index) != Some(&']') {
                return None;
            }
            let digits: String = chars[digits_start..index].iter().collect();
            digits.parse().ok().map(|n| (Written::Index(n), index + 1))
        }
        &quote @ ('\'' | '"') => {
            index += 1;
            let mut key = String::new();
            while let Some(&c) = chars.get(index) {
                match c {
                    '\\' => {
                        key.push(*chars.get(index + 1)?);
                        index += 2;
                    }
                    c if c == quote => break,
                    c => {
                        key.push(c);
                        index += 1;
                    }
                }
            }
            if chars.get(index) != Some(&quote) || chars.get(index + 1) != Some(&']') {
                return None;
            }
            Some((Written::Key(key), index + 2))
        }
        _ => None,
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    /// A file flow, with a block of a module's own document beside it (`rows`, whose nodes take `$` settings), so both
    /// kinds of sentence are placed against one document.
    const DOCUMENT: &str = "name: Orders
source:
  type: csv
  location: ./data
  system: warehouse
target:
  connection: ${env:DWH}
  schema: dbo
  table: Orders
transform:
  columns:
    - name: amount
      type: decimal(18,2)
    - name: placed
      type: date
rows:
  Total:
    $from: amount
    $whenMissing: hold
  Count:
    $from: lines
export:
  size: 0
partitions:
  - name: dev
  - name: test
    keepLedger: true
";

    fn place(message: &str) -> Option<(u32, String)> {
        let doc = FlowDocument::parse(DOCUMENT);
        let steps = path_in_message(&doc, message)?;
        let range = range_of(&doc, &steps)?;
        let line = doc.line_index.line_text(range.start.line as usize);
        Some((range.start.line + 1, line.trim().to_string()))
    }

    #[test]
    fn a_path_in_quotes_or_not_places_the_finding_on_its_key() {
        assert_eq!(place("'export.size' must be at least 1, got 0."), Some((23, "size: 0".to_string())));
        assert_eq!(place("source.system names no connection"), Some((5, "system: warehouse".to_string())));
    }

    #[test]
    fn a_node_and_its_setting_place_the_finding_on_the_setting() {
        assert_eq!(
            place("rows.Total is marked $whenMissing, and the document names no fallback: name one"),
            Some((19, "$whenMissing: hold".to_string()))
        );
        // A setting the node does not hold leaves the finding on the node.
        assert_eq!(place("rows.Count: a lookup needs $findBy, which says how the row finds its record"), Some((20, "Count:".to_string())));
    }

    #[test]
    fn a_missing_key_places_the_finding_on_the_block_it_belongs_in() {
        assert_eq!(place("'export.keyColumn' is required when 'export.by' is key."), Some((22, "export:".to_string())));
        assert_eq!(place("'target.delimiter' must not be empty."), Some((6, "target:".to_string())));
        assert_eq!(place("transform.columns[2] is missing 'name'."), Some((11, "columns:".to_string())));
    }

    #[test]
    fn an_element_of_a_list_is_found_by_its_position_or_by_its_name() {
        assert_eq!(place("partitions[1].keepLedger must be true or false"), Some((27, "keepLedger: true".to_string())));
        assert_eq!(place("partitions[1] has no 'name'"), Some((26, "- name: test".to_string())));
        assert_eq!(place("partitions[].name repeats a partition"), Some((25, "- name: dev".to_string())));
        assert_eq!(
            place("transform.columns['placed'] is virtual and must declare an 'expr'."),
            Some((14, "- name: placed".to_string()))
        );
        assert_eq!(place("transform.columns['placed'].type is not a SQL type"), Some((15, "type: date".to_string())));
    }

    #[test]
    fn a_single_word_is_a_path_only_as_the_subject_or_in_quotes() {
        assert_eq!(place("name must be one word"), Some((1, "name: Orders".to_string())));
        assert_eq!(place("the document's 'export' block is empty"), Some((22, "export:".to_string())));
        // Prose that happens to hold a root key's name is not a place.
        assert_eq!(place("a flow needs a name and a source before it runs"), None);
    }

    #[test]
    fn a_path_the_document_does_not_start_is_not_a_place() {
        assert_eq!(place("output.acl.owners lists no group"), None);
        assert_eq!(place("{$param.owner} is not declared"), None);
    }

    #[test]
    fn a_quoted_value_held_once_places_the_finding() {
        assert_eq!(place("connection 'warehouse' is not declared"), Some((5, "system: warehouse".to_string())));
        // `name` holds several values; `dev` is held once.
        assert_eq!(place("Partition 'dev' is not one of the estate's"), Some((25, "- name: dev".to_string())));
    }

    #[test]
    fn a_trailing_full_stop_ends_the_path() {
        assert_eq!(place("Remove rows.Total."), Some((17, "Total:".to_string())));
        let doc = FlowDocument::parse(DOCUMENT);
        let steps = path_in_message(&doc, "The loader stops at rows.Total.").expect("a place");
        assert_eq!(steps, vec![Step::Key("rows".into()), Step::Key("Total".into())]);
    }

    #[test]
    fn a_quoted_key_in_brackets_is_one_step() {
        let doc = FlowDocument::parse("options:\n  fileDate:\n    \"odd.name\": 1\n");
        let steps = path_in_message(&doc, "options.fileDate['odd.name'] is not read").expect("a place");
        assert_eq!(steps.last(), Some(&Step::Key("odd.name".into())));
    }

    #[test]
    fn a_node_an_alias_brings_in_is_placed_on_the_alias() {
        let src = "writes:\n  - name: curated.orders\n    columns:\n      amount_eur:\n        from: &amount\n          - src.amount\n          - fx.rate\n      amount_usd:\n        from: *amount\n";
        let doc = FlowDocument::parse(src);
        let line_of = |steps: &[Step]| range_of(&doc, steps).map(|r| (r.start.line, r.start.character));
        let steps = path_in_message(&doc, "writes[0].columns.amount_usd.from[1] names a column no source holds").expect("a place");
        assert_eq!(steps.last(), Some(&Step::Index(1)));
        assert_eq!(line_of(&steps), Some((8, 14)), "on *amount");
        // A position on the alias's line is the key the alias is written under, and a quoted value is held at its anchor.
        let at_alias = path_at(&doc, Position { line: 8, character: 17 }).expect("a node");
        assert_eq!(at_alias.last(), Some(&Step::Key("from".into())));
        assert_eq!(at_alias[3], Step::Key("amount_usd".into()));
        let quoted = path_in_message(&doc, "the column 'fx.rate' is read twice").expect("a place");
        assert_eq!(line_of(&quoted), Some((6, 12)));
    }

    #[test]
    fn a_position_finds_the_node_written_there() {
        let doc = FlowDocument::parse(DOCUMENT);
        let on_value = path_at(&doc, Position { line: 18, character: 20 }).expect("the setting");
        assert_eq!(on_value.last(), Some(&Step::Key("$whenMissing".into())));
        let between = path_at(&doc, Position { line: 17, character: 10 }).expect("the key before it");
        assert_eq!(between.last(), Some(&Step::Key("$from".into())));
        assert_eq!(path_at(&doc, Position { line: 0, character: 200 }).map(|s| s.len()), Some(1));
    }
}
