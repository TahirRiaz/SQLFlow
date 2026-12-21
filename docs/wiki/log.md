# Wiki log

Append-only, chronological. Newest entries go at the bottom. Every entry starts with the same
prefix so the log stays greppable:

```
grep "^## \[" docs/wiki/log.md | tail -5
```

Entry format, enforced by [lint_wiki.py](lint_wiki.py):

```
## [YYYY-MM-DD] <ingest|query|lint> | <short title>
```

## [2026-09-09] ingest | Wiki instantiated from the Karpathy LLM wiki pattern

Source: Karpathy's `llm-wiki` gist (https://gist.github.com/karpathy/442a6bf555914893e9891c11519de94f).

Established the three-layer split for this repository: raw sources are `src/`, the historical
design documents under `docs/`, and the git history; the wiki is `docs/wiki/`; the schema is the
"Internals Wiki" section of `CLAUDE.md`. Chose `index.md` as the only navigational surface rather
than a second `manifest.json`, so `docs/reference/build_manifest.py` stays the single manifest
builder and the MCP corpus stays purely code-verified.

Created `index.md`, `log.md`, `lint_wiki.py`, and the `narratives/ decisions/ incidents/ maps/`
taxonomy.

## [2026-09-09] ingest | Design documents under docs/ and their drift banners

Sources: the nine documents directly under `docs/`, read for their drift banners and status.

Wrote [maps/design-doc-drift.md](maps/design-doc-drift.md). Finding worth surfacing: `flowType: api`
has a key census (`docs/reference/flow/keys.api.json`) but no reference prose page, so the
unbannered `docs/acquisition.md` is the only prose describing it and is load-bearing rather than
historical. Every other design document under `docs/` carries an explicit banner deferring to
`docs/reference/`.

## [2026-09-09] ingest | String-first landing as a deliberate decision

Sources: `docs/reference/concepts/type-inference.md`, `docs/reference/concepts/pre-ingestion-transform.md`.

Wrote [decisions/string-first-landing.md](decisions/string-first-landing.md), recording the
rationale, the Parquet exception, and the downstream consequence that a ported predicate written
against a legacy empty-string convention silently changes meaning.

## [2026-09-09] ingest | Production pattern estate (dwh-pipelines)

Source: the production pipeline repository, 751 flow documents across 39 source folders, harvested
structurally rather than sampled (669 distinct key paths, 0 parse errors).

Wrote the ten pattern pages and [maps/pattern-catalog.md](maps/pattern-catalog.md), which indexes a
data-engineering problem onto the SQLFlow shape that solves it and the production folder that proves
it. Frequencies quoted on the pattern pages are counts from that harvest.

Two findings came out of verifying production keys against the source tree rather than trusting the
YAML: [maps/census-drift.md](maps/census-drift.md) records nine key paths the engine accepts that the
api key census does not declare (plus the `incremental.source: sql` enum value), and
[incidents/ignored-yaml-keys.md](incidents/ignored-yaml-keys.md) records a live production flow
configuring `retry.backoffSeconds`, which exists nowhere in the engine and is silently ignored.

## [2026-09-09] lint | Wiki wired into the MCP corpus

Reversed the earlier decision to keep the wiki out of the indexed corpus: it is now embedded and
searchable alongside the reference pages. `build_manifest.py` scans both trees into one
`manifest.json`, each entry carrying a `corpus` field naming which root its path is relative to;
`tools/sqlflow-mcp/build.rs` resolves the two roots when embedding bodies. `docs.rs` needed no change
because serde ignores unknown manifest fields. The `.dockerignore` and `Dockerfile.mcp` now carry
`docs/wiki` into the image context, without which the container build would have failed on a path
that does not exist.

Added the `pattern` page type to the lint and to the manifest builder's type validation, which now
also reports a page whose type belongs to the other corpus.

## [2026-09-10] ingest | Composition grammar from the lineage graph

Source: `sqlflow lineage` over the production estate (708 flows, 1,495 objects, 2,175 edges, 282 flow
dependencies, 4 waves), rather than inference from the YAML.

The graph settled how flows actually compose. There is no `dependsOn`: flows are joined by naming the
same artifact, and exactly two joints do all the work. A lake path binds every file producer (`api`,
`cpy`, `sftp`) to every file consumer, with `abfss://`, `https://` and `az://` normalized to one
canonical key, which is why a producer and consumer written in different URI forms still bind. The
pre view binds a file flow to its `ing` flow, named `v_` + the file flow's `target.table`.

