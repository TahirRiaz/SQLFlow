---
id: wiki-sql-modules-kept-in-the-repository
title: "A flow keeps its procedures, functions and views in .sql files beside it, deployed only when the database differs"
type: decision
summary: "Why sqlModules takes files only, deploys to the flow's own target, compares with sys.sql_modules instead of a marker, lets the repository win, and never drops."
keywords:
  - sqlmodules
  - stored procedure
  - create or alter
  - why not inline sql in yaml
  - why no marker
  - sys.sql_modules
  - deferred name resolution
  - hand edit
  - drift
  - rejected alternatives
sourceRefs:
  - src/SqlFlow.Yaml/YamlDocumentParts.cs
  - src/SqlFlow.SqlServer/SqlModules/SqlModuleScript.cs
  - src/SqlFlow.SqlServer/SqlModules/SqlModuleFiles.cs
  - src/SqlFlow.SqlServer/SqlModules/SqlServerModuleDeployer.cs
  - src/SqlFlow.SqlServer/Ingestion/IngestionFlowRunner.cs
  - src/SqlFlow.SqlServer/Ingestion/TargetProcessHooks.cs
  - src/SqlFlow.Core/Engine/FlowRunner.cs
  - src/SqlFlow.Execution/DocumentLoader.cs
  - src/SqlFlow.Catalog/CatalogSync.cs
  - src/SqlFlow.Catalog/CatalogEntities.cs
  - src/SqlFlow.Node/RunWorker.cs
  - src/SqlFlow.Lineage/Collection/FlowSetCollector.cs
referenceRefs:
  - flow-sql-modules
  - flow-hooks
  - flow-ing
  - flow-sp
related:
  - wiki-chaining-flows-through-the-lake
updated: 2026-12-10
---

# A flow keeps its procedures, functions and views in .sql files beside it, deployed only when the database differs

## The gap

A file flow's and an ingestion flow's pre- and post-process hooks, and a stored-procedure flow's step, call procedures
that had to exist in the database already. Someone created them by hand in each environment, so a flow tested in one
environment did not carry what it needed to the next. The workaround estates used was a `CREATE OR ALTER PROCEDURE`
inlined in a file flow's `preProcess` list: it altered the procedure on every run (a schema-modification lock, the plan
cache dropped), it put the procedure in whichever landing flow happened to run first, and it could not work in an
ingestion flow at all, whose hook is one batch sent verbatim (`TargetProcessHooks`): a procedure's body runs to the end
of its batch, so an `EXEC` written after it becomes part of the procedure. Compatibility views over an ods table had
the same gap and were kept as a hand-run `compat_views.sql`.

What was built is documented in `flow-sql-modules`; this page records why it is shaped this way.

## Files only, never SQL in the YAML

`sqlModules:` lists paths. An inline form (`definition: |` with the body) was proposed and rejected: a procedure pasted
into a YAML block scalar has to be re-indented under its key, a tab where the scalar's indentation is expected breaks
the document, a folded scalar (`>`) joins the lines so every `--` comment swallows the rest of the body, and a long
body buries the flow's own keys. A `.sql` file is read byte for byte, keeps the layout its author and SQL Server
Management Studio gave it, and is what a database tool opens. The file form also matched how procedures already sat
next to flows in samples and estates, created by hand from there.

A path must stay inside the document's folder (no `..`, drive, URL or reference): the file has to be in the repository
with the flow, and a node must never be pointed at a file outside the checkout it materialized.

## One target: the flow's own

A module goes where the flow works, with no key to send it elsewhere: a server or database per entry was proposed and
rejected as illogical, since a flow's procedure belongs with the flow's target. For a file flow and an ingestion flow
that is the database the target connection opens: the ingestion runner writes its target with two-part names there,
and the database part of `target.object` is the object's identity in lineage, not where the run writes. A
stored-procedure flow executes `procedure.object`'s three-part name, so its modules go to that database. A `USE` in a
file is refused rather than honoured, because the database's name differs between environments and the flow already
names its target.

## A list on the flow, not a flow kind of its own

A separate document kind that only deploys modules was considered: one owner per module, and lineage would order it
first. It was not built, because a run of the calling flow alone (a manual run, a first run on a fresh database) would
fail on the missing procedure unless the deploying flow ran first, and every procedure would need a second document.
On the flow, the module and its caller cannot be separated. Lineage gives the ordering anyway: the declaring flow
records `Creates` on each module, and the graph builder already orders a `Requires` (an `EXEC`) and a read after the
object's creator.

## Compared with the database, not with a marker

A run must deploy only when the module changed. Storing a hash beside the module (an extended property) or in the
catalog was rejected: an extended property is one more write and misses an edit made to the object by hand, and the
catalog is not there for a run from the command line. The database is compared directly, which needs SQL Server's
exact behaviour, checked on a server:

- `sys.sql_modules` keeps the text a module was created with, comments before `CREATE` included, but rewrites a leading
  `ALTER` or `CREATE OR ALTER` to `CREATE`. So a run compares from the object keyword on (`SqlModuleScript.BodyOf`),
  with line endings made LF so a node on Windows and one on Linux never take turns replacing the same module.
- `QUOTED_IDENTIFIER` and `ANSI_NULLS` are stored per module (`uses_quoted_identifier`, `uses_ansi_nulls`), and a tool
  such as `sqlcmd` creates modules with `QUOTED_IDENTIFIER OFF` unless told otherwise. They are part of the comparison,
  and a deploy sets them as the file declares, in a session that is never pooled, so no later user of a connection
  inherits them.
- An encrypted module's definition reads back as NULL, so it could never be compared: `WITH ENCRYPTION` is refused.

## The repository wins, and says so

When the database holds another definition, the file's replaces it. Refusing to overwrite a definition SQLFlow did not
deploy was the alternative; it needs exactly the marker rejected above, and it would block every environment where a
procedure already existed from before. The run keeps the definition it replaced in its SQL trace and logs a warning.
Without a marker a changed file and an edit made by hand look the same, so a deliberate change also logs that warning,
once per environment.

## When each kind deploys

SQL Server resolves the tables a procedure, a scalar function or a multi-statement table-valued function names when it
runs, so those can be created before the tables exist; a view and an inline table-valued function are bound to their
tables when created, and fail if a table is missing. An ingestion flow's pre-process hook runs before the run's schema
sync creates the target on a first run, so an ingestion flow deploys the first group before the hook and the second
(with anything schema-bound) once the target exists, before the load. A file flow applies its schema before its hook,
so it deploys everything there.

## Never dropped

`CREATE OR ALTER` cannot change an object's type (SQL Server answers error 2010), and dropping would lose the object's
permissions and break what depends on it. An object of another type under a module's name fails the run naming both,
and removing a file from the list leaves its object in the database.

## Running from the catalog

A node runs a flow from the catalog's snapshot of its YAML when it can, which holds one text per content hash
(`CatalogFlowVersion`). Carrying module files in the snapshot would have meant a new shape for that table and for the
protocol that serves it. A flow that lists modules runs from its commit's checkout instead, as one that reads a
relative local file already did (`RunWorker.RequiresRepoTree`), and its content hash covers the module files
(`CatalogSync`), so editing only a `.sql` changes the flow.

## The name

`sqlModules` follows SQL Server's own term (`sys.sql_modules`) for what the list holds. `storedProcedures` and
`spModules` were proposed and set aside because the list also holds functions and views; plain `modules` already names
the extensions a product registers with SQLFlow.
