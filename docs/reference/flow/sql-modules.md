---
id: flow-sql-modules
title: "SQL modules: sqlModules"
type: flow-reference
summary: ".sql files beside a file, ing or sp flow, each one procedure, function or view kept on its target: created if missing, replaced only when it changed."
keywords:
  - sqlmodules
  - stored procedure
  - create or alter
  - sql file
  - view
  - function
  - deploy
  - sys.sql_modules
  - quoted_identifier
yamlPath: sqlModules
related:
  - flow-hooks
  - flow-ing
  - flow-sp
  - flow-overview
sourceRefs:
  - src/SqlFlow.Yaml/YamlDocumentParts.cs
  - src/SqlFlow.Yaml/FlowYaml.cs
  - src/SqlFlow.Yaml/IngestionYaml.cs
  - src/SqlFlow.Yaml/StoredProcedureYaml.cs
  - src/SqlFlow.Core/SqlModules/SqlModule.cs
  - src/SqlFlow.Core/SqlModules/SqlModuleFile.cs
  - src/SqlFlow.Core/SqlModules/SqlModuleDeployment.cs
  - src/SqlFlow.SqlServer/SqlModules/SqlModuleScript.cs
  - src/SqlFlow.SqlServer/SqlModules/SqlModuleFiles.cs
  - src/SqlFlow.SqlServer/SqlModules/SqlServerModuleDeployer.cs
  - src/SqlFlow.Execution/DocumentLoader.cs
  - src/SqlFlow.Core/Engine/FlowRunner.cs
  - src/SqlFlow.SqlServer/Ingestion/IngestionFlowRunner.cs
  - src/SqlFlow.SqlServer/StoredProcedures/StoredProcedureFlowRunner.cs
  - src/SqlFlow.Lineage/Collection/FlowSetCollector.cs
  - src/SqlFlow.Catalog/CatalogSync.cs
  - src/SqlFlow.Node/RunWorker.cs
  - samples/sql-modules/refresh-order-totals.flow.yaml
  - samples/sql-modules/orders-ingestion.flow.yaml
---

# SQL modules: sqlModules

A flow's hooks and its stored-procedure step call procedures, functions and views that have to exist in the database. `sqlModules:` keeps them in the repository instead: each entry names a `.sql` file beside the flow document that defines one procedure, function or view, and every run of the flow makes the database hold that definition. A module the database lacks is created; one the database holds with another definition is replaced with `CREATE OR ALTER`, which keeps its permissions; one the database already holds is left alone, with no DDL run. A flow moved from a test environment to production brings its modules with it, and nothing is created by hand.

`sqlModules:` is read by three kinds: a file flow (no `flowType`), an ingestion flow (`flowType: ing`) and a stored-procedure flow (`flowType: sp`). A module always goes to the flow's own target, in the target's database; there is no key to send it anywhere else.

```yaml
flowType: sp
name: refresh-order-totals
connections:
  dwh: ${env:SQLFLOW_DW}
sqlModules:
  - sql/dbo.usp_RefreshOrderTotals.sql
procedure:
  server: dwh
  object: DW.dbo.usp_RefreshOrderTotals
```

Full samples: samples/sql-modules/refresh-order-totals.flow.yaml (a stored-procedure flow that defines the procedure it runs) and samples/sql-modules/orders-ingestion.flow.yaml (an ingestion flow with a pre-process procedure and a view over its target).

## Key reference

| Key | Type | Required | Default | Description |
| --- | --- | --- | --- | --- |
| `sqlModules` | list of strings | no | `[]` | Paths of `.sql` files relative to the document's folder and inside it, each defining one procedure, function or view. |

An entry is a path, never SQL: a module is written in its own file, so its text keeps its layout and the YAML stays readable. The loader (`YamlDocumentParts.MapSqlModules`) refuses, with the document's path:

| Entry | Message |
| --- | --- |
| blank | `'sqlModules[<i>]' is blank; name a .sql file in the document's folder.` |
| absolute, a drive, a URL, a `${...}` reference, or a `..` segment | `'sqlModules[<i>]' is '<path>'; it must be a path relative to the document's folder and inside it (no '..', drive, URL or reference), so the file is in the repository with the flow.` |
| not a `.sql` file | `'sqlModules[<i>]' is '<path>', which does not name a .sql file.` |
| listed twice | `'sqlModules' lists '<path>' more than once.` |

Backslashes are read as `/`, so a path written on Windows resolves the same on a Linux node.

## What a module file holds

The file is parsed with the T-SQL parser, so its layout does not matter: any case, indentation and comments, `GO` separators, and a `GO` inside a string or a comment. It holds exactly one `CREATE`, `ALTER` or `CREATE OR ALTER` of a procedure, a function (scalar, inline table-valued or multi-statement) or a view, and before it, at most what SQL Server Management Studio scripts around a module:

- `SET ANSI_NULLS ON|OFF` and `SET QUOTED_IDENTIFIER ON|OFF`. Their values are the module's settings (ON when the file sets none); SQL Server stores both with the module.
- The `/****** Object: ... ******/` banner and any other comment.
- A `DROP` of the same object: bare, `DROP ... IF EXISTS`, or under an `IF` with no `ELSE`. It is never run: a deploy replaces the object with `CREATE OR ALTER`.

So the file "Script Procedure as > CREATE To" writes is accepted as it is, except for its `USE` line. Everything else is refused when the document loads, on `sqlflow validate` and on every run, with the file's full path and the line:

