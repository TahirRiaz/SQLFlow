# SQLFlow

**Write the pipeline in YAML. SQLFlow writes the SQL.**

This is a whole pipeline, not the start of one:

```yaml
flowType: ing
name: orders-ingestion

connections:
  erp: ${env:SQLFLOW_SRC}
  dwh: ${env:SQLFLOW_DW}

source:
  server: erp
  object: AdventureWorks.Sales.Orders

target:
  server: dwh
  object: DW.raw.Orders

load:
  keyColumns: [OrderID]
```

SQLFlow reads the source, looks at the live target and generates the ETL as it runs. It creates the table on the first
run, adds a column the day the source grows one, and updates only the rows that changed: no stored procedures to keep in
step, no hand-written `MERGE`, never a blind reload. This extension is where you write those files, and where you watch
them run.

## Why it pays off

- **A new source is a pull request, not a project.** A dozen reviewed lines of YAML in git, for SQL Server tables,
  files in the lake (CSV, Parquet, JSON, Excel, XML), APIs and SFTP drops.
- **Schema drift stops being an incident.** New source columns land on the next run, and a key match that would remove
  more rows than you allow waits for a person to approve it.
- **Mistakes caught as you type, not at 2 a.m.** Completion, hover docs and problems for every key of every flow kind,
  offline and with no sign-in, from the same rules the engine loads them with.
- **Your whole estate, inside the editor.** Flows, runs, schedules and reports, and lineage traced from the SQL itself
  down to the column, as the workbench's own pages in editor tabs, in your theme.
- **An assistant that knows your estate.** Ask VS Code's chat, Claude Code, Cursor or Codex which flows feed a table,
  why last night's run failed, or what a change will touch. It reads SQLFlow's metadata, never your rows, unless an
  administrator has opened a table to questions about its data.
- **Start with one file.** `sqlflow plan` and `sqlflow run` work on a single flow with no control database and no setup,
  and the command line comes in this package. The platform is the upgrade, not the entry fee.

## Get started

1. Open a folder of flow files (`*.flow.yaml`), or save the example above as `orders-ingestion.flow.yaml`.
2. Start typing: completion, hover and problems need no sign-in.
3. In the integrated terminal, `sqlflow plan orders-ingestion.flow.yaml` previews what a run would change, changing
   nothing, and `sqlflow run orders-ingestion.flow.yaml` runs it.
4. To see runs, schedules and lineage, add your control plane in the SQLFlow side bar and sign in.

VS Code 1.101 or later, on Windows, Linux and macOS (Apple silicon and Intel). The language server, the MCP server and
the command line come in the package, signed. No telemetry.

## Open source

SQLFlow is open source, under the GNU GPL 3.0 or later.

- [TahirRiaz/SQLFlow](https://github.com/TahirRiaz/SQLFlow): the source, the documentation and
  [issues](https://github.com/TahirRiaz/SQLFlow/issues).
