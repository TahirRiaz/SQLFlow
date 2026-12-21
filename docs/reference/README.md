# SQLFlow V3 reference corpus

Machine-readable reference documentation for SQLFlow V3, generated
from and verified against the source code in this repository. Built to be consumed by three
downstream tools: an MCP server, a `.flow.yaml` language server (LSP), and a VSCode extension.

Every fact in this corpus traces to a file and line in the codebase (see each page's
`sourceRefs` frontmatter). Where an older design document, the JSON schema, or the README
disagreed with the shipped code, the code won; known drift is called out inline on the
relevant page rather than silently corrected elsewhere.

## Layout

```
docs/reference/
  manifest.json                  machine index over every page (MCP search surface)
  flow/keys.json                 per-attribute census of the file-flow YAML model (LSP surface)
  cli/<command>.md               one page per top-level CLI command (16 pages)
  flow/<section>.md              one page per top-level section of the file-flow YAML (plus overview)
  flow/<flowtype>.md             one page per non-file flow kind: ing, exp, sp, inv, hc, scm, sch, batch
  flow/source-types/<type>.md    one page per source format: csv, json, xml, parquet, xls, duckdb
  concepts/<slug>.md             cross-cutting concepts (24 pages)
  guides/<slug>.md                task-oriented walkthroughs (19 pages)
```

86 pages total: 16 `cli-command`, 27 `flow-reference`, 6 `source-type`, 24 `concept`, 13 `guide`.
A product that keeps a corpus of its own in this format may also use `table`: one page per table its
database holds, as `source-type` is one page per source format.

Every page carries YAML frontmatter: `id`, `title`, `type`, `summary`, `keywords`, `related`,
`sourceRefs`, plus `yamlPath` (flow-reference / source-type pages) or `cliCommand`
(cli-command pages: the verb alone, such as `run` or `template register`).

`keywords` are how a page is found: the words and phrases a person asks with, not only the page's own terms. A
keyword of several words is also matched as a phrase, so a page whose keyword is `why a report cannot be scheduled`
comes first for "why can a report not be scheduled". `type` decides the page's kind (reference, concept, guide or rationale), which the search weighs
by the kind of answer a question asks for; `build_manifest.py` refuses a type the MCP server has no kind for.

`yamlPath` names the keys a page documents, in a grammar `build_manifest.py` reads into the manifest's `yamlKeys`:
paths joined by `,` or ` / `, clauses by `;`, `a.b.$x | $y` for alternatives of the last segment, `<name>` for a key a
document names itself and `[]` after a list, and a qualifier in parentheses naming the kinds the keys are documented
for: `(flowType: ing)`, `(documentType: glossary)` for a kind a host registers, `(type: json|jsonl)` for a file
source, and `root` for the document itself. For example `load / matchKeys (flowType: ing)` or `(root, flowType: rpt)`.
A clause with no qualifier takes the one before it. A value the grammar cannot read, or a key two pages document for
the same kinds, stops the build: one page documents a key, and a page that documents a shared key for one kind says
which.

## manifest.json (MCP server surface)

Shape:
```json
{
  "version": 1,
  "product": "SQLFlow V3",
  "docs": [
    { "id": "...", "corpus": "reference", "path": "...", "title": "...", "type": "...",
      "summary": "...", "keywords": ["..."], "yamlPath": "...",
      "yamlKeys": [{ "path": "...", "flowTypes": ["..."], "documentTypes": ["..."], "sourceTypes": ["..."] }],
      "cliCommand": "...", "related": ["..."], "sourceRefs": ["..."] }
  ]
}
```

The MCP server's documentation tools, built directly from this file:

- `search_docs(query, intent?, type?)`: ranks the pages for a question with a stemmed BM25 over each page's title,
  keywords, summary and text (so "upserts" finds "upsert", and a key named only in a page's text finds the page). A
  question that is a page's address (`sqlflow run`, `flowType ing`, a key path) or its name lifts that page, and a
  keyword phrase the question holds counts. The score is weighed by how well the page's kind answers the kind of
  question asked, its `intent`: `explain`, `reference`, `howto`, `troubleshoot`, `rationale` or `general`. An assistant
  passes the intent it judges; without one the question's words decide ("what is" explains, "how do I" and "example"
  ask how, "fails" troubleshoots, "why" asks the reason, "syntax" and `sqlflow <verb>` ask the reference). A weight never
  filters a page out. When nothing matches, each word no page holds is corrected to the nearest one that does, once.
  Returns `{intent, topic, corrected?, results: [{id, type, kind, title, summary, score}]}`. No embeddings are needed at
  this corpus size.
- `get_doc(id)`: look up `path` in the manifest, read and return that page's markdown body.
- `get_doc_by_yaml_path(yamlPath, flowType?, documentType?, sourceType?)`: the page documenting a key, from
  `yamlKeys`: the whole path first, then the longest documented prefix; a page documenting it for the document's own
  kind before one documenting it for every kind; a page documenting the root of the document's kind when no page
  documents the key.
- `get_doc_by_cli_command(command)`: same idea keyed on `cliCommand`.
- `related_docs(id)`: resolve `related` ids through the manifest for "see also" expansion.