Measured hand-offs: `cpy`->`file` 96, `api`->`file` 40, `sftp`->`file` 6, `sftp`->`cpy` 1,
`cpy`->`cpy` 2, `file`->`ing` 124, `ing`->`ing` 13. Written up in
[narratives/chaining-flows-through-the-lake.md](narratives/chaining-flows-through-the-lake.md).

Two things the graph made visible that the YAML alone did not: `sftp` flows need an explicit `output`
block or the graph has a hole where the data enters, and `sp` flows contribute no edges without
`--connect`, so a chain running through one looks broken when it is not.

## [2026-09-10] ingest | Twelve code-first recipes

Populated `narratives/` as runnable recipes rather than prose: connecting any source, the three
end-to-end source shapes (api, vendor files, database), incremental load, staging to silver,
dimensions and surrogate keys, fan-in to a shared target, backfill and replay, export and delivery,
quality monitoring, and inspect/debug.

All examples use generic table and column names so a recipe reads as a reusable shape rather than as
estate documentation; production provenance stays in the pattern pages' exemplar tables.

Two areas were added beyond what was asked, because the estate exercises them and nothing covered
them: getting data back out (`exp`, `trl`, `inv`, plus the `subscribers` registry that answers what
breaks), and noticing a run that succeeds while being wrong.

Findings recorded along the way: `incremental.columns` silently ignores `overlapDays`, because only
an `IsDate` mark receives the `DATEADD`, so the rewind that shape actually has is `lookback`. And a
fan-in to one target starves every writer but the furthest ahead unless each scopes its probe with
`source.incrementalClause`; total row count keeps growing throughout, so only per-discriminator
counts reveal it.

The lint's `sourceRefs` tripwire caught two invented paths in this pass before they shipped.

## [2026-09-11] ingest | Dispatch design document

Ingested `docs/dispatch-design.md`, written and implemented the same day: the run queue leaves SQL
Server for an in-memory dispatcher inside the control plane, journaled to the catalog with plain
conditional updates, with compute nodes pulling work over an HTTP node protocol under a `node` scope
and holding leases instead of claiming rows. Updated the design-doc drift map with a section for a
phased design whose status line tracks what has shipped (phase 1 as of this entry), so a reader does
not mistake its "what exists today" sections for the current code. The reference pages that carry the
shipped behaviour (`concepts/control-plane.md`, `cli/worker.md`, `concepts/architecture-and-execution.md`,
`concepts/environment-variables.md`, `guides/deployment.md`) were rewritten in the same change and the
manifest rebuilt; no new wiki page was written for the decision itself yet (that is the design's
phase 3), so the map is the only wiki pointer to it for now.

## [2026-09-11] ingest | Dispatch design phase 2: the node needs only the control plane

Re-ingested `docs/dispatch-design.md` after its phase 2 shipped: every hand-out now carries the run's
execution spec (read from the catalog before the hand-out is journaled, so a failed read consumes no
attempt), the snapshotted YAML is fetched by hash, the watermark table and landing-reset verdict are
resolved by a context call the node makes after parsing the document, and the live trace streams in
batches, all over the node protocol, so `SqlFlow.Node` no longer references the catalog and
`sqlflow worker` no longer takes `--db`. Updated the drift map's phased-design section (phases 1 and
2 shipped, phase 3 owed, three decisions changed during implementation, the third being that the
lineage facts are resolved on a separate call rather than at hand-out time, because only the parsed
document says whether the flow participates). The reference pages that carry the shipped behaviour
(`cli/worker.md` rewritten, `concepts/control-plane.md`, `concepts/architecture-and-execution.md`,
`concepts/environment-variables.md`, `concepts/shadow-catalog.md`, `guides/deployment.md`) were
updated in the same change and the manifest rebuilt. The wiki decision page still waits for phase 3.

## [2026-09-11] ingest | Dispatch design phase 3 and the decision page

Ingested the completed `docs/dispatch-design.md` after phase 3 shipped: the KEDA scaler reads a
pool's replica target from the control plane's own `GET /api/v1/node/scale-target` endpoint with the
node token, computed from the journal on every replica by loading the queued and running rows into
the dispatcher's own in-memory state (so the gates are evaluated by one code path) and dividing the
eligible backlog by the slot count the nodes report, which removed the mssql scaler, its Go-driver
catalog secret and the `maxConcurrentRunsPerReplica` parameter; the Nodes page gained the
dispatcher's panel. Wrote the decision page
[decisions/dispatch-in-control-plane.md](decisions/dispatch-in-control-plane.md) (the why, the four
rejected alternatives, the four decisions that changed while it shipped, what generalizes), indexed
it, and updated the drift map's phased-design section to point at it. Reference pages
(`concepts/control-plane.md`, `guides/deployment.md`, `cli/worker.md`) updated in the same change;
manifest rebuilt.

