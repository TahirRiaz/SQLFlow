//! Reading a YAML document with the place of every node in its text, anchors and aliases included.
//!
//! The loaders that run a document read YAML's anchors and aliases: `&name` marks a node, and `*name` further down
//! stands for a copy of it, so a block written once is used again (the source columns of one described column, named
//! once more under the next column drawn from the same ones). The engine reads them the same way, so a document is
//! checked as its loader reads it. A node an alias brings in is the anchored node's content standing where the alias is written: it is
//! marked [`YamlNode::aliased`] and placed on the alias (`*name`), where it is in the document, while its text is the
//! anchor's.
//!
//! As before, the first document of the text is read, `<<` is a key like any other (the loaders merge nothing), and a
//! tag (`!name`) is refused.
//!
//! Every place is a character offset from the start of the text, which [`crate::text::LineIndex`] turns into a line and
//! a column.

use std::collections::HashMap;

use yaml_rust2::parser::{Event, MarkedEventReceiver, Parser};
use yaml_rust2::scanner::Marker;

/// The most nodes the aliases of one document may bring in. An alias copies the whole block its anchor marks, and an
/// alias of a block that holds aliases multiplies them, so a few lines could stand for more nodes than memory holds.
pub const ALIASED_NODES_ALLOWED: usize = 100_000;

/// How many keys a block holds before its keys are looked up by hash: below it, comparing a new key with each one is
/// faster than hashing it, and allocates nothing. Most blocks hold a handful.
const KEYS_HASHED_FROM: usize = 32;

/// A node of the document and where it is written.
#[derive(Debug, Clone, PartialEq)]
pub struct YamlNode {
    pub value: YamlValue,
    /// The character the node starts at.
    pub start: usize,
    /// The character after its last: where a block of keys or a list ends, and where a scalar's text would end
    /// written out from its start.
    pub end: usize,
    /// Brought in by an alias: a copy of the node its anchor marks, whose `start` and `end` are the alias's (`*name`).
    pub aliased: bool,
}

/// What a node holds.
#[derive(Debug, Clone, PartialEq)]
pub enum YamlValue {
    Scalar(String),
    /// Keys and their values in the order they are read. A key written twice in one block is held once, as YAML
    /// readers keep it: its first key, with the value written last, in the last place ([`Parsed::repeated`] says so).
    Mapping(Vec<(YamlKey, YamlNode)>),
    Sequence(Vec<YamlNode>),
}

/// A document read: its block of keys, and the first key it writes twice in one block, if it does.
#[derive(Debug, Clone, PartialEq)]
pub struct Parsed {
    pub root: YamlNode,
    /// The first key written twice in one block, in the order the text is read. YAML keeps one of its two values and
    /// drops the other without a word, so this is the only place it is seen.
    pub repeated: Option<RepeatedKey>,
}

/// A key written twice in one block: where it is written again, and where first.
#[derive(Debug, Clone, PartialEq)]
pub struct RepeatedKey {
    pub key: YamlKey,
    pub first: YamlKey,
}

/// A key of a block of keys, which is always a single value.
#[derive(Debug, Clone, PartialEq)]
pub struct YamlKey {
    pub text: String,
    pub start: usize,
    pub end: usize,
    /// Brought in by an alias, as [`YamlNode::aliased`] says.
    pub aliased: bool,
}

impl YamlNode {
    pub fn as_scalar(&self) -> Option<&str> {
        match &self.value {
            YamlValue::Scalar(text) => Some(text),
            _ => None,
        }
    }

    pub fn as_mapping(&self) -> Option<&[(YamlKey, YamlNode)]> {
        match &self.value {
            YamlValue::Mapping(entries) => Some(entries),
            _ => None,
        }
    }

    /// The value under `key`, when the node is a block of keys that holds it.
    pub fn get(&self, key: &str) -> Option<&YamlNode> {
        self.as_mapping()?.iter().find(|(k, _)| k.text == key).map(|(_, value)| value)
    }

