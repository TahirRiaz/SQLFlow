//! What a question asks for: the kind of answer it wants (its intent) and what it is about (its topic).
//!
//! The analysis runs inside the search, the last step that sees the question whole: once it is reduced to terms, "show
//! me an example" or "why" is gone. An assistant that calls `search_docs` judges the intent better than these rules and
//! passes it; the rules serve every caller with no model in its path (the editor's Search Docs, the GUI). The cue lists
//! are plain English and name no product.

/// The kind of answer a question asks for. It weighs the pages of each kind (`DocKind`) and never filters them.
#[derive(Debug, Clone, Copy, PartialEq, Eq, Hash)]
pub enum QueryIntent {
    /// How a part works: "what is", "how does".
    Explain,
    /// Exactly what a verb, key, option or table takes and does: "syntax", "keys", "sqlflow run".
    Reference,
    /// A task walked through, with a complete example: "how do I", "example", "tutorial".
    Howto,
    /// Something fails: "error", "stuck", "does not work".
    Troubleshoot,
    /// Why it is this way: "why", "decision", "instead of".
    Rationale,
    /// None of the above.
    General,
}

impl QueryIntent {
    /// Every intent, in the order of [`QueryIntent::TAGS`].
    pub const ALL: [QueryIntent; 6] = [
        QueryIntent::Explain,
        QueryIntent::Reference,
        QueryIntent::Howto,
        QueryIntent::Troubleshoot,
        QueryIntent::Rationale,
        QueryIntent::General,
    ];

    /// The names an intent is written with, as a caller passes it.
    pub const TAGS: [&'static str; 6] = ["explain", "reference", "howto", "troubleshoot", "rationale", "general"];

    pub fn tag(self) -> &'static str {
        match self {
            QueryIntent::Explain => "explain",
            QueryIntent::Reference => "reference",
            QueryIntent::Howto => "howto",
            QueryIntent::Troubleshoot => "troubleshoot",
            QueryIntent::Rationale => "rationale",
            QueryIntent::General => "general",
        }
    }

    /// The intent a tag names, in any case and with surrounding space; none for any other text.
    pub fn from_tag(tag: &str) -> Option<QueryIntent> {
        let tag = tag.trim();
        QueryIntent::ALL.into_iter().find(|intent| intent.tag().eq_ignore_ascii_case(tag))
    }
}

/// Words that ask for a task walked through, or an example of one.
const HOWTO: &[&str] = &[
    "example", "examples", "sample", "samples", "show me", "tutorial", "how do i", "how to", "how can i", "step by step",
    "walk me through", "walkthrough", "end to end", "set up", "write a", "write an",
];

/// Words that say something fails. They stay in the topic: runbooks and error pages are written with them.
const TROUBLESHOOT: &[&str] = &[
    "error", "errors", "fail", "fails", "failed", "failing", "failure", "not working", "does not work", "do not work",
    "stuck", "wrong", "slow", "timeout", "timed out", "exception", "unable", "broken", "troubleshoot",
];

/// Words that say something fails unless the question asks why it is so: "I can not connect" is trouble, "why can a
/// report not be scheduled" asks for the reason. A contraction is read as its words ("can't" as "can not").
const NEGATED: &[&str] = &["can not", "will not"];

/// Words that ask exactly what something takes.
const REFERENCE: &[&str] = &[
    "syntax", "key", "keys", "option", "options", "parameter", "parameters", "argument", "arguments", "flag", "flags",
    "flowtype", "documenttype", "verb",
];

/// Words that ask why it is this way. A question that starts with "why" asks it too, unless it names a failure.
const RATIONALE: &[&str] = &[
    "decision", "decided", "rationale", "rejected", "alternative", "alternatives", "trade-off", "tradeoff", "instead of",
    "chosen",
];

/// Words that ask how a part works.
const EXPLAIN: &[&str] = &[
    "what is", "what are", "what does", "how does", "how is", "explain", "difference", "versus", "vs", "compare",
    "concept", "overview", "when should", "when to use", "understand", "mean", "meaning",
];

/// Words that only say what kind of answer is wanted: they leave the topic.
const KIND_WORDS: &[&str] = &[
    "example", "examples", "sample", "samples", "show", "tutorial", "syntax", "key", "keys", "option", "options",
    "parameter", "parameters", "argument", "arguments", "flag", "flags", "explain", "overview", "concept", "decision",
    "rationale",
];