## [2026-09-11] lint | An unquoted null keyword crash-looped the MCP server

The `40312a0` MCP image built cleanly and then exited at startup: `decisions/string-first-landing.md`
listed the keyword `null` unquoted, YAML read it as a null, `build_manifest.py` wrote it into the
manifest, and `DocMeta` in `tools/sqlflow-mcp/src/docs.rs` refuses a non-string keyword. Quoted it and
rebuilt the manifest. So the next one fails before a deploy rather than in a container: the manifest
builder now refuses to write an entry carrying a non-string value, `lint_wiki.py` reports non-string
frontmatter scalars and list entries, and `tools/sqlflow-mcp/build.rs` validates every entry's
field types so a bad manifest fails `cargo build` and therefore the image build.

## [2026-09-13] ingest | PowerBI model-entity resolution

Ingested the model-entity resolution work landed in `tools/pbix-extract` and `SqlFlow.Lineage`,
alongside its design document (`docs/powerai-model-entity-resolution-design.md`) and the roadmap in
`POWERAI.md`.

One new decision page: why the Power Query expression is pattern-matched in the C tool rather than
parsed, why the resulting mapping is emitted as an ordinary `SynonymLink` instead of a new graph
mechanism, and why the M-literal server is reported but never used as an estate identity.

The page records two departures from its own design document, since both are the kind of thing that
looks like an oversight later: the proposed `modelSourceServer` subscriber key was not built (the
implementation removed the need for it by never comparing the two server identities), and native
`[Query="..."]` sources are refused rather than re-parsed, because resolving them would mean a second
T-SQL parser inside the C tool.

Also recorded, because it is the honest state rather than the intended one: only the refusal path has
run end to end. Every table in the one sample report is Excel- or JSON-backed, and the C# test fixture
cannot synthesize a model source, so the resolved path is proven by the tool's own unit checks and by
the existing synonym mechanism, not by a test spanning the seam between them.

`docs/reference/flow/subscribers.md` gained the table node's new `source*` properties and a section on
what resolves and what does not; that is reference material (what the surface does), so it lives there
rather than here.

## [2026-09-13] ingest | Proving model-entity resolution, and the report format that changed underneath it

Source: a working session repointing `samples/powerbi/AdventureWorks Sales.pbix` from its original
Excel workbook onto the restored AdventureWorksDW2022 database, plus the `tools/pbix-extract` change
that came out of it.

The decision page on model-entity resolution had a "What is still unproven" section saying only the
refusal path had ever run against a real file. That is now half closed and the page says so precisely:
all seven SQL-backed tables resolve to real `dbo.*` warehouse objects, the `Json.Document` helper table
is still correctly refused in the same report, and the remaining gap is the control-plane half
(`FlowSetCollector` to `SynonymLink` to `LineageGraphBuilder`), against which no `db sync` has run.
Narrowing the claim rather than deleting it matters here, because the chain stops halfway and the
rendered SQL still being in model terms is easy to misread as a failure when it is correct at that
layer.

The page also now records two things about the repointing that a later reader would otherwise take for
mistakes: the `Customer`-to-`Sales` relationship was dropped because `FactResellerSales` genuinely has
no `CustomerKey`, and rebuilding tables under new queries cost the model a calculated column and two
visuals' field bindings.

One new incident page: extracting the re-saved report returned zero pages and zero visuals, because
Power BI Desktop now writes the visual layer as `Report/definition/...`, one document per page and per
visual, instead of a single `Report/Layout`. What generalizes is the shape of the failure rather than
the format detail. The loss arrived as a smaller number instead of an error, below the layer where the
tool's refusal discipline operates; the shared "member not found" message explained it as a missing
model, a cause that fit only the caller it was written for; and the expression vocabulary turned out to
be unchanged, so the fix was a translation of structure rather than a second implementation.

Both report shapes must stay supported, and the sample having been re-saved means the real file now
exercises the new reader while synthetic fixtures hold the old one, exactly reversing which path had
real coverage the day before.

## [2026-09-13] ingest | Two bugs found by running model-entity resolution end to end

Source: a `db sync --connect` against the repointed sample report, and the two fixes it forced.

The decision page's "What is still unproven" section had just been narrowed to "only the extractor
half". Running the other half showed the claim was too generous in the other direction: the chain had
never worked at all, and the extractor half only looked proven because the check that seemed to prove
it (grepping the emitted YAML for `sourceName`) cannot see the defect.