    /// How many nodes it is made of, itself and its keys included.
    fn size(&self) -> usize {
        1 + match &self.value {
            YamlValue::Scalar(_) => 0,
            YamlValue::Mapping(entries) => entries.iter().map(|(_, value)| 1 + value.size()).sum(),
            YamlValue::Sequence(items) => items.iter().map(YamlNode::size).sum(),
        }
    }

    /// A copy of the node and everything in it, standing where an alias is written: `[start, end)`.
    fn standing_at(&self, start: usize, end: usize) -> YamlNode {
        let value = match &self.value {
            YamlValue::Scalar(text) => YamlValue::Scalar(text.clone()),
            YamlValue::Mapping(entries) => YamlValue::Mapping(
                entries
                    .iter()
                    .map(|(key, value)| {
                        let key = YamlKey { text: key.text.clone(), start, end, aliased: true };
                        (key, value.standing_at(start, end))
                    })
                    .collect(),
            ),
            YamlValue::Sequence(items) => YamlValue::Sequence(items.iter().map(|item| item.standing_at(start, end)).collect()),
        };
        YamlNode { value, start, end, aliased: true }
    }
}

/// Why a text is not a document the engine reads, and the character it is about.
#[derive(Debug, Clone, PartialEq)]
pub enum YamlError {
    /// The text is not YAML: the parser's own words, without the position it prefixes them with.
    Syntax { at: usize, words: String },
    /// The document is a list or a single value where a block of keys must be.
    TopLevelNotMapping { at: usize },
    /// A key that is a list or a block of keys.
    KeyNotScalar { at: usize },
    /// A tag (`!name`).
    Tag { at: usize },
    /// An alias inside the block its own anchor marks, which would hold itself.
    AliasInsideItsAnchor { at: usize },
    /// The aliases bring in more than [`ALIASED_NODES_ALLOWED`] nodes.
    TooManyAliasedNodes { at: usize },
}

impl YamlError {
    /// The character the error is about.
    pub fn at(&self) -> usize {
        match self {
            YamlError::Syntax { at, .. }
            | YamlError::TopLevelNotMapping { at }
            | YamlError::KeyNotScalar { at }
            | YamlError::Tag { at }
            | YamlError::AliasInsideItsAnchor { at }
            | YamlError::TooManyAliasedNodes { at } => *at,
        }
    }
}

/// The first document of `text`, which must be a block of keys (an empty document is an empty one), read in one pass.
pub fn parse(text: &[char]) -> Result<Parsed, YamlError> {
    let mut loader = Loader {
        text,
        repeated: None,
        open: Vec::new(),
        root: None,
        anchors: HashMap::new(),
        aliased: 0,
        error: None,
        stream_end: 0,
    };
    let scanned = Parser::new(text.iter().copied()).load(&mut loader, false);
    // The loader stops at the first node it refuses, which comes before anything the parser stops at further on.
    if let Some(error) = loader.error.take() {
        return Err(error);
    }
    if let Err(error) = scanned {
        return Err(YamlError::Syntax { at: error.marker().index(), words: error.info().to_string() });
    }
    loader.finish()
}

/// A block of keys or a list whose end has not been read yet.
enum Open {
    Mapping {
        start: usize,
        anchor: usize,
        entries: Vec<(YamlKey, YamlNode)>,
        /// Where each key's entry is in `entries`, once the block holds [`KEYS_HASHED_FROM`] keys.
        places: Option<HashMap<String, usize>>,
        /// The key whose value comes next, once it is read.
        key: Option<YamlKey>,
    },
    Sequence {
        start: usize,
        anchor: usize,
        items: Vec<YamlNode>,
    },
}