/// Words that carry no subject: they leave the topic.
const FILLER: &[&str] = &[
    "a", "an", "the", "of", "me", "my", "i", "we", "you", "your", "can", "could", "would", "should", "please", "do",
    "does", "did", "how", "what", "why", "when", "which", "there", "it", "this", "that", "about", "is", "are", "was",
    "were", "be", "to", "in", "on", "for", "with", "and", "or", "by", "from", "as", "at",
];

/// The most words of a question the analysis reads; the rest of a pasted text is left out.
pub(crate) const MAX_WORDS: usize = 64;

/// A question as the analysis reads it.
#[derive(Debug, Clone, PartialEq, Eq)]
pub(crate) struct Analysis {
    /// The intent its words ask for, `General` when none do.
    pub intent: QueryIntent,
    /// The question without filler and without the words that only name the kind of answer, lower-cased; the whole
    /// question when nothing else is left.
    pub topic: String,
}

/// The words of a question, lower-cased, any punctuation but an apostrophe inside a word a break, and a negation read as
/// its words ("cannot" and "can't" as "can not", "doesn't" as "does not"), so a question and a page that word it
/// differently meet.
pub(crate) fn question_words(text: &str) -> Vec<String> {
    let mut words = Vec::new();
    let mut current = String::new();
    for c in text.chars().map(|c| if c == '\u{2019}' { '\'' } else { c }) {
        if c.is_alphanumeric() || c == '_' || c == '\'' {
            current.extend(c.to_lowercase());
        } else if !current.is_empty() {
            push_word(&mut words, &mut current);
        }
        if words.len() >= MAX_WORDS {
            words.truncate(MAX_WORDS);
            return words;
        }
    }
    if !current.is_empty() {
        push_word(&mut words, &mut current);
    }
    words.truncate(MAX_WORDS);
    words
}

fn push_word(words: &mut Vec<String>, current: &mut String) {
    let word = current.trim_matches('\'');
    let (first, negated) = match word {
        "cannot" | "can't" => ("can", true),
        "won't" => ("will", true),
        "shan't" => ("shall", true),
        _ => match word.strip_suffix("n't") {
            Some(stem) if !stem.is_empty() => (stem, true),
            _ => (word, false),
        },
    };
    if !first.is_empty() {
        words.push(first.to_string());
        if negated {
            words.push("not".to_string());
        }
    }
    current.clear();
}

/// Reads a question: what it asks for and what it is about.
pub(crate) fn analyse(question: &str) -> Analysis {
    let words = question_words(question);
    let spaced = format!(" {} ", words.join(" "));
    let says = |cues: &[&str]| cues.iter().any(|cue| spaced.contains(&format!(" {cue} ")));
    let first = words.first().map(String::as_str);

    let intent = if says(HOWTO) {
        QueryIntent::Howto
    } else if says(TROUBLESHOOT) || (first != Some("why") && says(NEGATED)) {
        QueryIntent::Troubleshoot
    } else if says(REFERENCE) || first == Some("sqlflow") || names_a_key(question) {
        QueryIntent::Reference
    } else if says(RATIONALE) || first == Some("why") {
        QueryIntent::Rationale
    } else if says(EXPLAIN) || (first == Some("how") && words.get(1).is_some_and(|w| w == "do") && says(&["work", "works"])) {
        QueryIntent::Explain
    } else {
        QueryIntent::General
    };

    Analysis { intent, topic: topic(&words) }
}

/// A text normalised as a question's topic is, so that a page's addresses, name and keyword phrases compare with it.
pub(crate) fn topic_of(text: &str) -> String {
    topic(&question_words(text))
}

fn topic(words: &[String]) -> String {
    let kept: Vec<&str> = words
        .iter()
        .map(String::as_str)
        .filter(|w| !FILLER.contains(w) && !KIND_WORDS.contains(w))
        .collect();
    if kept.is_empty() { words.join(" ") } else { kept.join(" ") }
}