Embed the whole corpus, every page body plus the manifest, as the MCP server's static
content; there is no need to fetch anything at runtime.

## flow/keys*.json (LSP surface)

Nine census files, 421 attributes total, one per document kind plus one shared file:

| File | flowType | Attributes | Covers |
| --- | --- | --- | --- |
| `keys.json` | (none, the default) | 162 | The file flow: `name`, `flowType`, `batch`, `schedule`, `source`, `target`, `schema`, `load`, `transform`, `preProcess`, `postProcess`, `desiredIndexes`, `incremental`. |
| `keys.ing.json` | `ing` | 112 | Table-to-table ingestion: source/target endpoints, load/matchKeys/change/systemColumns, assertions/surrogateKeys/virtualColumns, schema/incremental/initLoad, versioning. |
| `keys.exp.json` | `exp` | 29 | File export: source endpoint plus filter, target file shape, chunk policy. |
| `keys.sp.json` | `sp` | 11 | Stored-procedure execution: the procedure endpoint. |
| `keys.inv.json` | `inv` | 12 | ADF/Automation invoke: the `invokes` block. |
| `keys.hc.json` | `hc` | 27 | Health-check: target endpoint, metrics, the `ml` block. |
| `keys.scm.json` | `scm` | 28 | Source-control snapshot: source endpoint, repository, object filters. |
| `keys.sch.json` | `sch` | 20 | Schema registration: source endpoint and the schema filters of the tables and views registered. |
| `keys.batch.json` | `batch` | 15 | Ordered multi-flow batch: member selection, wave and error policy. |
| `keys.shared.json` | (cross-cutting) | 25 | Blocks reused by several kinds: `connections`, `servicePrincipals`, the `preInvoke`/`postInvoke` hook shape. |

Each file shares one shape: `{ version, product, flowType, generatedFrom, naming, keyCount,
keys: [ { path, type, required, default?, enumValues?, description, appliesWhen?, definedIn,
validation? } ] }`. `flowType` is `null` on `keys.shared.json`.

`path` is a dot-path relative to that document's root (for example `source.options.header` in
`keys.json`, or `load.keyColumns` in `keys.ing.json`), list elements use `[]` (for example
`transform.columns[].name`), and dictionary-valued keys use a bracketed literal (for example
`source.options["fileDate.from"]`). Naming is camelCase per the shared YamlDotNet
`CamelCaseNamingConvention` used by every loader; see any file's `naming` field for the exact
rule and its two carve-outs (map keys are never renamed; enum-like values are parsed
case-insensitively with `-`/`_` stripped for `load.mode` and `transform.onConvertError`).

The root-level `flowType` discriminator itself (the `ing`/`exp`/`sp`/`inv`/`hc`/`scm`/`batch`
enum that selects which of these nine files applies to a given document) is documented once,
centrally, in `keys.json` under the path `flowType`; it is intentionally not repeated in the
other eight files, to avoid two copies drifting apart. An LSP should read the document's own
`flowType` value first, then select the matching `keys*.json` file (or `keys.json` when the
key is absent) before resolving any other path against it.

LSP features map directly onto whichever file matches the open document's `flowType`:

- **Hover**: resolve the token path under the cursor to a `keys` entry; render its type,
  required/default, `enumValues`, and description.
- **Completion**: at a given path, offer child keys whose `path` starts with `<parent>.` one
  segment deep; filter out entries whose `appliesWhen` names a sibling discriminator (for
  example `source.type`) that does not match the value already authored in the document.
- **Diagnostics**: flag a `required: true` path missing from the document; flag a value
  outside `enumValues` (case-insensitively, honoring the separator-stripping noted in
  `naming` where it applies); flag a key with no matching census entry as an unknown-key
  warning, not a hard error: the loader reads past it, and `sqlflow validate` and every run of the flow say so.
- **Code actions**: an insert-defaults snippet built from every `default` at the current
  path depth.

## VSCode extension

A thin client: register the `.flow.yaml` language id, start the LSP client pointed at the
language server above, and add a "SQLFlow: Search Docs" command that ranks pages with the MCP
server's `search_docs` (filtering the bundled manifest's titles, types and summaries when the
server cannot be reached) and "Open Docs for Key", which asks `get_doc_by_yaml_path` with the
document's `flowType` or `documentType` and its `source.type` (or takes the longest documented
key from the bundled manifest's `yamlKeys` when the server cannot be reached). A page opens in
VS Code's markdown preview.

## Maintenance

`keys.json` and the per-flow-kind `keys.<flowtype>.json` census files are generated snapshots
of the model in `src/SqlFlow.Core/Model`, `src/SqlFlow.Yaml`, and the matching runner
projects. Re-derive them from source whenever the flow model changes; do not hand-edit an
entry without re-verifying it against the code, since silent drift between this corpus and
the code it describes is exactly what it was built to eliminate.

`manifest.json` is mechanically derived from every page's frontmatter and never hand-edited.
After adding, removing, or renaming a page, or after changing any page's frontmatter, run:

```bash
python docs/reference/build_manifest.py
```

It validates required fields, derives a summary from the body when one is missing, prunes
`related` ids that no longer resolve, and reports every fix it made. Requires PyYAML
(`pip install pyyaml`).