/// Builds the document's nodes from the parser's events. The parser numbers each anchor it reads (0 is none) and names
/// the anchor an alias stands for by that number.
struct Loader<'t> {
    text: &'t [char],
    /// The first key read twice in one block.
    repeated: Option<RepeatedKey>,
    open: Vec<Open>,
    root: Option<YamlNode>,
    /// Each anchored node read so far, by its number. An anchor whose node is still open is not here.
    anchors: HashMap<usize, YamlNode>,
    /// How many nodes aliases have brought in so far.
    aliased: usize,
    error: Option<YamlError>,
    /// Where the text ends, for an empty document.
    stream_end: usize,
}

impl MarkedEventReceiver for Loader<'_> {
    fn on_event(&mut self, event: Event, mark: Marker) {
        if self.error.is_some() {
            return;
        }
        let at = mark.index();
        let read = match event {
            Event::Nothing | Event::StreamStart | Event::DocumentStart | Event::DocumentEnd => Ok(()),
            Event::StreamEnd => {
                self.stream_end = at;
                Ok(())
            }
            Event::MappingStart(anchor, tag) => match tag {
                Some(_) => Err(YamlError::Tag { at }),
                None => self.start(Open::Mapping { start: at, anchor, entries: Vec::new(), places: None, key: None }),
            },
            Event::SequenceStart(anchor, tag) => match tag {
                Some(_) => Err(YamlError::Tag { at }),
                None => self.start(Open::Sequence { start: at, anchor, items: Vec::new() }),
            },
            Event::MappingEnd | Event::SequenceEnd => self.end(at),
            Event::Scalar(text, _, anchor, tag) => match tag {
                Some(_) => Err(YamlError::Tag { at }),
                None => {
                    let end = at + text.chars().count();
                    let node = YamlNode { value: YamlValue::Scalar(text), start: at, end, aliased: false };
                    self.anchor(anchor, &node);
                    self.place(node)
                }
            },
            Event::Alias(anchor) => self.alias(anchor, at),
        };
        if let Err(error) = read {
            self.error = Some(error);
        }
    }
}

