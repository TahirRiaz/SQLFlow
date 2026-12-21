//! The ranking of the documentation: a stemmed BM25 over each page's title, keywords, summary and text, a page's exact
//! addresses and keyword phrases, and the weight of its kind for the kind of answer a question asks for.
//!
//! A [`Ranker`] is built once from the pages of a composed index and never changes: every search reads it and keeps its
//! working state in its own locals, so any number of sessions search one index at the same time. Scores are summed in a
//! fixed order (the question's terms as written, the fields in [`FIELDS`] order), so a question gives the same order on
//! every run and thread.

use std::collections::HashMap;

use rust_stemmers::{Algorithm, Stemmer};

use super::query::{self, QueryIntent};
use super::{DocKind, DocMeta, ON_REQUEST_TYPES};

/// The fields a page is searched on, and how much a word in each counts: a word of the title says most about what a
/// page is about, one of its text least.
const FIELDS: usize = 4;
const BOOSTS: [f64; FIELDS] = [4.0, 3.0, 1.5, 0.4];

/// BM25's saturation of a word repeated in a field, and how much a field's length normalises its counts.
const K1: f64 = 1.2;
const B: f64 = 0.75;

/// Added when the topic is a page's address: its id, `sqlflow <verb>` for a CLI page, `flowtype <kind>` for the page of
/// a document kind's root, or a key path the page documents.
const ADDRESS_BONUS: f64 = 30.0;
/// Added when the topic is a page's name: its id without the corpus and type prefixes (`shadow catalog` for
/// `concept-shadow-catalog`).
const NAME_BONUS: f64 = 10.0;
/// Added for each keyword of two or more words whose every word the question holds, for at most [`MAX_PHRASES`] of a
/// page's keywords: the phrases a page's author wrote for the questions it answers.
const PHRASE_BONUS: f64 = 8.0;
const MAX_PHRASES: usize = 2;

/// The shortest word a typo correction replaces: a shorter one is too often a real word of another meaning.
const MIN_CORRECTED_CHARS: usize = 4;

/// The words of a page's id that name its corpus or type, before its name (`concept` in `concept-lineage-tiers`).
const TYPE_WORDS: &[&str] =
    &["cli", "concept", "flow", "guide", "source", "table", "wiki", "c4", "map", "pattern", "decision", "narrative", "incident"];

/// How much a page of each kind counts for each intent, in [`DocKind::ALL`] order. A weight never filters: a strong match
/// of a low weight still appears.
pub(super) fn weights(intent: QueryIntent) -> [f64; 4] {
    match intent {
        //                             reference concept guide rationale
        QueryIntent::Explain => [1.2, 3.0, 1.2, 1.5],
        QueryIntent::Reference => [3.0, 1.0, 0.8, 0.4],
        QueryIntent::Howto => [1.0, 1.0, 3.0, 0.6],
        QueryIntent::Troubleshoot => [1.5, 1.5, 2.5, 0.6],
        QueryIntent::Rationale => [0.6, 1.2, 0.6, 3.0],
        QueryIntent::General => [1.2, 1.5, 1.5, 0.5],
    }
}

fn weight(intent: QueryIntent, kind: DocKind) -> f64 {
    weights(intent)[kind as usize]
}

/// The pages a term occurs in, and how often in each field.
struct Posting {
    doc: u32,
    counts: [u32; FIELDS],
}

/// The ranking data of a composed index.
pub(super) struct Ranker {
    stemmer: Stemmer,
    /// Each stemmed term's id.
    terms: HashMap<String, u32>,
    /// By term id: the pages holding it, in page order.
    postings: Vec<Vec<Posting>>,
    /// By page: the number of terms in each field.
    lengths: Vec<[u32; FIELDS]>,
    /// The average of `lengths` per field.
    average: [f64; FIELDS],
    /// By page: its kind.
    kinds: Vec<DocKind>,
    /// A normalised address, and the pages it is the address of.
    addresses: HashMap<String, Vec<u32>>,
    /// A normalised page name, and the pages it names.
    names: HashMap<String, Vec<u32>>,
    /// By page: its keywords of two or more terms, each as its sorted term ids.
    phrases: Vec<Vec<Vec<u32>>>,
    /// The words of titles, keywords and summaries a typo is corrected to, with the number of pages holding each,
    /// sorted by word.
    vocabulary: Vec<(String, u32)>,
}

