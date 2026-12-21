//! The documentation search held to the questions people ask, over SQLFlow's own corpus: each question, the pages that
//! answer it, and the highest rank one of them may take. The test prints every rank and the set's hit@1, hit@3 and mean
//! reciprocal rank, so a change to the ranking shows what it moved, and fails on any question past its rank.
//!
//! A question an assistant asks passes the intent it judged; one typed into the editor's Search Docs passes none and the
//! question's own words decide. A product that adds pages holds its own questions to its composed index the same way.

use sqlflow_mcp::docs::DocsIndex;
use sqlflow_mcp::QueryIntent;

struct Case {
    question: &'static str,
    intent: Option<&'static str>,
    answers: &'static [&'static str],
    within: usize,
}

const fn case(question: &'static str, answers: &'static [&'static str], within: usize) -> Case {
    Case { question, intent: None, answers, within }
}

const fn asked(question: &'static str, intent: &'static str, answers: &'static [&'static str], within: usize) -> Case {
    Case { question, intent: Some(intent), answers, within }
}

const CASES: &[Case] = &[
    // How a part works.
    case("how does the two-step upsert work", &["concept-upsert-and-change-detection"], 1),
    case("what are lineage tiers", &["concept-lineage-tiers"], 1),
    case("what is the shadow catalog", &["concept-shadow-catalog"], 1),
    // Why it is this way. A page's keyword "why a report cannot be scheduled" meets the question worded with "can ... not".
    case("why are sql modules kept in the repository", &["wiki-sql-modules-kept-in-the-repository"], 3),
    case("why can a report not be scheduled", &["wiki-reports-are-documents-run-on-demand"], 1),
    case("decision to land every column as a string", &["wiki-string-first-landing"], 3),
    // Exactly what a verb or key takes.
    case("sqlflow run", &["cli-run"], 1),
    case("sqlflow lineage", &["cli-lineage"], 1),
    case("sqlflow db", &["cli-db"], 1),
    case("flowType ing", &["flow-ing"], 1),
    case("csv source options", &["source-type-csv"], 1),
    // A task walked through.
    case("how do I load a table incrementally", &["guide-incremental-and-backfill"], 3),
    case("show me an example of a report", &["guide-write-a-report"], 3),
    case("first flow tutorial", &["guide-getting-started"], 3),
    // Something fails.
    case("ManagedIdentityCredential authentication failed", &["cli-auth"], 3),
    // A word, a word form, a typo. A bare word lands on a page that explains it, not on the CLI verb of that name
    // (`sqlflow lineage` is the address of cli-lineage); SQLFlow has no one lineage overview, so any of its lineage
    // concepts and guides answers.
    case(
        "lineage",
        &[
            "concept-lineage-graph-and-plan",
            "concept-described-lineage",
            "concept-lineage-tiers",
            "guide-lineage-graph",
            "guide-lineage-demo",
        ],
        1,
    ),
    case("upserts", &["concept-upsert-and-change-detection"], 3),
    case("schedulle", &["flow-schedule"], 1),
    // The intent an assistant passes moves the kind of page that comes first.
    asked("report", "howto", &["guide-write-a-report"], 1),
    asked("report", "reference", &["flow-rpt"], 1),
    asked("report", "explain", &["concept-reports"], 1),
    asked("reports run on demand", "rationale", &["wiki-reports-are-documents-run-on-demand"], 1),
];

#[test]
fn every_question_finds_its_page_within_its_rank() {
    let index = DocsIndex::load();
    let mut ranks = Vec::new();
    let mut missed = Vec::new();
    for case in CASES {
        for answer in case.answers {
            assert!(index.get_meta(answer).is_some(), "{answer} is not a page of SQLFlow's corpus");
        }
        let intent = case.intent.map(|tag| QueryIntent::from_tag(tag).expect("a case names an intent by its tag"));
        let ranking = index.rank(case.question, None, intent, 50);
        let found: Vec<&str> = ranking.hits.iter().map(|hit| hit.meta.id.as_str()).collect();
        let rank = found.iter().position(|id| case.answers.contains(id)).map(|at| at + 1);
        println!(
            "{:>4}  {:<12} {:<55} {}",
            rank.map_or("-".to_string(), |r| r.to_string()),
            ranking.intent.tag(),
            case.question,
            found.iter().take(3).copied().collect::<Vec<_>>().join(", ")
        );
        if rank.is_none_or(|r| r > case.within) {
            missed.push(format!(
                "'{}' ranked {:?} at {}, not within {}: {:?}",
                case.question,
                case.answers,
                rank.map_or("none".to_string(), |r| r.to_string()),
                case.within,
                &found[..found.len().min(5)]
            ));
        }
        ranks.push(rank);
    }
    let count = ranks.len() as f64;
    let first = ranks.iter().filter(|r| **r == Some(1)).count();
    let third = ranks.iter().filter(|r| r.is_some_and(|r| r <= 3)).count();
    let reciprocal: f64 = ranks.iter().flatten().map(|r| 1.0 / *r as f64).sum::<f64>() / count;
    println!("{} questions: hit@1 {first}, hit@3 {third}, MRR {reciprocal:.3}", ranks.len());
    assert!(missed.is_empty(), "questions past their rank:\n{}", missed.join("\n"));
}