Two bugs, one on each side of the seam. The C tool wrote every table's `source*` properties onto the
last column node instead of its own table node, because the YAML is a stream and the sources were
written in a later pass. The graph builder registered a model entity's synonym as a one-part name with
no database, while the default-database pass filled the connection's catalog into exactly those facts
first, so the two identities never met for any connection string that names a database.

The page now records both, and what generalizes from them: each half was individually tested and
individually correct-looking, the defect lived in the agreement between them, and a seam between two
languages is where no unit test reaches. "The values are right" turned out to be a different claim
from "the consumer can read them".

Both POWERAI.md Section 10 and this page previously said the extractor half was proven; both are
corrected rather than quietly amended, since the earlier claim is exactly the kind a later reader
would otherwise rely on.

## [2026-09-15] ingest | The semantic layer is the column allow-list

Wrote [The semantic layer is the column allow-list](decisions/semantic-layer-is-the-allow-list.md) from the
semantic layer implementation (`SemanticLayer.cs`, its read and admin endpoint files, the chat tool allowlist in
`AssistantSettings.cs`) and the two design decisions the human made while it was built: the allow-list as the
layer's only membership, and the chat assistants losing the raw schema tools rather than the shared endpoints
being filtered. It also records the no-tracking update bug the new integration tests exposed in the column policy
upsert. The surface itself is documented in the reference page `concept-semantic-layer`.

## [2026-09-15] ingest | The assistant surface closes the text leaks

Extended [The semantic layer is the column allow-list](decisions/semantic-layer-is-the-allow-list.md) with why the
chat's operational tools and its two data-operations tasks are narrowed by an advisory `surface=assistant` marker
(`AssistantScope.cs`, `control_plane.rs`) rather than removed, given a separate token, or redacted for everyone.
The mechanism is documented in the reference page `concept-semantic-layer`.

## [2026-09-15] ingest | PowerAI retrieval design drift

Mapped [docs/powerai-question-retrieval-design.md](../powerai-question-retrieval-design.md) into the
[design document drift map](maps/design-doc-drift.md). Its status line, Section 7, and Section 8 step 6
still describe the confirmed-example table and the GUI confirmation row as unbuilt; the code shows both
(`CatalogQuestionExample`, `AnswerConfirmation.tsx`), plus the admin Saved answers page added the same
day. The raw document is left as written. The map now links the semantic layer decision page, which had
no inbound `related` link.

## [2026-09-15] ingest | Saved answers and Power BI models join the semantic layer