/// A question ranked: the intent it was ranked for, its topic, and every page it matched with its score, best first.
pub(super) struct Ranked {
    pub intent: QueryIntent,
    pub topic: String,
    pub hits: Vec<(usize, f64)>,
}

impl Ranker {
    /// Indexes the pages. `body` gives a page's text by its id.
    pub fn build<'a>(docs: &[DocMeta], body: impl Fn(&str) -> &'a str) -> Ranker {
        let stemmer = Stemmer::create(Algorithm::English);
        let mut terms: HashMap<String, u32> = HashMap::new();
        let mut postings: Vec<Vec<Posting>> = Vec::new();
        // A word seen before maps to its term without stemming it again: a page's text repeats most of its words.
        let mut seen: HashMap<String, u32> = HashMap::new();
        let mut lengths = Vec::with_capacity(docs.len());
        let mut kinds = Vec::with_capacity(docs.len());
        let mut addresses: HashMap<String, Vec<u32>> = HashMap::new();
        let mut names: HashMap<String, Vec<u32>> = HashMap::new();
        let mut phrases = Vec::with_capacity(docs.len());
        let mut vocabulary: HashMap<String, u32> = HashMap::new();

        let mut intern = |word: &str, terms: &mut HashMap<String, u32>, postings: &mut Vec<Vec<Posting>>| -> u32 {
            if let Some(&id) = seen.get(word) {
                return id;
            }
            let stem = stemmer.stem(word).into_owned();
            let id = match terms.get(&stem) {
                Some(&id) => id,
                None => {
                    let id = u32::try_from(postings.len()).expect("fewer than 2^32 terms");
                    terms.insert(stem, id);
                    postings.push(Vec::new());
                    id
                }
            };
            seen.insert(word.to_string(), id);
            id
        };

        for (position, doc) in docs.iter().enumerate() {
            let number = u32::try_from(position).expect("fewer than 2^32 pages");
            let keywords = doc.keywords.join(" \n ");
            let fields: [&str; FIELDS] =
                [doc.title.as_str(), keywords.as_str(), doc.summary.as_str(), without_frontmatter(body(&doc.id))];
            let mut counts: HashMap<u32, [u32; FIELDS]> = HashMap::new();
            let mut length = [0u32; FIELDS];
            for (field, text) in fields.iter().enumerate() {
                for word in term_words(text) {
                    let id = intern(&word, &mut terms, &mut postings);
                    counts.entry(id).or_insert([0; FIELDS])[field] += 1;
                    length[field] += 1;
                }
            }
            // Each term's list gets this page once, so every list stays in page order whatever order the map gives.
            for (id, field_counts) in counts {
                postings[id as usize].push(Posting { doc: number, counts: field_counts });
            }
            lengths.push(length);
            kinds.push(DocKind::of_type(&doc.doc_type).expect(
                "every indexed page has a type with a kind: DocsIndex::load checks SQLFlow's pages, DocsIndex::add a module's",
            ));

            for address in page_addresses(doc) {
                let list = addresses.entry(address).or_default();
                if !list.contains(&number) {
                    list.push(number);
                }
            }
            // A CLI verb's page is addressed as `sqlflow <verb>`; by its name alone, "lineage" would mean the verb.
            if doc.cli_command.is_none() {
                if let Some(name) = page_name(&doc.id) {
                    names.entry(name).or_default().push(number);
                }
            }

            let mut own: Vec<Vec<u32>> = Vec::new();
            for keyword in &doc.keywords {
                let mut ids: Vec<u32> = term_words(&query::topic_of(keyword))
                    .iter()
                    .map(|word| intern(word, &mut terms, &mut postings))
                    .collect();
                ids.sort_unstable();
                ids.dedup();
                if ids.len() >= 2 && !own.contains(&ids) {
                    own.push(ids);
                }
            }
            phrases.push(own);

            let mut words: Vec<String> = [doc.title.as_str(), keywords.as_str(), doc.summary.as_str()]
                .iter()
                .flat_map(|text| term_words(text))
                .filter(|word| word.chars().count() >= MIN_CORRECTED_CHARS)
                .collect();
            words.sort_unstable();
            words.dedup();
            for word in words {
                *vocabulary.entry(word).or_insert(0) += 1;
            }
        }

        let pages = docs.len().max(1) as f64;
        let mut average = [0.0; FIELDS];
        for (field, slot) in average.iter_mut().enumerate() {
            *slot = lengths.iter().map(|l| f64::from(l[field])).sum::<f64>() / pages;
        }
        let mut vocabulary: Vec<(String, u32)> = vocabulary.into_iter().collect();
        vocabulary.sort_unstable_by(|a, b| a.0.cmp(&b.0));

        Ranker { stemmer, terms, postings, lengths, average, kinds, addresses, names, phrases, vocabulary }
    }

    /// The kind of a page, by its position in the index.
    pub fn kind(&self, doc: usize) -> DocKind {
        self.kinds[doc]
    }

    /// Ranks every page the type filter lets through for a question. `intent` is the caller's; without one the
    /// question's words decide it.
    pub fn rank(&self, docs: &[DocMeta], question: &str, doc_type: Option<&str>, intent: Option<QueryIntent>) -> Ranked {
        let analysis = query::analyse(question);
        let named = self.addresses.get(&analysis.topic).map(Vec::as_slice).unwrap_or(&[]);
        let by_name = self.names.get(&analysis.topic).map(Vec::as_slice).unwrap_or(&[]);
        let intent = intent.unwrap_or(if analysis.intent == QueryIntent::General && !named.is_empty() {
            QueryIntent::Reference
        } else {
            analysis.intent
        });

        let mut ids: Vec<u32> = Vec::new();
        for word in term_words(&analysis.topic) {
            if let Some(id) = self.term(&word) {
                if !ids.contains(&id) {
                    ids.push(id);
                }
            }
        }

        let pages = self.lengths.len();
        let mut scores = vec![0.0f64; pages];
        let mut matched = vec![false; pages];
        let total = pages as f64;
        for &id in &ids {
            let list = &self.postings[id as usize];
            let frequency = list.len() as f64;
            let idf = (1.0 + (total - frequency + 0.5) / (frequency + 0.5)).ln();
            for posting in list {
                let doc = posting.doc as usize;
                let mut sum = 0.0;
                for field in 0..FIELDS {
                    let count = f64::from(posting.counts[field]);
                    if count > 0.0 {
                        let norm = 1.0 - B + B * f64::from(self.lengths[doc][field]) / self.average[field];
                        sum += BOOSTS[field] * count * (K1 + 1.0) / (count + K1 * norm);
                    }
                }
                scores[doc] += idf * sum;
                matched[doc] = true;
            }
        }

        let mut asked = ids.clone();
        asked.sort_unstable();
        for (doc, own) in self.phrases.iter().enumerate() {
            let held = own.iter().filter(|phrase| phrase.iter().all(|t| asked.binary_search(t).is_ok())).count();
            if held > 0 {
                scores[doc] += PHRASE_BONUS * held.min(MAX_PHRASES) as f64;
                matched[doc] = true;
            }
        }
        for &doc in named {
            scores[doc as usize] += ADDRESS_BONUS;
            matched[doc as usize] = true;
        }
        for &doc in by_name {
            scores[doc as usize] += NAME_BONUS;
            matched[doc as usize] = true;
        }

        let mut hits: Vec<(usize, f64)> = (0..pages)
            .filter(|&doc| matched[doc] && passes(&docs[doc], doc_type))
            .map(|doc| (doc, scores[doc] * weight(intent, self.kinds[doc])))
            .collect();
        hits.sort_by(|a, b| b.1.total_cmp(&a.1).then_with(|| docs[a.0].id.cmp(&docs[b.0].id)));
        Ranked { intent, topic: analysis.topic, hits }
    }

    /// The question with each word no page holds replaced by the word one edit from it that the most pages hold in
    /// their titles, keywords and summaries; none when no word changes.
    pub fn correct(&self, question: &str) -> Option<String> {
        let words = query::question_words(question);
        let mut changed = false;
        let fixed: Vec<String> = words
            .iter()
            .map(|word| {
                if word.chars().count() < MIN_CORRECTED_CHARS || self.knows(word) {
                    return word.clone();
                }
                match self.nearest(word) {
                    Some(near) => {
                        changed = true;
                        near.to_string()
                    }
                    None => word.clone(),
                }
            })
            .collect();
        changed.then(|| fixed.join(" "))
    }

    fn knows(&self, word: &str) -> bool {
        let parts = term_words(word);
        !parts.is_empty() && parts.iter().all(|part| self.term(part).is_some())
    }

    fn nearest(&self, word: &str) -> Option<&str> {
        let mut best: Option<(&str, u32)> = None;
        for (candidate, pages) in &self.vocabulary {
            if one_edit_apart(word, candidate) && best.is_none_or(|(_, most)| *pages > most) {
                best = Some((candidate.as_str(), *pages));
            }
        }
        best.map(|(candidate, _)| candidate)
    }

    fn term(&self, word: &str) -> Option<u32> {
        self.terms.get(self.stemmer.stem(word).as_ref()).copied()
    }
}