/// Whether a question names a key as a document writes it: a `$` key, or a dotted path such as
/// `load.mode`, whose every part is two characters or more so that "e.g." is not one.
fn names_a_key(question: &str) -> bool {
    question.split_whitespace().any(|token| {
        let token = token.trim_matches(|c: char| !(c.is_alphanumeric() || c == '$' || c == '_' || c == '<' || c == '>'));
        if token.starts_with('$') && token.chars().nth(1).is_some_and(char::is_alphabetic) {
            return true;
        }
        let parts: Vec<&str> = token.split('.').collect();
        parts.len() >= 2
            && parts.iter().all(|part| {
                let part = part.trim_end_matches("[]");
                part.chars().count() >= 2
                    && part.chars().next().is_some_and(|c| c.is_alphabetic() || c == '$' || c == '_' || c == '<')
                    && part.chars().all(|c| c.is_alphanumeric() || c == '$' || c == '_' || c == '<' || c == '>')
            })
    })
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn each_rule_reads_the_intent_its_words_ask_for() {
        let cases: &[(&str, QueryIntent)] = &[
            ("show me an example of a report", QueryIntent::Howto),
            ("how do I load a table incrementally", QueryIntent::Howto),
            ("first flow tutorial", QueryIntent::Howto),
            ("why did my run fail", QueryIntent::Troubleshoot),
            ("run stuck in the queue", QueryIntent::Troubleshoot),
            ("the run doesn't work", QueryIntent::Troubleshoot),
            ("withheld rows will not land", QueryIntent::Troubleshoot),
            ("withheld rows won't land", QueryIntent::Troubleshoot),
            ("I can't connect to the control plane", QueryIntent::Troubleshoot),
            ("why a report cannot be scheduled", QueryIntent::Rationale),
            ("why can a report not be scheduled", QueryIntent::Rationale),
            ("flowType ing keys", QueryIntent::Reference),
            ("csv source options", QueryIntent::Reference),
            ("sqlflow run", QueryIntent::Reference),
            ("$see", QueryIntent::Reference),
            ("what does load.mode take", QueryIntent::Reference),
            ("why are sql modules kept in the repository", QueryIntent::Rationale),
            ("decision to land every column as a string", QueryIntent::Rationale),
            ("why is a filter applied instead of a view", QueryIntent::Rationale),
            ("what is the shadow catalog", QueryIntent::Explain),
            ("how does change detection work", QueryIntent::Explain),
            ("how do lookups work", QueryIntent::Explain),
            ("lineage", QueryIntent::General),
            ("systemColumns", QueryIntent::General),
            ("the catalog, e.g. its tables", QueryIntent::General),
        ];
        let wrong: Vec<String> = cases
            .iter()
            .filter(|(question, intent)| analyse(question).intent != *intent)
            .map(|(question, intent)| format!("'{question}' read as {:?}, not {intent:?}", analyse(question).intent))
            .collect();
        assert!(wrong.is_empty(), "{}", wrong.join("\n"));
    }

    #[test]
    fn the_topic_keeps_what_the_question_is_about() {
        let cases: &[(&str, &str)] = &[
            ("what is the shadow catalog", "shadow catalog"),
            ("show me an example of a report", "report"),
            ("flowType ing keys", "flowtype ing"),
            ("why did my run fail", "run fail"),
            ("withheld rows will not land", "withheld rows will not land"),
            ("sqlflow run", "sqlflow run"),
            ("What is it?", "what is it"),
            ("show me an example", "show me an example"),
            ("\u{2018}Doesn\u{2019}t\u{2019} work", "not work"),
            ("why a report cannot be scheduled", "report not scheduled"),
            ("why can a report not be scheduled", "report not scheduled"),
        ];
        for (question, topic) in cases {
            assert_eq!(analyse(question).topic, *topic, "the topic of '{question}'");
        }
    }

    #[test]
    fn a_negation_is_read_as_its_words() {
        assert_eq!(question_words("cannot can't won't isn't don't"), ["can", "not", "can", "not", "will", "not", "is", "not", "do", "not"]);
        assert_eq!(question_words("n't 'quoted' o'brien"), ["n't", "quoted", "o'brien"]);
    }

    #[test]
    fn a_tag_names_its_intent_in_any_case() {
        for intent in QueryIntent::ALL {
            assert_eq!(QueryIntent::from_tag(intent.tag()), Some(intent));
            assert_eq!(QueryIntent::from_tag(&format!(" {} ", intent.tag().to_uppercase())), Some(intent));
        }
        assert_eq!(QueryIntent::TAGS, QueryIntent::ALL.map(QueryIntent::tag));
        assert_eq!(QueryIntent::from_tag("examples"), None);
        assert_eq!(QueryIntent::from_tag(""), None);
    }

    #[test]
    fn a_long_question_is_read_to_its_first_words() {
        let pasted = "word ".repeat(10_000);
        assert_eq!(question_words(&pasted).len(), MAX_WORDS);
        assert!(question_words("").is_empty());
        assert!(question_words("?! ... --").is_empty());
        assert_eq!(question_words("Ærø søknad"), ["ærø", "søknad"]);
    }
}