| File | Refusal |
| --- | --- |
| `USE [db]` | `USE [db]: remove it. A module is created in the flow's own target database, whose name differs from one environment to the next.` |
| a second object | `defines a second object; a sqlModules file defines exactly one (the first is on line <n>).` |
| any other statement (`GRANT`, `INSERT`, `EXEC`, ...) | `<WORD> is not part of a module definition. ...` |
| an unqualified name | `names [x] without a schema; write [dbo].[x] or its own schema. ...` |
| a database in the name | refused by the parser: SQL Server takes no database prefix on these statements |
| `WITH ENCRYPTION` | `is WITH ENCRYPTION, so its definition cannot be read back to tell whether the database already holds it; remove the option.` |
| a CLR module, a numbered procedure | refused, each with its reason |
| no module, an empty file, T-SQL that does not parse | refused, the parse errors with line and column |

The file is read as UTF-8 (a byte order mark is fine, and UTF-16 with one); any other encoding is refused rather than read with its accented letters replaced. A file over 4 MiB is refused, and so are two files of one flow that define the same object.

## Where each kind deploys them

Every module goes to the database the flow targets: for a file flow and an ingestion flow, the database its target connection opens, where the run writes the target; for a stored-procedure flow, the database part of `procedure.object`, where the procedure is executed.

| Kind | When |
| --- | --- |
| File flow | Stage `target.modules`: after the target's schema DDL (`schema.apply-ddl`) and before `preProcess`, so the target exists and a hook can call the modules. |
| `flowType: ing` | Two points. Procedures and functions that are not schema-bound may name a table that does not exist yet (SQL Server resolves their names when they run), so they are deployed before `preProcess`. Views, inline table-valued functions and anything `WITH SCHEMABINDING` or natively compiled are bound to their tables when SQL Server creates them, so they are deployed once the target's schema sync has run, before any data moves. On a first run the target does not exist before the load; this order is what lets a view over it be declared. |
| `flowType: sp` | After the procedure's server resolves and before the parameters resolve and the procedure runs: the procedure may be one of the modules, and a parameter's `selectExp` may call another. |

At each of these points the modules deploy in the order the list names them, so a view that reads another view comes after it. A view or function bound to a table another flow writes needs that table to exist when this flow runs; declare it on the flow that writes the table.

## Deployed only when it changed

The database itself is what a run compares with, so nothing is stored beside a module. For each module the deployer reads `sys.objects` and `sys.sql_modules` under the module's name:

- **No object**: the module is created.
- **An object of another type** (a table, a view where the file defines a procedure, a scalar function where it defines a table-valued one): the run fails, naming both. `CREATE OR ALTER` cannot change an object's type, and a deploy never drops one.
- **The same definition**: nothing runs. SQL Server keeps the text a module was sent with, but rewrites its leading `ALTER` or `CREATE OR ALTER` to `CREATE`, so the comparison starts at the object keyword (`PROCEDURE`, `FUNCTION`, `VIEW`) and runs to the end, with line endings LF and trailing white space trimmed; `QUOTED_IDENTIFIER` and `ANSI_NULLS` must match too. Comments are part of the definition, so a changed comment is a changed module.
- **Another definition**: the definition the database held is written to the run's SQL trace first, then the file's is deployed.

A deploy runs in a session of its own (never pooled): `SET QUOTED_IDENTIFIER <on|off>; SET ANSI_NULLS <on|off>;` as the file declares, then `CREATE OR ALTER` followed by the file's definition from its object keyword to the end of its batch, line endings LF, so a node on any system deploys the same text.

Removing an entry from `sqlModules:` stops the flow keeping that module; the object stays in the database until someone drops it.

## What a run reports

| Outcome | Run log | SQL trace |
| --- | --- | --- |
| created | info: `created procedure [dbo].[x] from sql/dbo.x.sql` | step `modules.deploy`: the `SET` line and the `CREATE OR ALTER` |
| replaced | warning: `replaced procedure [dbo].[x]: the database held a definition other than sql/dbo.x.sql's; the replaced one is in the run's SQL trace (step modules.replaced)` | step `modules.replaced`: the definition the database held, under a comment saying it was never executed; then step `modules.deploy` |
| unchanged | debug: `procedure [dbo].[x] already matches sql/dbo.x.sql` | nothing |

A replace is a warning because the run cannot tell an edit to the file from an edit made to the object outside the repository; either way the repository's definition wins and the one it replaced is kept in the trace. A failed deploy fails the run, attributed to the statement that raised it.

The login a flow runs as needs, in the target database, `CREATE PROCEDURE`, `CREATE FUNCTION` or `CREATE VIEW` and `ALTER` on the module's schema to create a module, `ALTER` on an existing one to replace it, and the right to read its definition for the comparison (`VIEW DEFINITION`, which an owner has). A definition the login cannot read, or an encrypted one made outside the repository, never matches, so it is replaced on every run.

## Lineage

Lineage reads the module files the way a run does. The flow records that it creates each module (`Creates`), and each module's body, parsed from its file, becomes the module's own declared lineage, as a procedure's body read from `sys.sql_modules` does on a connected sync. So:

- an ingestion flow whose hook executes the procedure, or a stored-procedure flow that runs it (both record `Requires`), and a flow that reads the view run after the flow that creates it;
- a flow that executes the procedure inherits what its body reads and writes, without a connected sync.

A module file that is missing or is not one module is reported as a lineage warning, and the flow's other lineage stands.

## Running from the catalog

A node runs a flow from the catalog's snapshot of its YAML when it can. A flow that lists `sqlModules` needs its files beside it, so a node runs it from the checkout of its commit, as it does a flow that reads a local file. The catalog's content hash of such a flow covers its module files as well as its YAML (`CatalogSync`): editing only a `.sql` file changes the flow, and the next sync records it.

## See also

- [Process and invoke hooks](hooks.md)
- [Ingestion flows (flowType: ing)](ing.md)
- [Stored-procedure flow (flowType: sp)](sp.md)
- [Anatomy of a flow file](overview.md)