/// Whether a type filter lets a page through: a filter names its type; without one, every page but those of the types
/// searched only on request.
fn passes(doc: &DocMeta, doc_type: Option<&str>) -> bool {
    match doc_type {
        Some(wanted) => doc.doc_type.eq_ignore_ascii_case(wanted),
        None => !ON_REQUEST_TYPES.iter().any(|t| doc.doc_type.eq_ignore_ascii_case(t)),
    }
}

/// The words of a text as the index holds them: lower-cased, split at anything but a letter, a digit or `_`.
pub(super) fn term_words(text: &str) -> Vec<String> {
    let mut words = Vec::new();
    let mut current = String::new();
    for c in text.chars() {
        if c.is_alphanumeric() || c == '_' {
            current.extend(c.to_lowercase());
        } else if !current.is_empty() {
            words.push(std::mem::take(&mut current));
        }
    }
    if !current.is_empty() {
        words.push(current);
    }
    words
}

/// A page's text without its frontmatter, which repeats its title, keywords and summary and lists the code it was
/// checked against.
fn without_frontmatter(body: &str) -> &str {
    let Some(rest) = body.strip_prefix("---\r\n").or_else(|| body.strip_prefix("---\n")) else {
        return body;
    };
    let mut from = 0;
    loop {
        let line = &rest[from..];
        if let Some(after) = line.strip_prefix("---") {
            if after.is_empty() {
                return "";
            }
            if let Some(text) = after.strip_prefix("\r\n").or_else(|| after.strip_prefix('\n')) {
                return text;
            }
        }
        match line.find('\n') {
            Some(end) => from += end + 1,
            None => return body,
        }
    }
}