impl Loader<'_> {
    /// A block of keys or a list starts.
    fn start(&mut self, open: Open) -> Result<(), YamlError> {
        let (at, is_mapping) = match &open {
            Open::Mapping { start, .. } => (*start, true),
            Open::Sequence { start, .. } => (*start, false),
        };
        match self.open.last() {
            None if !is_mapping => return Err(YamlError::TopLevelNotMapping { at }),
            Some(Open::Mapping { key: None, .. }) => return Err(YamlError::KeyNotScalar { at }),
            _ => {}
        }
        self.open.push(open);
        Ok(())
    }

    /// The block of keys or the list read last ends at `at`.
    fn end(&mut self, at: usize) -> Result<(), YamlError> {
        let (node, anchor) = match self.open.pop() {
            Some(Open::Mapping { start, anchor, entries, key: None, .. }) => {
                (YamlNode { value: YamlValue::Mapping(entries), start, end: at, aliased: false }, anchor)
            }
            Some(Open::Mapping { key: Some(key), .. }) => {
                return Err(YamlError::Syntax { at: key.start, words: format!("the key '{}' has no value", key.text) });
            }
            Some(Open::Sequence { start, anchor, items }) => {
                (YamlNode { value: YamlValue::Sequence(items), start, end: at, aliased: false }, anchor)
            }
            None => return Err(YamlError::Syntax { at, words: "a block ends that was never started".to_string() }),
        };
        self.anchor(anchor, &node);
        self.place(node)
    }

    /// Keeps a node its anchor marks, for the aliases that name it further down.
    fn anchor(&mut self, anchor: usize, node: &YamlNode) {
        if anchor != 0 {
            self.anchors.insert(anchor, node.clone());
        }
    }

    /// An alias written at `at` stands for a copy of the node its anchor marks.
    fn alias(&mut self, anchor: usize, at: usize) -> Result<(), YamlError> {
        // The parser names only an anchor it has read, so one not kept yet is one whose block is still open: the alias
        // is inside it.
        let Some(node) = self.anchors.get(&anchor) else {
            return Err(YamlError::AliasInsideItsAnchor { at });
        };
        self.aliased += node.size();
        if self.aliased > ALIASED_NODES_ALLOWED {
            return Err(YamlError::TooManyAliasedNodes { at });
        }
        let copy = node.standing_at(at, alias_end(self.text, at));
        self.place(copy)
    }

    /// Puts a node read in full where it belongs: the document itself, an item of the open list, or the key or the
    /// value next in the open block of keys.
    fn place(&mut self, node: YamlNode) -> Result<(), YamlError> {
        match self.open.last_mut() {
            None => match node.value {
                YamlValue::Mapping(_) => {
                    self.root = Some(node);
                    Ok(())
                }
                _ => Err(YamlError::TopLevelNotMapping { at: node.start }),
            },
            Some(Open::Sequence { items, .. }) => {
                items.push(node);
                Ok(())
            }
            Some(Open::Mapping { key: key @ None, .. }) => match node.value {
                YamlValue::Scalar(text) => {
                    *key = Some(YamlKey { text, start: node.start, end: node.end, aliased: node.aliased });
                    Ok(())
                }
                _ => Err(YamlError::KeyNotScalar { at: node.start }),
            },
            Some(Open::Mapping { key, entries, places, .. }) => {
                let Some(key) = key.take() else {
                    return Err(YamlError::Syntax { at: node.start, words: "a value has no key".to_string() });
                };
                let written = match places.as_ref() {
                    Some(places) => places.get(&key.text).copied(),
                    None => entries.iter().position(|(k, _)| k.text == key.text),
                };
                match written {
                    None => {
                        if let Some(places) = places.as_mut() {
                            places.insert(key.text.clone(), entries.len());
                        }
                        entries.push((key, node));
                        if places.is_none() && entries.len() >= KEYS_HASHED_FROM {
                            *places = Some(entries.iter().enumerate().map(|(place, (k, _))| (k.text.clone(), place)).collect());
                        }
                    }
                    Some(first) => {
                        let (first_key, _) = entries.remove(first);
                        if self.repeated.is_none() {
                            self.repeated = Some(RepeatedKey { key, first: first_key.clone() });
                        }
                        entries.push((first_key, node));
                        if let Some(places) = places.as_mut() {
                            for (place, (moved, _)) in entries.iter().enumerate().skip(first) {
                                places.insert(moved.text.clone(), place);
                            }
                        }
                    }
                }
                Ok(())
            }
        }
    }

    fn finish(self) -> Result<Parsed, YamlError> {
        if let Some(open) = self.open.last() {
            let at = match open {
                Open::Mapping { start, .. } | Open::Sequence { start, .. } => *start,
            };
            return Err(YamlError::Syntax { at, words: "the document ends inside a block that is not closed".to_string() });
        }
        let root = self.root.unwrap_or(YamlNode {
            value: YamlValue::Mapping(Vec::new()),
            start: self.stream_end,
            end: self.stream_end,
            aliased: false,
        });
        Ok(Parsed { root, repeated: self.repeated })
    }
}

/// The character after an alias written at `at`: past its `*` and the name, which runs to a space, a line break or a
/// comma or bracket of a list or a block written inline, as YAML reads an anchor's name.
fn alias_end(text: &[char], at: usize) -> usize {
    let name = text
        .get(at + 1..)
        .unwrap_or_default()
        .iter()
        .take_while(|&&c| !matches!(c, ' ' | '\t' | '\r' | '\n' | '\0' | '\u{feff}' | ',' | '[' | ']' | '{' | '}'))
        .count();
    (at + 1 + name).min(text.len())
}

#[cfg(test)]
mod tests {
    use super::*;

    fn read(text: &str) -> Result<YamlNode, YamlError> {
        let chars: Vec<char> = text.chars().collect();
        parse(&chars).map(|parsed| parsed.root)
    }

