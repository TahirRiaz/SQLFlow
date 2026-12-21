---
id: wiki-doc-search-ranks-by-the-answer-asked-for
title: "The documentation search ranks by the kind of answer a question asks for"
type: decision
summary: "Why search_docs reads a question's intent as well as its words, weighs a page by its type's kind, ranks a stemmed BM25 over page text, and why a key's page depends on the document's kind."
keywords:
  - search_docs
  - documentation search
  - doc search ranking
  - query intent
  - intent
  - page kind
  - BM25
  - stemming
  - keyword phrases
  - typo correction
  - get_doc_by_yaml_path
  - yamlKeys
  - yamlPath grammar
  - Open Docs for Key
  - thread safety
sourceRefs:
  - tools/sqlflow-mcp/src/docs.rs
  - tools/sqlflow-mcp/src/docs/query.rs
  - tools/sqlflow-mcp/src/docs/rank.rs
  - tools/sqlflow-mcp/src/server.rs
  - tools/sqlflow-mcp/tests/search_ranking.rs
  - tools/sqlflow-mcp/tests/host_module.rs
  - docs/reference/build_manifest.py
  - tools/sqlflow-vscode/src/docs/docs.ts
  - tools/sqlflow-vscode/src/docs/keyLookup.ts
related:
  - wiki-the-mcp-server-is-the-assistants-one-definition
updated: 2026-12-21
---

# The documentation search ranks by the kind of answer a question asks for

`search_docs` answers an assistant that grounds itself in the documentation before it answers, the editor's Search
Docs, and the GUI's "Search the documentation". Until 2026-12-21 it scored a page by whether the words of a question
occurred, as substrings, in the page's title, keywords and summary. What the reference README says the tools do now is in
its manifest section; this page records why.

## What was wrong

Measured on a product's composed corpus of about 500 pages (SQLFlow's beside the product's own) with a replica of the old
scorer that passed every question its tests asked:

- A short word is a substring of nearly every title: "a" and "i" scored on 422 of the 497 pages, "the" on 373, so a
  question's wording outweighed its subject.
- Every word counted the same, however many pages held it, and ties, which an integer score makes common, went to the
  page whose id sorts first.
- A page's text was never read: a key documented only in a page's text found nothing.
- A substring finds "upsert" in "upserts" but never "upserts" in "upsert".
- The exact-id bonus could not fire: every id holds a hyphen and the tokenizer split on hyphens. Nothing matched a CLI
  verb either, so "sqlflow run" did not put `cli-run` in its first six.
- The kind of answer was ignored: for "show me an example of a report" a guide counted for no more than any page that
  held the words, and wiki decisions competed with reference pages on every question.
- 73 of the 99 `yamlPath` values were not one plain path (`load / matchKeys / change / systemColumns (flowType: ing)`),
  so `get_doc_by_yaml_path` and the editor's Open Docs for Key, which matched the value exactly or as a dotted prefix,
  reached a quarter of the pages that document a key; where two pages claimed a key, the first loaded won.

## What was decided

- **A page's kind comes from its type,** no new field: reference (cli-command, flow-reference, source-type, table),
  concept, guide (guide, pattern) and rationale (decision, narrative, incident, map). A type with no kind is refused by
  `build_manifest.py` and by `DocsIndex::add`, so a page cannot slip out of the weighting.
- **The search reads what a question asks for** (`docs/query.rs`): explain, reference, howto, troubleshoot, rationale or
  general, and its topic, the question without filler and without the words that only name the kind of answer. The
  question is classified inside the search because it is the last step that sees it whole.
- **The assistant's intent overrides the rules.** It already turns the person's words into SQLFlow's terms before it
  searches, judges intent better than any word list, and costs nothing more to pass it. The instructions route every
  intent, and a test fails when one is added without its route. The rules serve the editor and the GUI.
- **No model call inside the search.** The index is embedded and works offline; a call per search would add latency and
  a network dependency, and the same question would rank differently from one run to the next.
- **Intent weighs, never filters.** Score is the text match times the weight of the page's kind for the intent, so a
  strong match of another kind still shows. Only the type filter and `ON_REQUEST_TYPES` filter.
- **A stemmed BM25 in the process, not a search engine crate or embeddings.** About 500 pages and 6.7 MB of text are small
  for BM25 in memory; the only dependency added is the Snowball stemmer. A page is searched on its title, keywords,
  summary and text, each with its own weight, and a question that is a page's address (`sqlflow run`, `flowtype ing`, a
  key path) or its name lifts that page.
- **The vocabulary lives on the pages.** A keyword of several words is matched as a phrase, so the phrase a person asks
  with, written by the page's author, brings the page up. A synonym table in code would serve one surface and drift from
  the pages; keywords serve every surface and grow with the content. Stemming joins most forms of a word, not
  all of them (Snowball stems "failure" to "failur" and "failed" to "fail"), so a page carries the phrases its readers
  ask with as keywords.
- **A bare "why" asks for the reasons** unless it names a failure ("why did my run fail" is troubleshooting). On a
  prototype of this ranking, reading it as "explain" put two decisions that answer "why" questions 6th and 8th, behind
  concept pages; read as "rationale" they come first. "Why can a report not be scheduled" finds the decision that gives
  the reason, with the concept that explains reports next. A negation is read as its words on both sides ("cannot" and
  "can't" as "can not"), so the page's keyword "why a report cannot be scheduled" meets the question, and "can not" or
  "will not" makes a question troubleshooting only when it does not start with "why".
- **A typo is corrected once, only when nothing matched:** each word no page holds becomes the word one edit away that
  most pages hold, and the answer says what was searched for. Correcting words that already match would change questions
  silently.
- **A key's page depends on the document's kind.** `build_manifest.py` reads `yamlPath` in a grammar into `yamlKeys`,
  and refuses prose and a key two pages document for the same kinds, so one page documents a key. The lookup takes the
  document's flowType or documentType and a file flow's source type, prefers the page documenting the key for that kind,
  and falls back to the page of the kind's root. The editor asks the server, which is the one lookup; its manifest-only
  match is what it does when the server cannot be reached.

## Shared by every session

`host.rs` composes the index once and every session reads it through one `Arc`, HTTP sessions at the same time. What the
ranking derives from the pages is one immutable value, built by the first search inside a `OnceLock` (a search arriving
meanwhile waits for it) and discarded only by `add` and `remove`, which run while the host composes. A search keeps its
working state in its own locals, and sums scores in a fixed order rather than a map's, so a question ranks the same on
every thread and run. A compile-time assertion that `DocsIndex` is `Send + Sync` keeps it so.

## How it is held

`tests/search_ranking.rs` asks SQLFlow's corpus 22 questions, each with the rank its answer may take, and prints hit@1,
hit@3 and the mean reciprocal rank: 21 first and MRR 0.977, where the old scorer, on the same questions, put 11 first and
held 12 to their ranks (MRR 0.676). A product holds its own questions to its composed index the same way. Every documented key is looked up and
must lead back to its own page.