/// The addresses of a page, each normalised as a question's topic is: its id, `sqlflow <verb>` for the CLI verb it
/// documents, `flowtype <kind>` and `<kind> flow` (or `documenttype <kind>` and `<kind> document`) for a document kind
/// whose root it documents, and each key path it documents.
fn page_addresses(doc: &DocMeta) -> Vec<String> {
    let mut addresses = vec![query::topic_of(&doc.id)];
    if let Some(command) = doc.cli_command.as_deref() {
        let verb = cli_verb(command);
        if !verb.is_empty() {
            addresses.push(query::topic_of(&format!("sqlflow {verb}")));
        }
    }
    for key in &doc.yaml_keys {
        if key.path.is_empty() {
            for kind in &key.flow_types {
                addresses.push(query::topic_of(&format!("flowType {kind}")));
                addresses.push(query::topic_of(&format!("{kind} flow")));
            }
            for kind in &key.document_types {
                addresses.push(query::topic_of(&format!("documentType {kind}")));
                addresses.push(query::topic_of(&format!("{kind} document")));
            }
        } else {
            let named: Vec<&str> = key
                .path
                .split('.')
                .map(|segment| segment.trim_end_matches("[]").trim_start_matches('$'))
                .filter(|segment| !segment.starts_with('<'))
                .collect();
            let address = query::topic_of(&named.join(" "));
            if !address.is_empty() {
                addresses.push(address);
            }
        }
    }
    addresses.retain(|address| !address.is_empty());
    addresses.sort_unstable();
    addresses.dedup();
    addresses
}

/// The verb a `cliCommand` names: its words after `sqlflow` up to the first placeholder or option.
fn cli_verb(command: &str) -> String {
    let mut words = Vec::new();
    for (position, token) in command.split_whitespace().enumerate() {
        if position == 0 && token.eq_ignore_ascii_case("sqlflow") {
            continue;
        }
        if token.starts_with(['<', '[', '-', '{', '(', '|']) {
            break;
        }
        words.push(token);
    }
    words.join(" ")
}