Extended [The semantic layer is the column allow-list](decisions/semantic-layer-is-the-allow-list.md) with two
decisions the human made: the saved answers are stored in the semantic layer (`QuestionExample` renamed to
`SemanticExample` by a hand-written rename migration, curation moved to the Semantic layer page, the confirm and
auto-run routes kept), and a Power BI report's model is served on the warehouse table each model table loads from
(`describe_semantic_table`'s `reportModels`), graded against the column allow-list, rather than imported as curated
annotations or served ungraded. The surfaces are documented in `concept-semantic-layer` and `flow-subscribers`.

## [2026-09-16] ingest | Power BI report specifications move into the semantic layer

Wrote [A Power BI report travels as its specification](decisions/powerbi-report-specifications.md) from the
human's question of whether `pbix-extract` should move into the semantic layer, and the design settled with them:
the tool stays, its specification becomes the stored and shipped unit (`ReportSpecs.cs`, `CatalogSemanticReportSpec`,
the `AddSemanticReportSpecs` migration), GUI uploads are read by the isolated `SqlFlow.PbixExtractor` service, and
`sqlflow powerbi extract|publish` serves report owners without a C toolchain. It records the defect that forced the
change (the managed sync erasing a model a developer sync had written) and the subscriber-library fingerprint that
closed a second gap found on the way. The surfaces are documented in `flow-subscribers`, `concept-semantic-layer`,
and `cli-control-plane`.

## [2026-09-16] ingest | Schema registration flows (flowType: sch)

Wrote [An external database is registered by a flow, and the dashboard supplies the model](decisions/schema-registration-flows.md)
from the design settled with the human while closing PowerAI's gap on databases no flow loads: a new `sch` flow
kind instead of scm or inv, the catalog rather than the semantic layer, only tables and views because the
dashboard supplies joins and computed values, and linking registered-source subscribers by database metadata. It
also records the harvester and object-write extractions and the alias remap that had been dropping subscribers.
The surfaces are documented in `flow-sch`, `flow-subscribers`, `concept-data-operations`, and
`concept-lineage-graph-and-plan`.

## [2026-09-16] ingest | Visual SQL translation

Wrote [A report visual's query is translated into T-SQL at sync, or refused with a reason](decisions/visual-sql-translation.md)
from the choices the human made while closing the gap schema registration left open: T-SQL as the only output, a
common DAX subset, and the translation served as a dashboard match's runnable SQL. It records the refusal rules for
Power Query and DAX, the shared expressions and literal rendering added to `pbix-extract`, and the per-subscriber
query lookup fixed on the way. The surfaces are documented in `flow-subscribers` and `guide-chat-assistant`.

## [2026-09-16] lint | PowerAI design-doc status refresh

At the human's request, refreshed the status notes of the three PowerAI design documents under `docs/` that
still described landed work as open: the retrieval design (the GUI confirmation row exists, and the example
table now lives in the semantic layer as `CatalogSemanticExample`), the SQL-resolution handoff (the end-to-end
`db sync` was run on 2026-09-13 and found the two seam bugs), and the model-entity resolution design (step 5,
the SQL-backed sample report, is done). Only status lines and step markers changed; the design text stays as
the record. Updated [the design document drift map](maps/design-doc-drift.md) to say the retrieval document's
three stale claims are now corrected in place.

## [2026-09-17] ingest | MCP tool consolidation and the capitals convention

Merged the seven single-surface search tools into two that take a `surface` argument, splitting them along the
privacy boundary the assistant allowlist already drew rather than into one tool: `search` pages the ETL-side
surfaces (flows, files, statements) that the chat surfaces are given, and `search_schema` pages the warehouse
schema surfaces (objects, columns, definitions, flowColumns) that they are denied, because those see every
column regardless of the semantic layer's allow-list. A single merged tool could not express that split, since
`McpOptions` gates by tool name and not by argument. 93 tools became 88.

Also rationed capitals across every description, from 222 emphasized words to 100. They had stopped carrying
information: `START HERE` sat on two tools that answer different questions (`get_semantic_layer`, which now
keeps it, and `search_all`, which lost it), and `USE THIS` on three that overlap. The convention (capitals for
a routing lead and a real safety constraint, every other contrast in lowercase prose) is documented above
`GROUNDING_RULE` in `server.rs` and enforced by `capitals_are_rationed_to_routing_and_safety`, which caps the
per-description budget and asserts at most one tool claims `START HERE`. Updated
[the semantic layer allow-list decision](decisions/semantic-layer-is-the-allow-list.md) for the renamed tools.

## [2026-10-10] lint | Control plane composition moved into ControlPlaneHost

Carrying the delivery project's SQLFlow changes in moved the control plane's composition (services, middleware,
endpoint groups) out of `src/SqlFlow.ControlPlane/Program.cs`, which now only calls `ControlPlaneHost.RunAsync`, into
`src/SqlFlow.ControlPlane/Hosting/ControlPlaneHost.cs`, so a host can compose the control plane with modules of its
own. [The semantic layer allow-list decision](decisions/semantic-layer-is-the-allow-list.md) cited `Program.cs` for
the catalog context's no-tracking registration; it now cites `ControlPlaneHost`, where that registration lives.

## [2026-10-12] ingest | AI contexts: files an admin approves

The semantic layer is now authored in `ai-context.yaml` files that only propose, with an admin approving each exact
version, instead of being edited in the GUI, which became read-only. Recorded why in
[AI contexts are files an admin approves](decisions/ai-contexts-are-files-an-admin-approves.md): the seeded allow-list
that left every column open, the version hash an approval names, the deny list and how a resolved version keeps new
warehouse columns closed, narrowing (removals at once, additions on approval), the one writer writing by difference,
and question generation moving into the subscriber library. Linked it from
[the semantic layer allow-list decision](decisions/semantic-layer-is-the-allow-list.md), whose GUI editor sections are
now history. The surfaces are documented in `flow-ai-context`, `concept-semantic-layer`, and `flow-subscribers`.

## [2026-10-12] ingest | The assistant has a tool set per kind of question

Recorded in [The assistant has a tool set per kind of question](decisions/assistant-tool-sets-by-question.md) why each
chat message now gets the tool set of its kind, picked by its first character: a `!` message the semantic layer, the
stored questions and the query tools; any other message the whole catalog and no query. Also why the human's call that
schema is not sensitive removed the redaction filter and the column filtering of schema search, the object column
list and the dossier, leaving the column allow-list to govern data alone, and why Slack replies in a business exchange
carry the command (`!run`, `!save`). Marked the superseded sections of
[the semantic layer allow-list decision](decisions/semantic-layer-is-the-allow-list.md). The surfaces are documented in
`concept-semantic-layer`, `concept-data-operations`, `guide-chat-assistant`, and `guide-slack-assistant`.

## [2026-10-12] ingest | The MCP server is the assistant's one definition

Recorded in [The MCP server is the assistant's one definition](decisions/the-mcp-server-is-the-assistants-one-definition.md)
the human's call that there is one version of the assistant's rules, in the MCP server, read by the GUI chat, the
Slack bot and any editor's assistant alike: the control plane's instructions, router and tool lists are gone, the
server gained data mode and estate mode (`!`, `!cwd`, `!exit`, and the assistant ending data mode itself), and the
assistant fence now holds every call the MCP server marks as the assistant's, which is what keeps the Slack bot's
personal access token from starting work. Marked [The assistant has a tool set per kind of question](decisions/assistant-tool-sets-by-question.md)
as history. The surfaces are documented in `guide-chat-assistant`, `guide-slack-assistant`, `concept-semantic-layer`,
`concept-data-operations`, and `concept-authentication-and-identity`.

## [2026-10-12] ingest | `!data`, the mode tools, and a remembered switch

Updated [The MCP server is the assistant's one definition](decisions/the-mcp-server-is-the-assistants-one-definition.md)
with the human's report that Claude Code reads `!cwd` as a shell command, and their request for a way to see the
server's mode: the command's word is now `!data` (`!cwd` is gone), `start_data_mode`, `end_data_mode` and `get_mode`
switch and report a session's mode, and the GUI chat and the Slack bot store the mode each answer ended in, so a switch
the assistant made holds for the next message. The surfaces are documented in `guide-chat-assistant`,
`guide-slack-assistant` and `concept-semantic-layer`.

## [2026-10-12] ingest | Modes registered per editor, instructions per mode, and what a data question is sent

Updated [The MCP server is the assistant's one definition](decisions/the-mcp-server-is-the-assistants-one-definition.md)
from a `!` question that took ten steps in GitHub Copilot, and the human's request that the server load only relevant
tools and send saved answers only when they match: an editor registers the server per mode (`--mode`), a registered
session stays in its mode, every session is given its mode's instructions with the grounding rule stated once, saved
answers are cut by their coverage of the question, and the semantic layer the question needs comes with them when none
is trusted. The surfaces are documented in `concept-semantic-layer`, `guide-chat-assistant` and the tools README.

## [2026-10-13] ingest | Only the person's command moves a mode

Updated [The MCP server is the assistant's one definition](decisions/the-mcp-server-is-the-assistants-one-definition.md)
with the human's call for routing that cannot go wrong ("I need 100% reliability in the routing. Its okay to have a
session dedicated mode."): only `!data`, a bare `!`, `!exit` and `!estate` move a conversation, read by one grammar the
control plane, the MCP server and the GUI share; every session answers only its mode's tools; the assistant no longer
switches in words or ends data mode itself, and the run that was asked again in the other mode is gone. The surfaces
are documented in `guide-chat-assistant`, `guide-slack-assistant` and `concept-semantic-layer`.

## [2026-10-26] ingest | External triggers prove who they are and make requests

Added [An external trigger proves who it is and makes a request it then follows](decisions/external-triggers-prove-and-request.md)
from the code of the external triggers (the GitHub Actions token validator, the trigger credential and its fence, the
durable trigger requests and their processor, the commit containment check, and the sync-and-fire action) and from
SQLFlow v2's Event Grid webhook, read at its tag for what it taught. What was built is documented in
`concept-external-triggers` and `guide-github-actions`.

## [2026-11-11] ingest | A Dataverse table is a source type of the file flow

Added [A Dataverse table is a source type of the file flow](decisions/dataverse-is-a-source-type.md) from the
Dataverse reader, the engine's new watermark order option, the integration test that resumes a failed first run, and
Microsoft Learn's Dataverse Web API pages (paging, metadata, service protection, authentication). Updated
[Landing is string-first](decisions/string-first-landing.md): its exceptions are the sources whose own schema carries
enforced types (Parquet, a DuckDB scan, a Dataverse table), where it named Parquet alone. What was built is documented
in `source-type-dataverse`.

## [2026-11-16] ingest | A lineage description is a flow type that is never run

Added [A lineage description is a flow type that is never run, kept beside the lineage SQLFlow computes](decisions/lineage-descriptions-beside-the-graph.md)
from the new kind's reader and placement (`YamlLineageDescriptionFlowLoader`, `LineageDescriber`), the audit of every
reader of lineage edges that decided between a flag and relations of their own, and the design conversation in which
the human ruled out an execution model, references, and warnings for partly described chains. What was built is
documented in `flow-lin`, `flow-lin-columns`, `concept-described-lineage` and `guide-describe-an-upstream-step`.

## [2026-11-16] ingest | A column trace says what each step rests on

Extended [A lineage description is a flow type that is never run, kept beside the lineage SQLFlow computes](decisions/lineage-descriptions-beside-the-graph.md)
with why one column's trace is computed by the control plane and names the basis of every step (`ColumnTrace`), from
the request that the assistant explain a column's lineage and say that information is missing where no description
covers it, and from the first version's wrong stop at a partly declared column list. What was built is documented in
`concept-column-trace`.

## [2026-11-17] ingest | A report is a flow type that is never run

Added [A report is a flow type that is never run: a document of read-only queries a person runs on demand](decisions/reports-are-documents-run-on-demand.md)
from the new kind's reader and model (`YamlReportFlowLoader`, `ReportFlow`), the read-only guard's `declared` flag and
the runner both query operations share (`ReadOnlyQueryGuard`, `SqlServerQueryRunner`), the report endpoints and the
assistant fence on a task's answer (`ReportEndpoints`, `DatasourceEndpoints`), and the brief the kind was built to.
Updated [A lineage description is a flow type that is never run, kept beside the lineage SQLFlow computes](decisions/lineage-descriptions-beside-the-graph.md):
the rule that keeps a description out of the listings of pipelines now covers every kind that is not a flow, under a
new name (`PipelineListings.ThatAreFlows`). What was built is documented in `flow-rpt`, `flow-rpt-views`,
`concept-reports` and `guide-write-a-report`.

## [2026-12-07] ingest | A diagram is drawn by the MCP server from Mermaid the model writes

Added [A diagram is drawn by the MCP server from Mermaid the model writes](decisions/diagrams-drawn-from-mermaid.md)
from the new tool (`diagram.rs`, its view page and theme, the listing and resources in `server.rs`), a probe of merman
0.12.2 against the other Rust renderers, and the MCP Apps extension's specification (2026-01-26). What was built is
documented in `guide-mcp-diagrams`.

## [2026-12-08] ingest | A diagram is drawn by the MCP server from Mermaid the model writes

Updated [A diagram is drawn by the MCP server from Mermaid the model writes](decisions/diagrams-drawn-from-mermaid.md)
with why the GUI chat stores the drawing: a run in the chat names its conversation on the MCP address, the server
stores what it draws there (`ChatEndpoints`, `ChatDiagram`), and the chat draws the `diagram` block the answer places
(`DiagramEmbed.tsx`). It records the first version's mistake: the provider's MCP Apps support was taken for the
person's. What was built is documented in `guide-mcp-diagrams` and `guide-chat-assistant`.

## [2026-12-08] ingest | Why Shoal lays out the diagrams render_diagram draws

Updated [A diagram is drawn by the MCP server from Mermaid the model writes](decisions/diagrams-drawn-from-mermaid.md)
with the layout comparison (Dagre, ELK and Shoal on a lineage flowchart, a state diagram and an ER diagram), why Shoal
is the default with ELK and Dagre on request, and how a type that refuses a layout is drawn with its own (`diagram.rs`).

## [2026-12-08] ingest | Why a flowchart too wide for the chat is drawn turned

Updated [A diagram is drawn by the MCP server from Mermaid the model writes](decisions/diagrams-drawn-from-mermaid.md)
with why a flowchart that would be shown as a strip in a chat column is drawn the other way round (`diagram.rs`,
measured on four pipelines drawn both ways), why `keep_direction` exists, and why the chat's canvas zooms and pans
(`DiagramCanvas.tsx`, `diagramView.ts`, `diagram_view.html`) with the wheel left to the chat. What was built is
documented in `guide-mcp-diagrams`.

## [2026-12-10] ingest | A flow keeps its procedures, functions and views in .sql files beside it

Added [A flow keeps its procedures, functions and views in .sql files beside it](decisions/sql-modules-kept-in-the-repository.md):
why `sqlModules` lists files and never inline SQL, why a module goes to the flow's own target, why a list on the flow
beat a deploying flow kind, why the run compares with `sys.sql_modules` (and what SQL Server rewrites there) instead of
a marker, why the repository wins with a warning, when each kind deploys, why nothing is dropped, and why such a flow
runs from its commit's checkout. What was built is documented in `flow-sql-modules`. Updated
[chaining-flows-through-the-lake](narratives/chaining-flows-through-the-lake.md): a procedure a flow keeps under
`sqlModules:` has its lineage edges offline, without `--connect`.

## [2026-12-11] ingest | A flow's requests reach only the addresses the host's network policy allows

Updated [Pattern: surviving a third-party API](patterns/api-resilience.md) with why the SSRF guard now judges every
address a host name resolves to as the connection opens (`NetworkPolicy.cs`, `HttpClientBuilder.cs`), why redirects
are followed by the executor and checked hop by hop (`HttpExecutor.cs`), why private ranges became a deployment's list
rather than always refused, and why `verifyTls: false` takes the deployment's switch. What was built is documented in
`flow-api` and `concept-environment-variables`.

## [2026-12-11] ingest | Running a report takes the operate scope

The control plane now checks the read, operate and author scopes, so
[reports-are-documents-run-on-demand](decisions/reports-are-documents-run-on-demand.md) says a person holding `operate`,
not any signed-in person, runs a report without the approval step. What each policy needs is documented in
`concept-authentication-and-identity`.

## [2026-12-11] ingest | Roles, break-glass sign-in, the AI-client fence, sessions and tokens, .NET 10

Sources: the questions put to the human while the threat model's fixes were planned (how an Entra user gets a role once
roles are enforced, whether password sign-in becomes break-glass only), the human's word that removing on a schedule is a
general operation for every developer, the commits that built each change (`fbe16db8`, `7cede2ba`, `e72e99d6`,
`f122ccca`, `d9f4c8e8`, `8af007cb`, `ed0bc6c8`) and the code as built.

Added [roles-from-entra-app-roles](decisions/roles-from-entra-app-roles.md),
[password-sign-in-is-break-glass-with-entra](decisions/password-sign-in-is-break-glass-with-entra.md),
[ai-clients-start-nothing-destructive](decisions/ai-clients-start-nothing-destructive.md),
[sessions-and-tokens-follow-their-account](decisions/sessions-and-tokens-follow-their-account.md) and
[dotnet-10](decisions/dotnet-10.md). Updated
[the-mcp-server-is-the-assistants-one-definition](decisions/the-mcp-server-is-the-assistants-one-definition.md): the
read, operate and author policies asked only for a signed-in principal then and check their scope since, and every MCP
call is marked now; and [powerbi-report-specifications](decisions/powerbi-report-specifications.md): the extractor's
native stage builds on Ubuntu 24.04, its runtime image's release. The reference page `guide-deployment` no longer says
the images install `libssl3` on a Debian base. What was built is documented in `concept-authentication-and-identity`,
`concept-control-plane`, `flow-schedule` and `guide-getting-started`.

## [2026-12-20] ingest | Loads that lost rows without saying so

Sources: a review of a port of the engine that listed settings under which a load loses rows and reports success, each
reproduced here against the code as it stood, and the fixes as built. Updated
[ignored-yaml-keys](incidents/ignored-yaml-keys.md): a key the loader reads past is a warning on validate and on every
run, and why it is not an error. Updated [upsert-and-history](patterns/upsert-and-history.md): a target replaced on each
run keeps its rows when the source returns none. What each load does now is documented in `flow-ing`,
`flow-ing-schema-incremental`, `flow-ing-match-keys-threshold`, `flow-incremental`, `flow-load` and
`concept-upsert-and-change-detection`.

## [2026-12-20] ingest | Views, exports and options that lost values without saying so

Sources: what the fixes of the entry above had left open, each reproduced against the code as it stood, and the fixes as
built. Updated [ignored-yaml-keys](incidents/ignored-yaml-keys.md): the options of a file source are checked too, by
running the reader's own binding rather than a second list, and why. What a typed view gives back, how a key export is
split and when a file load replaces its target are documented in `concept-type-inference`, `concept-column-type-changes`,
`flow-transform`, `flow-exp`, `flow-load` and `flow-source`.

## [2026-12-20] ingest | Syncs side by side, and option values that did not read

Sources: SQL Server's deadlock graphs over the catalog suites, each statement's plan and indexes, and the fixes as built.
Updated [ignored-yaml-keys](incidents/ignored-yaml-keys.md): a reader option whose value does not parse is told like one no
reader reads. What a sync locks is said where it is written (`CatalogSync`): its own rows by a seek, the shared objects for
update in one order, and the work on the whole estate after the commit.

## [2026-12-21] ingest | The documentation search ranks by the kind of answer asked for

Sources: a replica of the old scorer run over a product's composed corpus and SQLFlow's own, the question sets of the MCP
server's tests, and the ranking as built. New [doc-search-ranks-by-the-answer-asked-for](decisions/doc-search-ranks-by-the-answer-asked-for.md):
why a question's intent weighs a page's kind, why a stemmed BM25 over page text with no model call, why keywords carry the
vocabulary, and why a key's page depends on the document's kind. What the tools do is in the reference README's manifest
section; `yamlPath`'s grammar is in its frontmatter section.