    fn at(text: &str, part: &str) -> usize {
        let byte = text.find(part).expect("the part is in the text");
        text[..byte].chars().count()
    }

    #[test]
    fn an_alias_stands_for_a_copy_of_its_anchor_placed_where_the_alias_is_written() {
        let text = "a: &lines\n  - x = y\n  - x = z\nb: *lines\nc: &one 'v'\nd: *one\n";
        let root = read(text).expect("reads");
        let a = root.get("a").expect("a");
        let b = root.get("b").expect("b");
        assert!(!a.aliased);
        assert!(b.aliased);
        assert_eq!((b.start, b.end), (at(text, "*lines"), at(text, "*lines") + "*lines".len()));
        let (YamlValue::Sequence(anchored), YamlValue::Sequence(items)) = (&a.value, &b.value) else { panic!("lists") };
        let texts = |nodes: &[YamlNode]| nodes.iter().map(|n| n.as_scalar().map(str::to_string)).collect::<Vec<_>>();
        assert_eq!(texts(items), texts(anchored), "the same content");
        assert_eq!(texts(items), [Some("x = y".to_string()), Some("x = z".to_string())]);
        assert!(items.iter().all(|item| item.aliased && item.start == b.start && item.end == b.end));
        assert!(anchored.iter().all(|item| !item.aliased && item.start < b.start), "the anchor keeps its own places");
        let d = root.get("d").expect("d");
        assert_eq!(d.as_scalar(), Some("v"));
        assert_eq!((d.start, d.end), (at(text, "*one"), at(text, "*one") + 4));
    }

    #[test]
    fn the_keys_of_an_aliased_block_are_placed_on_the_alias() {
        let text = "base: &base\n  type: csv\n  location: ./data\nsource: *base\n";
        let root = read(text).expect("reads");
        let source = root.get("source").expect("source");
        let entries = source.as_mapping().expect("a block of keys");
        assert_eq!(entries.iter().map(|(k, _)| k.text.as_str()).collect::<Vec<_>>(), ["type", "location"]);
        let alias = at(text, "*base");
        assert!(entries.iter().all(|(k, v)| k.aliased && k.start == alias && k.end == alias + 5 && v.aliased));
        assert!(root.get("base").expect("base").as_mapping().expect("keys").iter().all(|(k, _)| !k.aliased));
    }

    #[test]
    fn an_alias_inside_an_inline_list_ends_at_its_comma() {
        let text = "a: &x 1\nb: &y 2\nc: [*x, *y]\n";
        let root = read(text).expect("reads");
        let YamlValue::Sequence(items) = &root.get("c").expect("c").value else { panic!("a list") };
        assert_eq!((items[0].start, items[0].end), (at(text, "*x"), at(text, "*x") + 2));
        assert_eq!((items[1].start, items[1].end), (at(text, "*y"), at(text, "*y") + 2));
    }

    #[test]
    fn places_are_characters_however_many_bytes_the_text_before_them_takes() {
        let text = "note: 'Ærø ✓ 𝔸'\na: &x 1\nb: *x\n";
        let root = read(text).expect("reads");
        let b = root.get("b").expect("b");
        assert_eq!(b.start, at(text, "*x"));
        assert!(b.start < text.find("*x").expect("written"), "a character offset, not a byte one");
    }

    #[test]
    fn an_alias_names_the_anchor_written_last_under_its_name() {
        let root = read("a: &x 1\nb: &x 2\nc: *x\n").expect("reads");
        assert_eq!(root.get("c").and_then(YamlNode::as_scalar), Some("2"));
    }

    #[test]
    fn an_alias_inside_the_block_its_anchor_marks_is_refused() {
        let text = "a: &x\n  b: *x\n";
        assert_eq!(read(text), Err(YamlError::AliasInsideItsAnchor { at: at(text, "*x") }));
    }