/// A page's name: its id after the word naming its type (and a decision's number), normalised as a topic.
fn page_name(id: &str) -> Option<String> {
    let segments: Vec<&str> = id.split('-').collect();
    let at = segments.iter().take(3).position(|s| TYPE_WORDS.iter().any(|t| s.eq_ignore_ascii_case(t)))?;
    let mut rest = &segments[at + 1..];
    if segments[at].eq_ignore_ascii_case("source") && rest.first().is_some_and(|s| s.eq_ignore_ascii_case("type")) {
        rest = &rest[1..];
    }
    if rest.first().is_some_and(|s| !s.is_empty() && s.chars().all(|c| c.is_ascii_digit())) {
        rest = &rest[1..];
    }
    let name = query::topic_of(&rest.join(" "));
    (!name.is_empty()).then_some(name)
}

/// Whether one insertion, deletion or substitution turns one word into the other.
fn one_edit_apart(a: &str, b: &str) -> bool {
    let a: Vec<char> = a.chars().collect();
    let b: Vec<char> = b.chars().collect();
    let (short, long) = if a.len() <= b.len() { (&a, &b) } else { (&b, &a) };
    match long.len() - short.len() {
        0 => short.iter().zip(long.iter()).filter(|(x, y)| x != y).count() == 1,
        1 => {
            let start = short.iter().zip(long.iter()).take_while(|(x, y)| x == y).count();
            short[start..] == long[start + 1..]
        }
        _ => false,
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn a_word_is_one_edit_from_its_typos() {
        assert!(one_edit_apart("catlog", "catalog"));
        assert!(one_edit_apart("catalog", "catlog"));
        assert!(one_edit_apart("vacum", "vacuum"));
        assert!(one_edit_apart("catalug", "catalog"));
        assert!(!one_edit_apart("catalog", "catalog"));
        assert!(!one_edit_apart("ctlg", "catalog"));
        assert!(one_edit_apart("søknad", "søknád"));
    }

    #[test]
    fn a_page_is_named_by_its_id_after_its_type() {
        assert_eq!(page_name("concept-lineage-tiers").as_deref(), Some("lineage tiers"));
        assert_eq!(page_name("source-type-csv").as_deref(), Some("csv"));
        assert_eq!(page_name("wiki-sql-modules-kept-in-the-repository").as_deref(), Some("sql modules kept repository"));
        assert_eq!(page_name("product-wiki-0012-shared-target-watermarks").as_deref(), Some("shared target watermarks"));
        assert_eq!(page_name("product-concept-shadow-catalog").as_deref(), Some("shadow catalog"));
        assert_eq!(page_name("cli-run").as_deref(), Some("run"));
        assert_eq!(page_name("readme"), None);
        assert_eq!(page_name("concept"), None);
    }

    #[test]
    fn a_cli_verb_is_read_up_to_its_first_placeholder_or_option() {
        assert_eq!(cli_verb("run"), "run");
        assert_eq!(cli_verb("template register"), "template register");
        assert_eq!(cli_verb("sqlflow db <migrate|sync|status> [path] [--db <conn-ref>]"), "db");
        assert_eq!(cli_verb("sqlflow --help"), "");
    }

    #[test]
    fn the_frontmatter_is_left_out_of_a_page_text() {
        assert_eq!(without_frontmatter("---\nid: a\ntitle: A\n---\n# A\ntext"), "# A\ntext");
        assert_eq!(without_frontmatter("---\r\nid: a\r\n---\r\n# A"), "# A");
        assert_eq!(without_frontmatter("---\nid: a\n---"), "");
        assert_eq!(without_frontmatter("# A\n---\ntext"), "# A\n---\ntext");
        assert_eq!(without_frontmatter("---\nnever closed"), "---\nnever closed");
    }

    #[test]
    fn words_are_split_at_anything_but_letters_digits_and_underscores() {
        assert_eq!(term_words("systemColumns, load.mode $see"), ["systemcolumns", "load", "mode", "see"]);
        assert_eq!(term_words("a_b-c"), ["a_b", "c"]);
        assert!(term_words("").is_empty());
    }

    #[test]
    fn every_intent_weighs_every_kind() {
        for intent in QueryIntent::ALL {
            let row = weights(intent);
            assert!(row.iter().all(|w| *w > 0.0), "{intent:?} filters a kind out: a weight never filters");
        }
        // Each intent favours the kind that answers it.
        assert_eq!(weight(QueryIntent::Explain, DocKind::Concept), 3.0);
        assert_eq!(weight(QueryIntent::Reference, DocKind::Reference), 3.0);
        assert_eq!(weight(QueryIntent::Howto, DocKind::Guide), 3.0);
        assert_eq!(weight(QueryIntent::Rationale, DocKind::Rationale), 3.0);
    }
}
