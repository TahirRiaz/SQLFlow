# SQLFlow

[![CI](https://github.com/TahirRiaz/SQLFlow/actions/workflows/ci.yml/badge.svg)](https://github.com/TahirRiaz/SQLFlow/actions/workflows/ci.yml)
[![License: GPL v3](https://img.shields.io/badge/License-GPLv3-blue.svg)](LICENSE)
[![.NET 10](https://img.shields.io/badge/.NET-10.0-512BD4.svg)](https://dotnet.microsoft.com/)

**Metadata-driven, self-evolving ETL for SQL Server. Pipelines are YAML in git; SQLFlow writes the SQL.**

SQLFlow reads a source, looks at the live target schema, and **generates the ETL on the fly**: the
`CREATE`/`ALTER` that evolves the target and the bulk load that moves the data. You describe *what*
a pipeline does in a small YAML file, and SQLFlow works out *how*, from landing raw files and API
payloads in the lake, through typed staging, to keyed, incremental, versioned warehouse tables.

Around that engine sits a complete data platform:

- a **control plane** that syncs your flow repositories into a catalog, schedules them, and
  dispatches runs to **worker nodes** that pull their work, so they can run inside a private network;
- **lineage** computed from the SQL itself, down to the column, across the whole estate;
- a **web workbench**, a **command line**, a **VS Code extension**, and an **MCP server**;
- an **AI assistant**, in the workbench and in Slack, that answers questions about the estate and,
  over tables an admin has approved, about the data in it.

A single flow file still runs entirely on its own: `sqlflow plan` and `sqlflow run` need no control
database and no setup. The platform is the upgrade, not the entry fee.

> This is **SQLFlow v3**, a rebuild on .NET 10. The earlier v2 (a Blazor UI over a SQL Server
> metadata database) is preserved at the [`v2`](https://github.com/TahirRiaz/SQLFlow/tree/v2) tag;
> see [SQLFlow v2](#sqlflow-v2) below.

## Onboarding

Seven videos on SQLFlow v3, in the order to watch them: what a flow is and which kind to choose,
how a load takes only what changed, how a table grows and why its key changes with care, and how
the control plane runs flows after a merge and spreads them over workers. They come from
[OSDU Delivery](https://github.com/TahirRiaz/osdu-delivery), a product built on SQLFlow, so their
examples carry well logs to the OSDU data platform; what they teach is SQLFlow itself. Every video
is on the [osdu-delivery YouTube channel](https://www.youtube.com/@osdu-delivery).

<table>
<tr>
<td width="38%" valign="top"><a href="https://www.youtube.com/watch?v=mKiH-NVASZs"><img src="https://img.youtube.com/vi/mKiH-NVASZs/maxresdefault.jpg" width="100%" alt="The code doesn't change: AI-driven data pipelines with SQLFlow"></a></td>
<td width="62%" valign="top">
<h3>01 <a href="https://www.youtube.com/watch?v=mKiH-NVASZs">The code doesn't change</a> (8:09)</h3>
<p>A pipeline is a short YAML file, not a program: the engine reads the source and the live target
and writes the SQL itself. So an agent writes configuration, checked by the key census and the
loader, that reaches git only as a pull request a person reviews and merges, and it never sees a
secret's value.</p>
</td>
</tr>
<tr>
<td width="38%" valign="top"><a href="https://www.youtube.com/watch?v=iOKVHiBvuiY"><img src="https://img.youtube.com/vi/iOKVHiBvuiY/maxresdefault.jpg" width="100%" alt="SQLFlow's 14 flow types explained: choosing the right data pipeline"></a></td>
<td width="62%" valign="top">
<h3>02 <a href="https://www.youtube.com/watch?v=iOKVHiBvuiY">SQLFlow's 14 flow types</a> (6:34)</h3>
<p>A flow is one YAML file, and its <code>flowType</code> says which kind it is. Two questions
choose one, where the data is now and where it must go: API, SFTP and Copy move data, File and
Ingestion load tables, Export and Translate deliver it, and Batch runs flows in lineage order.
Lineage descriptions (<code>lin</code>) and reports (<code>rpt</code>) came after the video;
<a href="#what-a-flow-can-do">What a flow can do</a> lists all sixteen.</p>
</td>
</tr>
<tr>
<td width="38%" valign="top"><a href="https://www.youtube.com/watch?v=-zZ92xhjo2Q"><img src="https://img.youtube.com/vi/-zZ92xhjo2Q/maxresdefault.jpg" width="100%" alt="How SQLFlow knows what changed: incremental loading and backfills"></a></td>
<td width="62%" valign="top">
<h3>03 <a href="https://www.youtube.com/watch?v=-zZ92xhjo2Q">How SQLFlow knows what changed</a> (7:12)</h3>
<p>The source sends everything and almost nothing changed: the table itself remembers how far a
flow got, a file is new when its date is, a row has changed when the hash of its data has, and a
backfill is a run with a window, not an edit to the YAML.</p>
</td>
</tr>
<tr>
<td width="38%" valign="top"><a href="https://www.youtube.com/watch?v=QLyOcJC1p78"><img src="https://img.youtube.com/vi/QLyOcJC1p78/maxresdefault.jpg" width="100%" alt="Schema evolution without breaking data pipelines"></a></td>
<td width="62%" valign="top">
<h3>04 <a href="https://www.youtube.com/watch?v=QLyOcJC1p78">Schema evolution without breaking pipelines</a> (9:43)</h3>
<p>A new source column travels down the chain on its own: the file flow adds it to the landing
table, the typed view is rebuilt on every run, and each ingestion flow after it adds the column
with one guarded statement. Columns are added and widened, never dropped, narrowed or tightened,
and a widening that would rewrite a table waits until <code>schema.allowTableRewrite</code> allows
it.</p>
</td>
</tr>
<tr>
<td width="38%" valign="top"><a href="https://www.youtube.com/watch?v=_vX8CG6cexI"><img src="https://img.youtube.com/vi/_vX8CG6cexI/maxresdefault.jpg" width="100%" alt="Why changing a SQLFlow key breaks your load, and how to fix it"></a></td>
<td width="62%" valign="top">
<h3>05 <a href="https://www.youtube.com/watch?v=_vX8CG6cexI">Why changing a key breaks your load</a> (7:19)</h3>
<p>A key lives in two places: the flow, read on every run, and the unique index the table was
built with. Change the flow alone and inserts fail; the rule is the table first, then the flow,
with a key type SQL Server can index, or a hash key when the source has none.</p>
</td>
</tr>
<tr>
<td width="38%" valign="top"><a href="https://www.youtube.com/watch?v=gdtSVMXTKO4"><img src="https://img.youtube.com/vi/gdtSVMXTKO4/maxresdefault.jpg" width="100%" alt="External triggers: merge, run, get the result"></a></td>
<td width="62%" valign="top">
<h3>06 <a href="https://www.youtube.com/watch?v=gdtSVMXTKO4">Merge, run, get the result</a> (3:38)</h3>
<p>A merge in GitHub runs its schedules without waiting for the clock: the workflow signs in with
OpenID Connect and no stored secret, the control plane runs the commit just merged, a repeated
request runs once, and the result comes back to the job
(<a href="docs/reference/concepts/external-triggers.md">external triggers</a>).</p>
</td>
</tr>
<tr>
<td width="38%" valign="top"><a href="https://www.youtube.com/watch?v=dWWn6n5LVeo"><img src="https://img.youtube.com/vi/dWWn6n5LVeo/maxresdefault.jpg" width="100%" alt="Scaling: why 5,000 records ran on one worker"></a></td>
<td width="62%" valign="top">
<h3>07 <a href="https://www.youtube.com/watch?v=dWWn6n5LVeo">Why 5,000 records ran on one worker</a> (9:52)</h3>
<p>Workers ask for their work and the control plane decides. The pool counts runs, not rows: it
grows only when every run slot is taken, shrinks when a worker sits idle, never below its floor,
and never cuts off a running run. A run that fans out over member runs can give each one a whole
worker.</p>
</td>
</tr>
</table>

OSDU Delivery's [onboarding](https://github.com/TahirRiaz/osdu-delivery/blob/main/ONBOARDING.md)
has all 29 of its videos, these seven among them, with a
[codebase walkthrough](https://www.youtube.com/watch?v=e8JjaGrbglE) (12:58) of the line between
SQLFlow and a module built on it.

OSDU Delivery is developed at
[TahirRiaz/osdu-delivery](https://github.com/TahirRiaz/osdu-delivery). A fork of it,
`equinor/osdu-delivery`, exists in Equinor's GitHub organization, but Equinor has not adopted
OSDU Delivery in its integration with OSDU.

## Talks and demos

Recorded at the annual **BouvetOne** developer conference, in Norwegian. These present the v2
engine; the v3 rebuild in this repository keeps the same ideas behind a YAML-first surface.

| | |
| --- | --- |
| [<img src="https://img.youtube.com/vi/ybiEdjSAvcI/mqdefault.jpg" width="220" alt="Hvordan SQLFlow loste komplekse datautfordringer hos Kolumbus AS">](https://www.youtube.com/watch?v=ybiEdjSAvcI) | **[Hvordan SQLFlow løste komplekse datautfordringer hos Kolumbus AS](https://www.youtube.com/watch?v=ybiEdjSAvcI)**<br>How SQLFlow solved complex data challenges at Kolumbus AS. |
| [<img src="https://img.youtube.com/vi/EJZiZii7cmU/mqdefault.jpg" width="220" alt="SQLFlow i praksis">](https://www.youtube.com/watch?v=EJZiZii7cmU) | **[SQLFlow i praksis: Bygg automatisert dataflyt uten kode og vedlikehold](https://www.youtube.com/watch?v=EJZiZii7cmU)**<br>SQLFlow in practice: building automated data flow with no code and no maintenance. |
| [<img src="https://img.youtube.com/vi/xa-NkFe6Rrw/mqdefault.jpg" width="220" alt="Dynamic schema evolution">](https://www.youtube.com/watch?v=xa-NkFe6Rrw) | **[SQLFlow: Dynamic schema evolution](https://www.youtube.com/watch?v=xa-NkFe6Rrw)**<br>The schema-evolution engine, demonstrated live. |

## Quick start

```bash
# 1. point at your SQL Server (secrets never live in the YAML)
export SQLFLOW_DW="Server=localhost;Database=DW;Trusted_Connection=True;TrustServerCertificate=True"

# 2. preview exactly what SQL it would run; changes nothing
dotnet run --project src/SqlFlow.Cli.Host -- plan samples/quickstart/orders.flow.yaml

# 3. run it
dotnet run --project src/SqlFlow.Cli.Host -- run samples/quickstart/orders.flow.yaml
```

A pipeline is a YAML file:

```yaml
name: orders
source:
  type: csv
  location: ./orders.csv
target:
  connection: ${env:SQLFLOW_DW}   # a reference, never a secret
  schema: dbo
  table: Orders
schema:
  evolve: widen                   # create | widen | strict
load:
  mode: append                    # append | truncate-load
```

The [getting started guide](docs/reference/guides/getting-started.md) goes from a clean checkout
to authoring flows of your own.

## Why SQLFlow

- **It writes the SQL, you don't.** Schema-sync DDL and bulk load are generated from your metadata
  and the live schema, not maintained by hand.
- **Self-evolving schema.** New source columns are added to the target (`widen`) or rejected
  (`strict`), your choice. A column type change is classified by what SQL Server actually does
  with it, and one that would rewrite the table waits until you allow it
  (`schema.allowTableRewrite`).
- **`plan` before you `run`.** See the exact generated T-SQL before anything touches the database.
- **Config as code.** Pipelines are YAML in git: diffable, reviewable, versioned. The control
  plane syncs a repository on its own, or when a GitHub workflow asks it to after a merge.
- **Lineage from the code.** Dependencies are parsed from the SQL with ScriptDom, so the lineage
  graph, a column's trace back to its source, and the order flows run in all come from what the
  flows actually do.
- **The data stays where it is.** Workers poll the control plane over HTTP and accept no inbound
  connections, so they can run next to the data inside a customer's network.
- **SQL Server native.** Built directly on `Microsoft.Data.SqlClient` and `SqlBulkCopy`. Sources
  are broad; the target is SQL Server, by design.
- **Secrets never live in YAML.** Connections are references (`${env:...}`,
  `${keyvault:vault/secret}`), and identity-based authentication is preferred.

## What a flow can do

The root `flowType` key picks one of sixteen document kinds. Each has its own page under
[docs/reference/flow/](docs/reference/flow/); [the overview](docs/reference/flow/overview.md)
maps them all.

| `flowType` | Kind | What it does |
| --- | --- | --- |
| *(none)* | file flow | Loads CSV, JSON, XML, XLS or Parquet files (local, or ADLS, S3 and Delta through DuckDB), or a Microsoft Dataverse table, into SQL Server with schema evolution |
| `ing` | ingestion | Table to table from SQL Server, MySQL, PostgreSQL or Oracle: keyed upsert, change detection, incremental loads, assertions, temporal tables and SCD Type 2 history |
| `api` | acquisition | Fetches from third-party systems over HTTP, SFTP or Azure Table and lands the raw payloads in the lake, with auth, pagination, retry, and PII scrubbing before anything is written |
| `cpy` | copy | Copies files byte for byte between local disk, Azure Blob/ADLS Gen2 and S3, with optional zip/unzip |
| `sftp` | SFTP transfer | Downloads files from an SFTP server, or uploads them |
| `exp` | export | Exports a table or view to CSV or Parquet, optionally chunked by day, month or key range |
| `trl` | translate | Maps a query result through a JSON template into shaped documents, saves them, and optionally delivers them to an API |
| `cal` | calendar | Generates a date dimension from rules and merges it into a table |
| `sp` | stored procedure | Runs an existing stored procedure |
| `inv` | invoke | Triggers an Azure Data Factory pipeline or Automation runbook and waits for it to finish |
| `hc` | health check | Learns a metric's daily behaviour with ML and reports anomalies, level shifts and missing data |
| `scm` | source control | Scripts a database's objects with SMO and commits them to git |
| `sch` | schema registration | Registers an external database's tables and views in the catalog, with no data movement |
| `batch` | batch | Runs member flows in dependency waves computed from lineage |
| `lin` | lineage description | Describes a step another system runs, so lineage continues through it; never executed |
| `rpt` | report | Read-only queries a person runs on demand, shown as figures, a chart or a table |

## How it fits together

```mermaid
flowchart LR
    repo["Flow repositories<br/>(.flow.yaml in git)"] -->|sync| cp["Control plane<br/>catalog, schedules, dispatcher"]
    cp -->|runs, pulled over HTTP| node["Worker nodes"]
    src["Files, lake, APIs,<br/>foreign databases"] --> node
    node -->|DDL and bulk load| dw[("SQL Server")]
    gui["Web workbench"] --> cp
    cli["sqlflow CLI"] --> cp
    mcp["MCP server"] --> cp
    ai["Assistant<br/>(workbench chat, Slack)"] --> mcp
    ide["VS Code and other<br/>MCP clients"] --> mcp
```

Every flow kind runs through one execution path, whether it is started from the command line, by
the control plane, or on a worker node. For a file flow that path is:

```text
YAML ──▶ [ model ] ──▶ infer source schema ──▶ introspect target
                                                      │
                                                      ▼
                                  diff ──▶ generate DDL ──▶ execute ──▶ bulk load
```

**Standalone**, a flow is stateless between runs: the target table is the only state, so a re-run
reasons from the live schema and the watermark rather than from stored history.

**With a control plane**, the same files are synced into a shadow catalog (EF Core on SQL Server)
that adds run history, schedules, lineage, notifications and access control:

- **Identity:** SQLFlow users, Microsoft Entra ID single sign-on, and personal access tokens with
  scopes; the CLI and editors sign in through the browser.
- **Scheduling:** named cron or interval schedules shared by many flows, schedules chained behind
  others, and external triggers from a GitHub workflow (OpenID Connect, no stored secret) or a key.
  A fire runs its flows in dependency waves, as a batch does.
- **Dispatch:** a run queue with worker pools, one execution per pipeline at a time, and managed
  pools that scale on the control plane's replica target (KEDA on Kubernetes).
- **Alerts:** opt-in email (SMTP or Microsoft Graph) and Slack alerts for failed runs and
  assertions. A flow marked `lifecycle: development` runs normally but never alerts anyone.

See [docs/reference/concepts/architecture-and-execution.md](docs/reference/concepts/architecture-and-execution.md)
and [docs/reference/concepts/control-plane.md](docs/reference/concepts/control-plane.md).

### The web workbench

A React + TypeScript single-page app over the control plane API ([gui/](gui/)): the dashboard,
runs and run groups, pipelines with their YAML, schedules and the schedule timeline, the worker
fleet, repositories, the lineage explorer and graph, schema changes, data sources, data streams,
reports, the semantic layer, the assistant, search, and administration (users, tokens,
notifications, maintenance). Its YAML view uses the same language engine as the editor, compiled to
WebAssembly.

### The command line

`sqlflow` validates, plans and runs flow files locally (`validate`, `plan`, `run`) and helps author
them (`infer`, `discover`, `paths`, `flatten`, `detect-unique-key`, `catalog scaffold`). It manages
the catalog database (`db`), computes lineage (`lineage`), and runs a worker node (`worker`). After
`sqlflow login` it works against a control plane too: `runs`, `trigger`, `pipelines`, `schedules`,
`repos`, `nodes`, `search`, and more. One page per command lives in
[docs/reference/cli/](docs/reference/cli/).

### Editor and AI tooling

- **Language server** ([tools/sqlflow-lsp](tools/sqlflow-lsp)) for `.flow.yaml`: completion, hover,
  diagnostics and code actions from the key census, plus the loader's own findings through
  `sqlflow validate --stdio`.
- **VS Code extension** ([tools/sqlflow-vscode](tools/sqlflow-vscode)): the language server, the
  estate through the MCP server, run following, and the reference docs offline.
- **MCP server** ([tools/sqlflow-mcp](tools/sqlflow-mcp)): the embedded reference corpus and
  internals wiki, plus a live, scope-checked proxy over the control plane (catalog, lineage, runs,
  schedules, search) for any MCP client.
- **Assistant** ([src/SqlFlow.Assistant](src/SqlFlow.Assistant)): one core behind the workbench
  chat and the Slack bot, over Azure AI Foundry, OpenAI or Anthropic, with the MCP server as its
  tools. In estate mode it answers about pipelines, runs and lineage; in data mode (`!data`) it
  answers questions with queries over the AI contexts an admin has approved, informed by the
  measures and questions harvested from Power BI reports ([POWERAI.md](POWERAI.md)).
- **GitHub Action** ([integrations/github](integrations/github)): syncs a repository and fires its
  schedules from a workflow, with the runs' traces in the job.

## Repository layout

| Path | Responsibility |
| --- | --- |
| `src/SqlFlow.Core` | Domain model, abstractions, and the stateless engine; no SQL Server, YAML or I/O dependencies |
| `src/SqlFlow.Yaml` | YAML to model mapping and validation for every flow document kind |
| `src/SqlFlow.Execution` | The single run path every flow kind goes through, shared by the CLI, control plane and workers |
| `src/SqlFlow.SqlServer` | SQL Server introspection, DDL generation, bulk load, type mapping |
| `src/SqlFlow.Sources` | File source readers (CSV, XLS, JSON, XML, Parquet), type inference, JSON/XML flattening |
| `src/SqlFlow.DuckDb` | DuckDB-backed reader for Parquet, CSV, JSON and Delta, local or on ADLS/S3 |
| `src/SqlFlow.Dataverse` | Microsoft Dataverse (Power Apps) source reader, through the Dataverse Web API |
| `src/SqlFlow.Providers` | MySQL, PostgreSQL and Oracle source providers: dialects, catalogs, type mapping |
| `src/SqlFlow.Acquire` | Acquisition engine (`api`): HTTP, SFTP and Azure Table transports, raw landing to the lake |
| `src/SqlFlow.Copy` | Copy engine (`cpy`): local disk, Azure Blob/ADLS Gen2 and S3 |
| `src/SqlFlow.Sftp` | SFTP engine (`sftp`) |
| `src/SqlFlow.Translate` | Translate engine (`trl`): JSON templates over query results, delivery to APIs |
| `src/SqlFlow.HealthCheck` | ML anomaly detection for health-check flows |
| `src/SqlFlow.SourceControl` | SMO database scripting to git for source-control flows |
| `src/SqlFlow.Azure` | Azure credentials, Key Vault secrets, ADF/Automation invoke |
| `src/SqlFlow.Lineage` | ScriptDom dependency extraction, lineage tiers, execution-wave planning |
| `src/SqlFlow.Orchestration` | Batch execution in lineage-derived waves, with explicit failure handling |
| `src/SqlFlow.Catalog` | The EF Core shadow catalog and its migrations |
| `src/SqlFlow.ControlPlane` | The control plane host: `/api/v1`, identity, scheduling, sync, the assistant's endpoints |
| `src/SqlFlow.Dispatch` | The in-memory run dispatcher: queue, gates, node leases, the node protocol |
| `src/SqlFlow.Node` | The worker runtime that polls the dispatcher and executes runs |
| `src/SqlFlow.Cli`, `src/SqlFlow.Cli.Host` | The `sqlflow` command line |
| `src/SqlFlow.Assistant` | The assistant core shared by the workbench chat and the Slack bot |
| `src/SqlFlow.SlackBot` | The Slack front end for the assistant (Socket Mode) |
| `src/SqlFlow.PbixExtractor` | Isolated service that extracts Power BI report specifications from uploaded `.pbix` files |
| `tests/` | Unit and integration tests, one project per area |
| `gui/` | The web workbench (React, TypeScript, Vite) |
| `tools/` | Language engine, language server, MCP server, VS Code extension, `.pbix` reader |
| `integrations/github/` | The GitHub Action |
| `deploy/` | Docker Compose, Kubernetes, Azure Bicep, an ADF trigger pipeline, the Slack app manifest |
| `docker/` | Local PostgreSQL, MySQL and Oracle source databases for provider tests |
| `samples/` | Example flows, from the quickstart to multi-flow estates |
| `schemas/` | JSON schema for `.flow.yaml` |
| `docs/` | The reference corpus, the internals wiki, and design documents |

## Build and test

Requires the [.NET 10 SDK](https://dotnet.microsoft.com/download).

```bash
dotnet build SqlFlow.sln
dotnet test SqlFlow.sln
```

The workbench needs Node.js, and the editor tooling needs a Rust toolchain:

```bash
cd gui && npm ci && npm run dev           # http://localhost:5173, against a running control plane
cd tools && cargo build --release -p sqlflow-lsp -p sqlflow-mcp
```

[gui/README.md](gui/README.md) shows how to run the control plane beside the workbench, and
[tools/README.md](tools/README.md) covers the extension's bundle.

### Integration tests against a real SQL Server

Most tests are pure unit tests with no dependencies. The integration tests exercise the real SQL
Server path (table create, bulk load, schema evolution, index disable/rebuild, the catalog) against
a live **sink database**. They read the connection from the `SQLFlowSinkConStr` environment variable
and **skip automatically when it is not set or not reachable**, so the default `dotnet test` run
stays self-contained.

To run them, point `SQLFlowSinkConStr` at a throwaway database you have `db_owner` on:

```bash
# the value is a normal connection string; use a database you don't mind tables being created/dropped in
export SQLFlowSinkConStr="Server=localhost,1433;Database=TestDB;User ID=...;Password=...;TrustServerCertificate=True"
dotnet test --filter Category=Integration
```

Each integration test creates uniquely named tables and drops them before and after itself, so the
sink starts fresh every run. The connection must use a reachable endpoint: SQL Server's TCP/IP protocol
has to be enabled (SQL Server Configuration Manager) and the port in the connection string must match
the port the instance listens on. For the MySQL, PostgreSQL and Oracle provider tests,
[docker/](docker/README.md) starts all three, seeded with the Sakila sample database.

## Deploying

The platform ships as container images: the control plane, the workbench and the worker, plus
optional images for the MCP server, the Slack bot and the Power BI extractor. Run them with Docker
Compose on one host, on Kubernetes with KEDA scaling the workers, or on Azure Container Apps from
the Bicep templates. The control plane applies its catalog migrations and provisions the first admin
on its first start. See [deploy/README.md](deploy/README.md) and the
[deployment guide](docs/reference/guides/deployment.md).

## Documentation

- [docs/reference/](docs/reference/) is the reference corpus: every CLI command, every flow kind
  and section, every source type, cross-cutting concepts, and task guides, each fact traced to the
  source file it rests on. [docs/reference/flow/keys.json](docs/reference/flow/keys.json) and its
  per-kind siblings are a machine-readable census of every YAML attribute, and
  [docs/reference/manifest.json](docs/reference/manifest.json) indexes every page. See
  [docs/reference/README.md](docs/reference/README.md) for how they are consumed.
- [docs/wiki/](docs/wiki/index.md) is the internals wiki: why SQLFlow is built the way it is, the
  decisions behind it, the patterns that solve real data-engineering problems, and the incidents
  that shaped it.
- [samples/](samples/) holds working flows to start from.

## Who uses it

- **Kolumbus AS**, the public transport authority for Rogaland, Norway, running ingestion across
  its bus, boat and mobility estate.
- **Nortura SA**, Norway's largest food supplier, where SQLFlow supported critical data operations.

## Community and support

Questions, issues, and success stories are all welcome.

- **Slack:** [Join the SQLFlow community workspace](https://join.slack.com/t/sqlflow/shared_invite/zt-31tob1pxv-t4uVIjgucYRakm~W5Oik8A)
- **Email:** [tahir@sqlflow.io](mailto:tahir@sqlflow.io)
- **LinkedIn:** [Contact](https://www.linkedin.com/in/businessiq/)

## SQLFlow v2

This repository previously held **SQLFlow v2**: a Blazor UI over a SQL Server metadata database
that drove the pipelines, with a PowerShell/Docker sandbox installer. That tree is preserved in
full and stays available at the [`v2`](https://github.com/TahirRiaz/SQLFlow/tree/v2) tag:

```bash
git clone https://github.com/TahirRiaz/SQLFlow.git
git checkout v2
```

Both v2 and v3 are licensed under the **GNU General Public License v3.0**.

## Contributing

Contributions are welcome: see [CONTRIBUTING.md](CONTRIBUTING.md) and our
[Code of Conduct](CODE_OF_CONDUCT.md).

## License

Copyright (C) 2019-2026 Business IQ (Tahir Riaz)

SQLFlow is free software: you can redistribute it and/or modify it under the terms of the
**GNU General Public License** as published by the Free Software Foundation, either version 3 of
the License, or (at your option) any later version. See [LICENSE](LICENSE) for the full text, or
[gnu.org/licenses/gpl-3.0](https://www.gnu.org/licenses/gpl-3.0).

This program is distributed in the hope that it will be useful, but WITHOUT ANY WARRANTY; without
even the implied warranty of MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.

An alternative version under the permissive **MIT License** is available upon request, allowing
reuse in proprietary applications. Get in touch for details.