    #[test]
    fn aliases_that_multiply_past_the_bound_are_refused() {
        let mut text = String::from("l0: &l0 [a, a, a, a, a, a, a, a, a, a]\n");
        for level in 1..6 {
            let below = level - 1;
            text.push_str(&format!("l{level}: &l{level} [*l{below}, *l{below}, *l{below}, *l{below}, *l{below}, *l{below}, *l{below}, *l{below}, *l{below}, *l{below}]\n"));
        }
        assert!(matches!(read(&text), Err(YamlError::TooManyAliasedNodes { .. })), "{:?}", read(&text).map(|_| ()));
        // A document that repeats a few blocks is far inside it.
        assert!(read("a: &x [1, 2, 3]\nb: *x\nc: *x\n").is_ok());
    }

    #[test]
    fn a_merge_key_is_a_key_like_any_other() {
        let root = read("base: &b\n  x: 1\nmore:\n  <<: *b\n  y: 2\n").expect("reads");
        let more = root.get("more").expect("more");
        assert_eq!(more.as_mapping().expect("keys").iter().map(|(k, _)| k.text.as_str()).collect::<Vec<_>>(), ["<<", "y"]);
    }

    #[test]
    fn a_key_written_twice_keeps_its_first_key_and_its_last_value_and_is_reported() {
        let text = "a: 1\nb: 2\na: 3\nc:\n  d: 1\n  d: 2\n";
        let chars: Vec<char> = text.chars().collect();
        let parsed = parse(&chars).expect("reads");
        let entries = parsed.root.as_mapping().expect("keys");
        assert_eq!(
            entries.iter().map(|(k, v)| (k.text.as_str(), v.as_scalar())).collect::<Vec<_>>(),
            [("b", Some("2")), ("a", Some("3")), ("c", None)]
        );
        assert_eq!(entries[1].0.start, 0, "the first key");
        let repeated = parsed.repeated.expect("reported");
        assert_eq!((repeated.key.text.as_str(), repeated.key.start, repeated.first.start), ("a", 10, 0), "the first one read");
        assert_eq!(read("a: 1\nb: 2\n").map(|_| ()), Ok(()));
        assert_eq!(parse(&"a: 1\nb: 2\n".chars().collect::<Vec<_>>()).expect("reads").repeated, None);
    }

    #[test]
    fn a_block_of_many_keys_finds_one_written_twice_by_its_hash() {
        let mut text = String::new();
        for i in 0..100 {
            text.push_str(&format!("k{i}: {i}\n"));
        }
        text.push_str("k7: again\nk99: last\n");
        let parsed = parse(&text.chars().collect::<Vec<_>>()).expect("reads");
        let entries = parsed.root.as_mapping().expect("keys");
        assert_eq!(entries.len(), 100);
        assert_eq!(entries[98].0.text, "k7");
        assert_eq!(entries[98].1.as_scalar(), Some("again"));
        assert_eq!(entries[99].1.as_scalar(), Some("last"), "found again after the first moved");
        assert_eq!(parsed.repeated.expect("reported").key.text, "k7");
    }

    #[test]
    fn what_is_not_a_document_of_keys_is_refused_where_it_is() {
        assert_eq!(read("- a\n- b\n"), Err(YamlError::TopLevelNotMapping { at: 0 }));
        assert_eq!(read("just text\n"), Err(YamlError::TopLevelNotMapping { at: 0 }));
        assert!(matches!(read("? [a, b]\n: c\n"), Err(YamlError::KeyNotScalar { .. })));
        assert!(matches!(read("a: !custom 1\n"), Err(YamlError::Tag { .. })));
        assert!(matches!(read("a: *nowhere\n"), Err(YamlError::Syntax { .. })));
        assert!(matches!(read("a: [1, 2\n"), Err(YamlError::Syntax { .. })));
    }

    #[test]
    fn an_empty_document_is_an_empty_block_of_keys() {
        for text in ["", "# only a comment\n"] {
            assert_eq!(read(text).expect("reads").as_mapping().map(<[_]>::len), Some(0), "{text:?}");
        }
    }
}
