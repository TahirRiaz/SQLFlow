# Changelog

All notable changes to this project are documented in this file.

The format is based on [Keep a Changelog](https://keepachangelog.com/en/1.1.0/),
and this project adheres to [Semantic Versioning](https://semver.org/spec/v2.0.0.html).

## [Unreleased]

### Changed
- **SQLFlow states its version, 3.0.0, in everything it ships.** The assemblies said 1.0.0 (the default, as no version
  was set), the language server and the MCP server 0.1.0, the GUI 0.1.0 and the VS Code extension 0.2.0. Each now says
  3.0.0, as SQLFlow v3 is: `Directory.Build.props` sets it for the assemblies, and `tools/Cargo.toml` for the crates,
  whose servers report it on startup. A product built on SQLFlow keeps its own version apart: `SqlFlow.Product.props`
  beside SQLFlow's folder gives every assembly it builds the product's version, and `SQLFLOW_PRODUCT_VERSION` at build
  time the language server's ([SQLFlow's version, and a product's](tools/README.md#sqlflows-version-and-a-products)).
- **The documentation search answers the kind of question asked.** `search_docs` ranks a stemmed BM25 over each page's
  title, keywords, summary and text, and weighs a page by its type's kind (reference, concept, guide or rationale) for
  the question's intent: the `intent` an assistant passes (`explain`, `reference`, `howto`, `troubleshoot`, `rationale`,
  `general`) or the one its words ask for. A question that is a page's address (`sqlflow run`, `flowType ing`, a key
  path) or name finds it first, a keyword of several words counts as a phrase, and a question nothing matches is searched
  once with its misspelt words corrected. The answer carries `intent`, `topic`, `corrected` when it was, and each hit's
  `kind`; the editor's Search Docs ranks the same way. A page type the server has no kind for stops the manifest build
  ([manifest.json](docs/reference/README.md#manifestjson-mcp-server-surface)).
- **A target replaced on each run is replaced only by a read that returned rows.** With `target.truncateBeforeLoad`, a
  read that returns none keeps the rows the target holds and warns, where it emptied the target and reported success;
  `target.allowEmptySource: true` lets an empty source empty it. The truncate and the load commit together, so a load
  that fails no longer leaves the target empty
  ([replacing the target](docs/reference/flow/ing.md#replacing-the-target-on-each-run)).
- **A file flow that replaces its target (`load.mode: truncateLoad`) keeps it when the source holds no rows.** A file with
  only its header emptied the table and the run reported success; now the run keeps the rows and warns, and
  `load.allowEmptySource: true` lets an empty source empty it. The table is emptied only once the first row has been read,
  so a file that cannot be read leaves it as it was, and a landing table is not reset for a file without rows either
  ([load.allowEmptySource](docs/reference/flow/load.md#loadallowemptysource)).
- **An inferred view gives a landed text back as what it says, or not at all.** A column of `Y` and `N` read as NULL
  throughout, a column of 0 and 1 read every later number as 1, a blank as 0 or 1900-01-01, a lone `-` as 0, and a
  uniqueidentifier with more text after it as the plain id. The profiler, the view and the validator now read a text one
  way, a `bit` column becomes a number once another number lands, and a run warns with how many values a view reads as NULL
  ([emitted expression](docs/reference/concepts/type-inference.md#emitted-expression-and-error-modes)). A column with a
  declared `type` and no `expr` is read the same way before it is cast
  ([type](docs/reference/flow/transform.md#type)).
- **A separator groups thousands only where thousands are.** On a server whose decimal is a point, inference read `1,5` as
  15 and `12 34` as 1234. Such a column stays text in a new view; a view that already has it as a number reads the value as
  NULL, with a warning, or stops on it (`onConvertError: fail`), until the flow maps it
  ([numeric normalization](docs/reference/concepts/type-inference.md#numeric-normalization)).
- **An inferred view never drops a time's offset without saying so.** A column holding times such as
  `2026-06-01T12:00:00+05:00` stays text in a new view, with a warning, until the flow declares a type for it
  (`datetimeoffset` is taken for text now); a view that already reads it as a date and time keeps that type and warns
  ([times with an offset](docs/reference/concepts/type-inference.md#times-with-an-offset)).
- **A key match never acts on an empty source read, whatever its threshold.** `matchKeys.thresholdPercent: 100` in a flow
  let a read that landed no key mark or delete every row; it is withheld now, as on a run given its own threshold, and
  `matchKeys.allowEmptySource: true` lets it through. Rows another writer adds while the key match acts are held to the
  same bounds ([the key match's threshold](docs/reference/flow/ing-match-keys-threshold.md#an-empty-source)).
- **An incremental load that stops part way is finished by the next run.** A batched load (`load.batchUpsert`) and a file
  load commit in pieces, and the next run read past the highest value that had arrived, so the rest of what the stopped run
  read, a half-loaded file included, never loaded and nothing said so. The load now keeps where its read began until it
  ends, and the next run reads from there
  ([batched loads](docs/reference/concepts/upsert-and-change-detection.md#batched-upsert-lock-escalation-avoidance),
  [file loads](docs/reference/flow/incremental.md#a-load-that-stops-part-way)). A batched history closes a version and opens
  the next in one transaction.
- **Of several source rows with one key, the latest is loaded,** by the flow's watermark, then the file and line it was
  landed from, where SQL Server picked one by chance. Rows nothing orders are picked by their content, the same one on
  every run; and a history compares the row it keeps, where a key staged twice could open a new version on every run over
  an unchanged source
  ([several staged rows with one key](docs/reference/concepts/upsert-and-change-detection.md#several-staged-rows-with-one-key)).
- **A file load never moves a time by the time zone of the machine it runs on.** A time with no offset going into a
  `datetimeoffset` column is stored at `+00:00`, where it took the node's offset; one at another offset going into a
  column that keeps none stops the load, where it was moved to the node's local time; and a DuckDB `TIMESTAMPTZ` loads as
  the instant it is. On a node in UTC only the second differs
  ([times with and without an offset](docs/reference/flow/load.md#times-with-and-without-an-offset)).
- **A first load (`initLoad`) reads every row unless the flow sets a bound.** With `fromDate`, `toDate` or `keyMaxValue`
  unset it left out rows dated more than three years back or after today, and keys below 0 or above 10,000,000, without
  a word. An unknown `batchBy` and a `batchSize` below 1, which read nothing, are refused
  ([initLoad](docs/reference/flow/ing-schema-incremental.md#initload-section)).
- **SQLFlow runs on .NET 10,** the long-term support release, supported to November 2028; .NET 9 left support on
  2026-11-10. Building needs the .NET 10 SDK, the images build on `sdk:10.0` and run on `aspnet:10.0` and
  `runtime:10.0` (Ubuntu 24.04), and a list a catalog query filters by still travels as one parameter, however long
  ([getting started](docs/reference/guides/getting-started.md)).
- **A personal access token lives at most a year** (`ControlPlane:Auth:MaxTokenDays`, default 365): a longer expiry is
  refused, a token asked for with none (the GUI's old default, `sqlflow login --no-expiry`) is given the year, and the
  Access tokens page starts at 90 days and offers no more than the control plane allows. Set it to 0 to allow tokens
  that never expire again; tokens made before keep their expiry
  ([personal access tokens](docs/reference/concepts/authentication-and-identity.md)).
- **Each role does what its scopes allow.** Read, operate and author routes check their scope; registering, editing or
  removing a repository source is an admin's; the GUI offers an action only to a session holding its scope
  ([authentication and identity](docs/reference/concepts/authentication-and-identity.md#tokens-scopes-and-roles)).
- **An Entra user's role is the app role Entra assigns them,** mapped through `AzureAd:RoleMapping` at every sign-in
  and at a renewal with a fresh ID token, and no longer edited on the Users page
  ([roles from Entra app roles](docs/reference/concepts/authentication-and-identity.md#roles-from-entra-app-roles)).
- **While Entra signs people in, password sign-in is the break-glass account's alone** (`Auth:LocalSignIn`)
  ([break-glass only](docs/reference/concepts/authentication-and-identity.md#password-sign-in-is-break-glass-only-with-entra)).
- **An AI client starts nothing destructive.** Every MCP call carries `X-SqlFlow-Surface`, and a run or route whose
  operation a kind or module marks destructive is refused to it with 403; a schedule's run-now runs what the schedule
  defines, for it as for a person
  ([authentication and identity](docs/reference/concepts/authentication-and-identity.md)).
- **A git credential goes only to an https remote on the GitHub App's host or one `SQLFLOW_GIT_CREDENTIAL_HOSTS` lists**
  ([git credentials](docs/reference/concepts/control-plane.md#git-credentials-a-reference-never-a-secret)).
- **A flow's HTTP requests reach only what the host's network policy allows,** every redirect is checked, and
  `verifyTls: false` needs `SQLFLOW_ACQUIRE_ALLOW_INSECURE_TLS`
  ([acquisition network settings](docs/reference/concepts/environment-variables.md#acquisition-network-settings)).
- **The OpenAPI description is served to signed-in callers alone.**
- A widening that rewrites the table and is not allowed (`schema.allowTableRewrite` unset) no longer fails the run with
  `SchemaRewriteNotPermittedException`: it is reported pending on every run, the table is untouched, and the load still
  runs. A load that would write a staged value into a column of another type in a way that changes it (a fraction into an
  `int`, a time into a `date`) now stops before writing anything, naming the column, the count and a sample, where it
  used to convert silently. The `target.drift` warning for an incompatible type (`DriftKind.IncompatibleOrdinaryColumn`)
  is gone: the change is a `target.typechange` report with its tier ([Column type changes](docs/reference/concepts/column-type-changes.md#when-in-a-run)).
- The footprint of an `ALTER COLUMN` follows SQL Server's measured behaviour: only a longer `varchar`/`nvarchar`/
  `varbinary` of the same base type is metadata-only. `varchar` to `nvarchar`, a `decimal` precision or scale change
  inside one storage class, a `datetime2` scale change inside one class, `real` to `float` and `smallmoney` to `money` are
  rewrites, so they need `schema.allowTableRewrite`. `date` to `datetime2` is now a widening
  ([Column type changes](docs/reference/concepts/column-type-changes.md#what-sql-server-records-in-metadata)).
- Inference never re-types a column the typed view already has: text stays text, and a typed column keeps its type,
  widening within its family; only a declared type changes it. A declared type the landed values do not hold without
  loss is refused for the run and the column keeps its type ([Transform](docs/reference/flow/transform.md)).
- A file flow rebuilds its typed view on every run, also when it finds no new file, so a declared column or type reaches
  the view, and the ingestion flow reading it, on the next run rather than when the next file lands
  ([Transform](docs/reference/flow/transform.md)).
- A schedule's Run now and an external trigger's fire record their runs as asked for (`TriggerSource` `manual`, naming
  the caller or `trigger:<name>`), where they were recorded as the schedule firing on its own (`schedule`). A schedule
  fired behind its parents records `chain`. The `RunTriggerCause` migration records past run-now and trigger runs as
  `manual`, told apart by who they name ([What started a run](docs/reference/concepts/what-started-a-run.md)).
- A toast says what happened at a glance: the outcome's glyph in its status color on a tint of it, the message over its
  reason, an action as a small outline button, and the close button inside the card's corner, in the workbench's own
  typeface. A success toast stays five seconds, and the stack sits clear of the status bar
  ([DESIGN.md](gui/DESIGN.md), section 8).
- The run trace's sweep is the Maintenance page's automatic cleanup, configured as `ControlPlane:Maintenance:Enabled` and
  `ControlPlane:Maintenance:PollSeconds`; `ControlPlane:RunTrace:*` is refused at startup naming them. Run events take a
  limit like SQL statements, each pipeline's latest run and every failed run keeping theirs
  ([Maintenance](docs/reference/concepts/maintenance.md)).
- Only the person's command moves the assistant between data mode and estate mode. `!data` or a bare `!` starts data
  mode and `!exit` or `!estate` ends it; a question's wording, a request in words and a follow-up of the other kind no
  longer move it, and the assistant no longer switches by itself. Every MCP session answers only the tools of its mode:
  a session opened in a mode (`?mode=`) lists no switch, and one that names no mode lists every tool but refuses the
  other mode's, switching only when `start_data_mode` or `end_data_mode` is given a message that begins with the
  command (their new `message` argument). The GUI chat and the Slack bot read the mode before a run and store it with
  the answer; a run is asked once, and the chat stream's `restart` event and `AssistantEvent.Restarted` are gone. One
  grammar for the command, held by `tools/sqlflow-mcp/tests/assistant-commands.json` in the MCP server, the control
  plane and the GUI, reads `!exit.` as the command and `!exit-interview` as a question; the Slack bot reads a command
  after a `<@U123|name>` mention too, and a saved question is cleaned by the same grammar.
- The MCP server lays out the SQL in its answers. Every `sql` field of a tool result, and every field whose name ends
  in `Sql` (`sourceSql`, `reportSql`, `suggestedSql`, `sampleSql`, `failedStatementSql`), comes a clause to a line with
  two spaces to an indent, and so does the fenced `sqlBlock` of a query answer; until now an editor's assistant or
  Slack showed a composed query, a visual's translated query or an engine statement as the one line the control
  plane holds. Only the whitespace between tokens changes: names, literals, comments and keyword case stay as
  written, and a statement that cannot be laid out without changing a token (checked against its own T-SQL tokens)
  is returned exactly as it was. Layout is `sqlformat` (`tools/sqlflow-mcp/src/sql_format.rs`), applied in `json_str`,
  so a host module's answers get it too.
- The data-mode command is `!data` (or a bare `!`); `!cwd` is gone, since an editor's assistant such as Claude Code
  runs a prompt that starts with `!` as a shell command. The MCP server gained `get_mode` (the session's mode, how it
  was set, and whether the session lists every tool) and `start_data_mode` beside `end_data_mode`, so a person can
  switch in words, and an assistant run is asked again in the other mode whichever way it switches, at most once. The
  GUI chat stores the mode each answer ended in (`catalog.ChatMessage.AssistantMode`, migration
  `AddChatMessageAssistantMode`) and the Slack bot puts it on its reply as message metadata, so a switch the assistant
  made holds for the next message. `IAssistantGateway.AskAsync` returns an `AssistantAnswer`, the text and the mode.
- AI context is turned on with one switch, `ControlPlane__AiContext__Enabled=true`, named as the GUI names the
  feature: it covers a question's query (prepare/run and the chat's Run button), saved answers, and running a
  trusted saved answer straight away, which is now on by default (`ControlPlane__AiContext__AutoRun__Enabled=false`
  turns it off). The `ControlPlane:PowerAI` section is gone: `PowerAI:Retrieval:Enabled` is `AiContext:Enabled`,
  `DefaultTopK` and `RankThreshold` are `AiContext:SavedAnswers:TopK` and `RankThreshold`, `AutoRun:*` and
  `ReportExtraction:*` moved under `AiContext`, and `AiContext:ExpandSynonyms` follows the Anthropic key unless set,
  so it no longer stops startup. `ControlPlane:DataOps:Enabled` now gates only the duplicate-key check and the
  baseline comparison; queries no longer need it. The chat capability `dataOpsRunQuery` is `runQuery`.

### Added
- **The VS Code extension on the Marketplace.** It is published as `delta-forge.sqlflow`, one package per platform
  (Windows, Linux, macOS on Apple silicon and Intel), each carrying the language server, the MCP server and the `sqlflow`
  command line built for it, signed, with the notices of every third-party component they ship and SQLFlow's wiki
  beside its reference pages. Two workflows build and publish it, and only when a person runs them
  ([Publishing it](tools/README.md#publishing-it)).
- **A host narrows SQLFlow's census to what it offers.** A census file whose top level is `narrow`, registered as a
  module's census is, withholds values of a key, withholds keys with everything below them, and rewords a key's
  description, for a product that has no reader for a source type, say; the editor, the language server and the MCP
  server then neither offer nor document what it names. An MCP host leaves pages of SQLFlow's documentation out the
  same way (`McpHost::without_docs`) ([module census files](tools/README.md#module-census-files)).
- **A key that does nothing says so.** `sqlflow validate` and every run of a flow warn about a key its loader reads past,
  misspelled or under the wrong section, with its line and what was probably meant, about an option under a file source's
  `source.options` its reader does not read or whose value it cannot (`maxRows: ten`, `header: yes`), and about `load.skipUpdateExisting` and `load.skipInsertNew` under a history,
  which ignores them
  ([loading and error contract](docs/reference/flow/overview.md#loading-and-error-contract)).
- **A run warns when an incremental source fell below its watermark.** A table recreated with its ids or dates counting
  from the start again read as one with nothing new, on every run
  ([a source that fell below the watermark](docs/reference/flow/ing-schema-incremental.md#a-source-that-fell-below-the-watermark)).
- **Every sign-in and access change is kept in an access audit,** read on Admin > Access audit, at
  `GET /api/v1/access-audit` and with the VS Code extension's Open Access Audit, and removed after
  `ControlPlane:AccessAudit:RetentionDays` (400) ([Access audit](docs/reference/concepts/access-audit.md)).
- **SQL modules kept in the repository.** A file flow, an ingestion flow and a stored-procedure flow take
  `sqlModules:`, a list of `.sql` files beside the document, each defining one procedure, function or view (in any
  layout, as SQL Server Management Studio scripts it, without its `USE`). Every run keeps them on the flow's own
  target: a missing one is created, one the database holds with another definition is replaced with `CREATE OR ALTER`
  (the replaced definition kept in the run's SQL trace, and a warning logged), one it already holds is left alone. A
  procedure is deployed before the pre-process hook that calls it; an ingestion flow's view over its target once the
  target exists. `validate` reads and checks the files, lineage reads the modules' bodies offline, and editing a file
  changes the flow in the catalog ([SQL modules](docs/reference/flow/sql-modules.md)).
- `sqlflow validate --stdio` validates each document an editor sends on standard input, one JSON request per line, as
  `validate` validates a file of an estate, from the text the editor holds and as the file at the path it gives, and
  answers each on standard output with the loader's sentences and, for a YAML error, their line and column. The
  language server keeps it running when its client names it (`initializationOptions.checker`) and shows its findings
  on the node each names, held there by its path while lines above it change; the VS Code extension names the
  command line it carries. The language engine also marks a value of the wrong kind for its key (a whole number, a
  number, true or false) and a key written twice in a block
  ([validate](docs/reference/cli/validate.md#checking-documents-for-an-editor)).
- **Changing the type of a column that already exists.** A declared type change reaches the typed view and the ingestion
  target on the next run, classified in three tiers: a widening (in place when SQL Server records it in metadata, by a
  safe rewrite with `schema.allowTableRewrite` otherwise), a checked conversion (text to a date, a number, a bit or a
  GUID, a typed column to text, a shorter text, an integer to a wide enough decimal: with the new `schema.convertTypes`,
  after every stored value is shown to convert without loss), and a manual change the engine refuses with its steps (a
  key column, a lossy change, a temporal or columnstore table, a column something references). The safe rewrite fills a
  shadow column in batches while a trigger keeps it in step, rebuilds the column's indexes and statistics on it and
  swaps it in under a short lock, keeping every row, identity and system date; a run that dies part way is finished or
  rolled back by the next. Every change is reported in run.json (`result.typeChanges`) and logged as
  `target.typechange` or `view.typechange`, at warning level until it is resolved ([Column type changes](docs/reference/concepts/column-type-changes.md)).
- Every column keeps its type history. Each change to an existing column's type a run reports (`result.typeChanges`)
  is a row of `catalog.ColumnTypeChange`, with its tier, its outcome, the values that refused it and the steps to make
  it by hand; a change the run made sets the column's type in the catalog at once. `GET /runs/{runId}/type-changes`
  answers a run's, `GET /schema-changes/columns?objectKey=&column=` a column's history, newest first. A run counts its
  warnings (`warningCount` on a run, a run list and a pipeline's last run; the CLI's run detail prints it), so a run
  that succeeded with warnings keeps the status `succeeded` and shows apart in the warning tone wherever a run's status
  does. A run's page lists its type changes, and a pipeline's page shows those its latest run left for an operator
  until a run no longer reports them. The migration `RunWarningCountAndColumnTypeHistory` adds both
  ([Column type history](docs/reference/concepts/column-type-history.md)).
- The title bar names the environment a deployment is and opens the estate's others. An estate that runs dev, test and
  prod as separate deployments gives each control plane the list (`ControlPlane:Environments:Links`, each a name, the
  address of its GUI and a description) and the one it is (`ControlPlane:Environments:Current`); the menu opens another
  environment's GUI, which signs the person in itself. `GET /environments` answers the list. The setting never stops a
  control plane: a mistake in it is left out of the title bar and logged at start, and the GUI shows nothing for an
  answer it cannot read ([Environments](docs/reference/concepts/environments.md)).
- Every run says what started it: a schedule on its own, a schedule after its parents (with the parent fire it followed),
  a person or client, an external trigger, or the command line. The runs board has a Started by column and filter
  (`/runs?startedBy=`), a run's and a group's page say it under the title, a chained run's page lists the chain of fires
  behind it back to the first link, and the schedule timeline's hover names it for each run. `GET /runs` takes
  `startedBy` and carries `startedBy` on every run, a run's read adds `causes`, a group's read carries its `startedBy`,
  and `sqlflow runs list` gains a STARTED BY column and `--started-by`
  ([What started a run](docs/reference/concepts/what-started-a-run.md)).
- A file flow reads a Microsoft Dataverse table, the data behind Power Apps, with `source.type: dataverse`: typed columns
  from the table's metadata, so a column added or lengthened in Power Apps reaches the target through schema evolution;
  an incremental `watermarkColumn` (`versionnumber` or `modifiedon`) asked of the service as a `$filter`; paging, and
  throttling waited out as long as the service asks. It signs in as the host's Azure identity or a service principal
  whose secret is a reference ([Dataverse source](docs/reference/flow/source-types/dataverse.md)).
- `SQLFLOW_NODE_CACHE` names where a node keeps its checkouts and staged flow versions. Each flow's run history sits there, and an
  incremental flow reads its watermark from it, so two environments on one machine that share the default folder share that history
  ([environment variables](docs/reference/concepts/environment-variables.md)).
- A repo's page shows a file's code. A click on a flow or any other file opens it in a code window that slides in from
  the left over the page, coloured by its kind (YAML, JSON, SQL, Markdown, scripts and configuration), resized by
  dragging its edge and maximized to read the code alone; a flow's file offers Open pipeline. It reads
  `GET /repos/{id}/file?path=`, which returns one file's text (its first megabyte; a binary file has none) and refuses a
  credential store, a file git ignores in a local-path repo, and anything outside the repository
  ([What a repository holds, and its page](docs/reference/concepts/control-plane.md#what-a-repository-holds-and-its-page)).
- A run form shows what a registered kind's flow declares a run may be given, read from its document: each parameter
  with its description and default, a list to pick from for a parameter that lists `choices` or whose kind looks its
  values up (with how often each is used, searched as you type), several values as chips, and the document's settings a
  run may change for itself with the value the document gives them. The form checks the run as you fill it in, by the
  one rule a kind resolves every run's values with, and starts nothing it would refuse. A kind describes its inputs with
  `IFlowDocumentKind.DescribeRun` and resolves with `RunValueResolution`; a module registers its lookup with
  `AddRunParameterLookup` ([Run inputs](docs/reference/concepts/run-inputs.md)).
- Schedules show what every flow they run is given when they fire: the Schedules page's **Runs with** column and values
  sheet, and Run now, list each parameter's value and where it comes from (the schedule, or the flow's default), the
  flow's run settings, and what would refuse its run, read as a fire applies the schedule
  (`GET /schedules/{id}/parameters`, [Run inputs](docs/reference/concepts/run-inputs.md#what-a-schedule-gives-each-flow)).
- Settings > Maintenance accounts for every table of the catalog's database in storage areas, each marked keep, safe to
  remove or optional, with its size, how its data leaves and what removing it costs, grouped by verdict or by subject.
  **Clean up** is the safe purge: what is safe to remove starts ticked and what is optional never is, each area shows what
  would go at the age chosen, and an admin cleans up or keeps the age as a limit; the automatic cleanup applies the limits
  and every cleanup is logged with who asked. A host module describes its own schema the same way (`IStorageContributor`,
  `AddStorageContributor`) ([Maintenance](docs/reference/concepts/maintenance.md)).
- How long things take, at every level. A schedule's list row shows how long its last fire took, and a run group's
  page when it started and ended and how long it took, both from the first flow's start to the last flow's end rather
  than the flows' durations added up. A pipeline's page shows how long its last run took and how long a run usually
  takes (the median of its newest successful runs). A run still executing counts up wherever its duration shows, and
  the hover says how long it waited in the queue. The run board's headers say how long one fire's runs took, or how
  much run time unrelated runs add up to. The API carries `startUtc` and `endUtc` on every run summary,
  `startedUtc`, `endedUtc` and `durationSeconds` on a run group, `lastStartedUtc`, `lastEndedUtc` and
  `lastDurationSeconds` on a schedule, and the new `GET /pipelines/{id}/runs/durations`; `sqlflow groups show` and
  `sqlflow schedules list` print them ([How long the last fire took](docs/reference/flow/schedule.md#how-long-the-last-fire-took)).
- Azure Storage is reached over the account's Blob or Data Lake (`dfs`) endpoint, whichever the host can reach. File
  sources, landing, exports, copies and SFTP transfers decide once per account which endpoint answers (a private
  endpoint first) and move to the other when the network refuses a request before the service processed it, so a
  network that wires only the `dfs` endpoint no longer fails with `403 AuthorizationFailure`.
  `SQLFLOW_AZURE_STORAGE_ENDPOINT` (`auto`, `blob`, `dfs`) fixes the choice; `duckdb` and `delta` sources still read
  through DuckDB's Azure extension ([Azure Storage endpoints](docs/reference/concepts/azure-storage-endpoints.md)).
- Document-envelope `mode:` on every flow kind, with a new `disabled` value. `mode: manual` was
  documented as excluding a flow from schedule fires and batch/node group runs, but only health
  checks actually parsed the key; now the envelope reads `auto | manual | disabled` for all kinds
  and projects it to the pipeline row. `disabled` deactivates a retired pipeline: excluded from all
  automatic execution and from descendant selection, exempt from the "attached to no schedule"
  sync warning, shown with a `disabled` badge, and still runnable by a direct trigger (a Node
  anchor is kept whatever its mode). Node-scoped runs select only active (`mode: auto`)
  descendants by default; a new `includeAll` ("find all") option on the trigger/preview API and a
  switch in the GUI run dialog widens a node run to its manual and disabled descendants for a
  deliberate replay. Fixes deactivated sources being pulled into "run with descendants" groups.
- `load.resetWhenConsolidated` on a file flow (default ON): a chained landing (bronze) table is reset,
  truncated at the start of the next run, once every flow that directly reads its typed view has
  completed a successful run after the landing's last successful load. One hop only: delivery to
  silver frees bronze; gold is irrelevant. The node proves delivery from the catalog's lineage graph
  and run ledger and the engine truncates only after the source read finds files, so a quiet day, a
  lagging/failed consumer, a base-table reader, a seeded table with no run history, a backfill
  bounded to a window or filter, or a direct CLI run all keep the rows, each with the blocking
  reason on the run's events. A plain forced full load keeps the gate and, when authorized, becomes
  a clean staging rebuild instead of doubling the table. Fixes landing tables growing without bound
  (the `pre` estate had accumulated 794M rows / 232 GB of already-consolidated staging data).
- A window- or filter-bounded backfill of an INCREMENTAL landing flow now takes the normal
  `load.resetWhenConsolidated` gate instead of being refused outright. A plain run of such a flow lands
  only its delta, so a slice is the same kind of load: once every direct consumer has a successful run
  after the last load, the backfill resets the landing table and lands the slice alone. Before, every
  backfill appended to rows the consumers already held, and because a plain run resets only after it
  finds new files, a source that had gone quiet never cleared them. A flow that re-lands its whole
  selection on every run (no `incremental:` block) still keeps its rows through a bounded run, since a
  reset there would leave only the slice for a consumer that rebuilds from it. The node states the
  fact on the run-context request (`incrementalLanding`); a node that does not send it is refused as
  before.
- The ing-side `load.truncateSourceWhenConsolidated` gate now scopes its target-side `MAX(watermark)`
  probe by `source.incrementalClause`, so on a shared target (several operators merging into one arc
  table) another operator's fresher load can no longer fake the catch-up and truncate un-consolidated
  landing rows.
- `incremental.lookback` on an `ing` flow: the numeric counterpart of `incremental.overlapDays`, subtracted
  from a non-date watermark's `MAX` (and, with `fetchMinValuesFromSource`, from the source `MIN`) inside the
  probe itself. A monotonic id is allocated at `INSERT` but published at `COMMIT`, so a bare `MAX` can
  advance past a row still in flight and the next run's strict `>` skips it permanently; a lookback re-reads
  that window and the keyed upsert dedupes it. Sized in key units, defaults to `0` (the previous bare `MAX`),
  and is skipped for a watermark type arithmetic does not apply to (string, binary, rowversion, float/real).
- `subscribers.<name>.notes`: free-form remarks about a consumer's STATE (stale, superseded,
  unopenable, or an incomplete dataset naming what could not be resolved), kept apart from
  `description`, which says what the consumer is for. Stored unbounded in `catalog.Subscriber`,
  searchable from `GET /lineage/subscribers`, shown in the subscriber list and details.
- `subscribers.<name>.url` (the report URL or workbook path, which already existed) is now searchable
  and shown in the subscriber list and search results. A non-http location renders as plain text
  rather than a link that silently does nothing when clicked.
- Search ranks the warehouse above the reporting layer: `objects` leads every result set and
  `subscribers` trails it, in the API payload, the workbench, and the MCP follow-up plan, because a
  bare term is far more often a table or a column than the name of a report.
- Subscribers are now a surface of the global search (`GET /search/subscribers` and the `subscribers`
  category of `/search/all`), matched on name, type, owner, description, notes, and declaring file.
  A subscriber is neither a database object nor a flow, so searching a report by name previously
  returned nothing and the consumer looked absent rather than unsearched.
- Editor support for subscriber libraries: hover, key completion, and unknown-key diagnostics,
  driven by a new `docs/reference/flow/keys.subscribers.json` key model. The analysis engine
  detects a library by its root `subscribers:` key rather than by file name.
- Initial v3 rebuild scaffold on .NET 9.
- Stateless engine (lightweight mode): infer source schema → introspect target → diff →
  generate DDL → bulk load.
- CSV source reader with type inference.
- SQL Server provider: schema introspection, DDL generation, `SqlBulkCopy` loader, CLR→SQL type
  mapping.
- YAML pipeline loader with mapping/validation.
- `sqlflow` CLI: `validate`, `plan`, `run`.
- Open-source project scaffolding: license, contribution guide, code of conduct, security policy,
  CI, and central package management.

### Removed
- The Maintenance page's Purge all buttons and the routes `GET /api/v1/maintenance/trace-storage`,
  `PUT /api/v1/maintenance/statement-retention`, `POST /api/v1/maintenance/statements/purge` and
  `POST /api/v1/maintenance/events/purge`; `/api/v1/maintenance/storage` and the storage-area routes replace them, and a
  limit set for the SQL statements carries over ([Maintenance](docs/reference/concepts/maintenance.md)).

### Fixed
- `get_doc_by_yaml_path` and the editor's Open Docs for Key Under Cursor reached only the pages whose `yamlPath` was one
  plain path, and gave a key two pages shared to the first one loaded. `build_manifest.py` now reads `yamlPath` in a
  grammar into the manifest's `yamlKeys` and refuses prose and a key two pages document for the same kinds; the lookup
  takes the document's `flowType`, `documentType` and `sourceType`, so `load` in an ingestion flow opens
  `flow-ing-load` and `source.options.rowXPath` in an XML flow opens `source-type-xml`.
  `get_doc_by_cli_command("db")` finds `cli-db`, whose `cliCommand` was a usage line
  ([manifest.json](docs/reference/README.md#manifestjson-mcp-server-surface)).
- An export split by key (`export.by: key`) left out every key below 0 and every key with a fraction between two ranges
  (99.5, with 100 to a file), without a word: the first go to a `_NegativeKeys` file, the second to the range they fall in.
  A first load chunked by key leaves out no fraction either
  ([export.by](docs/reference/flow/exp.md#exportby)).
- The inferred view over a column that landed as `datetimeoffset` (a DuckDB source's) failed when it was read, and one over
  a `float` rounded it to six digits. A column that landed with a type of its own is read as it is; a view that rounds one
  already keeps its type, and the run warns ([decision order](docs/reference/concepts/type-inference.md#decision-order)).
- A run could wait for, or fail on a deadlock with, another flow converting a column of another table: to find what depends
  on its own table it looked at every table in the database. It asks about its own only.
- Repository syncs running side by side held up and deadlocked each other. A sync locks its own rows alone now, takes the
  objects it shares with others in one order, and settles what concerns the whole estate after it has committed.
- A target column created as `bit` could not follow a source that came to hold other numbers: the run stopped and asked for a
  change by hand. `schema.allowTableRewrite: true` lets it grow into the number
  ([tiers](docs/reference/concepts/column-type-changes.md#the-three-tiers)).
- The chat assistant failed a question at Azure AI Foundry's first transient failure, even when Foundry's own message
  asked the caller to retry: only a 429 or a 503 before the answer started was sent again. The Foundry and OpenAI
  gateway now also retries a 500, 502 or 504 and a request that got no answer, and runs a stream again that broke before
  it completed (cut, closed early, or a streamed `server_error`) while nothing has reached the chat; after a tool call or
  answer text it fails and says why it was not retried. A streamed error shows its message instead of the whole event
  ([When the provider fails](docs/reference/guides/chat-assistant.md#when-the-provider-fails)).
- The language engine refused every YAML anchor and alias as a syntax error (`an anchor (&name) is not read here`),
  though the loaders read them, so a document that wrote a block once (`from: &amount`) and used it again
  (`from: *amount`) was marked broken in the editor, in the GUI and by the MCP server's `validate_flow` while it ran.
  An alias now reads as a copy of the block its anchor marks, as the loaders read it: what it brings in is checked under
  the key it stands at, and a finding about it is marked on the alias. An alias inside the block its own anchor marks,
  and aliases that repeat more than 100,000 values, are syntax errors. Each check reads the document once, where it read
  it twice to find a key written twice in one block, and takes about half the time it did.
- The language server painted every key as a `property` semantic token over the YAML grammar's colour, which most
  themes colour as a variable or not at all, and sent no tokens while a line was half typed, so a document's colours
  came and went in VS Code. It sends only an enum value its key allows. A YAML syntax error is marked on its whole line
  instead of one character, no longer hides every other finding (the keys above it are still checked and coloured),
  and a required key missing is marked on the `flowType` or first key instead of an empty range at the top.
- A schedule whose cron date never comes (`0 0 31 2 *`, 31 February) stays parked: a sync, or an API create, stores no
  next fire for it, where it armed it at the sync time. The scheduler then claimed that occurrence, parked it and stamped
  a fire that ran nothing, and every schedule chained behind it fired its whole member set, once per sync of the
  repository. A claim that parks a schedule no longer counts as a fire, so a catalog already in that state stops
  without a change of its own ([Schedules](docs/reference/flow/schedule.md#from-yaml-to-the-catalog-sync-semantics)).
- The Schedules page names the schedules a chained schedule fires behind ("after land-files"), where it showed a bare
  dash: the GUI read a field the API does not send (`afterSchedule`, for `afterSchedules`). The schedule timeline labels
  such a lane "after ..." instead of "manual", and a cron whose date never comes shows a next fire of "never", saying why
  on hover ([Schedules](docs/reference/flow/schedule.md)).
- A document whose `flowType` is unknown is refused with a menu that names all fourteen built-in kinds: `sftp` was missing
  from it. The flow overview counts the fourteen kinds it lists, where it said twelve, and gives an `api` flow its three
  transports (HTTP, SFTP, Azure Table), not S3; the copy page documents the S3 endpoint a `cpy` flow already has, with
  its `accessKeyRef`, `secretKeyRef` and `region` ([Anatomy of a flow file](docs/reference/flow/overview.md),
  [Copy flow](docs/reference/flow/cpy.md)).
- The Schema changes page lists its databases. `GET /api/v1/schema-changes/databases` answered 500 on every catalog, because its
  ordering could not be translated to SQL.
- Flows running side by side on a fresh database no longer fail on the schema they share. Each found it missing and created it, and
  all but the first failed with "There is already an object named ...", so a first run depended on timing.
- A copy flow with a relative location runs from the repository on a node, as a file flow does. It ran from a snapshot of its YAML
  alone, where the files it names are not there ([cpy](docs/reference/flow/cpy.md)).
- An unquoted decimal in a flow keeps what the document wrote. Where a document holds a value of any shape (a stored
  procedure or invoke parameter, a translate template's constant) it was read in single precision, so 0.1 reached the run as
  0.100000001 and a value past about seven significant digits moved.- A copy flow's relative locations resolve against the flow file's own folder, as every other kind's do. They resolved
  against the working directory, so a copy flow in a repository failed on a node
  ([cpy](docs/reference/flow/cpy.md)).
- A node whose run slots were all full sat out its long poll when a run ended, up to 30 seconds, whenever it had a free
  compute slot, so short flows ran in bursts. The poll it already has parked now takes the next run the moment one is
  reported finished ([worker](docs/reference/cli/worker.md#the-poll)).
- A repo's folders stay shut until they are opened. Opening a project on a repo's page or the Pipelines page unfolded
  every folder that held a flow, with every file beside it, so a repository keeping thousands of files beside its
  flows listed them all; a project now opens onto its top-level folders, each opening one level at a time. A search
  opens only the folders on the way to the rows it matched, and a project it matches by name opens with its folders shut
  ([What a repository holds, and its page](docs/reference/concepts/control-plane.md#what-a-repository-holds-and-its-page)).
- Every run says how long it took, whatever its flow kind. An ingestion run's duration was dropped because it is a
  fraction of a second, and a kind a host module registers reports none, so those runs showed when they ran and never
  how long. A run whose kind reports no duration is now timed from its start to its end, a run failed, cancelled or
  interrupted without an artifact from its hand-out to its end, and the migration `RunDurationFromStartAndEnd` gives
  the runs already recorded theirs. The Insights page's averages, slowest runs and slowdown alerts read these
  durations too ([How long a run took](docs/reference/concepts/shadow-catalog.md#how-long-a-run-took)).

### Security
- **A browser's Entra session ends one token lifetime after Entra last confirmed the account.** The session token
  carries that moment (`idp_time`), a roll with a fresh ID token sets it again, and a roll without one keeps it, so an
  account blocked or removed in Entra keeps its browser session at most `AccessTokenMinutes` rather than to
  `SessionMaxDays`. A device token rolls as before
  ([sessions roll](docs/reference/concepts/authentication-and-identity.md#sessions-roll-they-do-not-expire-under-the-user)).
- **`landing.protect` reads XML without a document type declaration,** as the XML source reader and the acquire reader
  do, so a payload that declares one is refused rather than having its entities expanded
  ([data protection at the landing boundary](docs/reference/flow/api.md#data-protection-at-the-landing-boundary)).
- **A session acts with its account as it stands, at every request.** Deactivating or deleting a user, or deleting
  their role, refuses their session, device and assistant tokens at the next request, and a demotion narrows them at
  once, as for a personal access token, rather than at the session's next renewal
  ([sessions roll](docs/reference/concepts/authentication-and-identity.md#sessions-roll-they-do-not-expire-under-the-user)).
- **A token carrying only the node scope reaches the node protocol and nothing else**
  ([authentication and identity](docs/reference/concepts/authentication-and-identity.md#tokens-scopes-and-roles)).
- **Stored errors and log lines are redacted of bearer and Authorization credentials, URL passwords, signed-URL
  signatures and JSON secret fields,** and an unexpected failure is logged as redacted text
  ([secret hygiene](docs/reference/concepts/connections-and-secrets.md#secret-hygiene-warnings-and-redaction)).
- **The control plane and the GUI image send browser hardening headers and a Content-Security-Policy.**
- **An unzip stops a zip bomb:** an archive past 100,000 entries, 16 GiB extracted or 250 times its compressed size
  fails its run ([Copy flow](docs/reference/flow/cpy.md#operations)).
- Setting a limit and cleaning up on the Maintenance page need the admin scope; until now any signed-in user could change
  the SQL statements' retention and delete every statement and run event
  ([Maintenance](docs/reference/concepts/maintenance.md)).

[Unreleased]: https://github.com/TahirRiaz/SQLFlow/commits/master
