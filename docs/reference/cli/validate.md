---
id: cli-validate
title: sqlflow validate
type: cli-command
summary: Validate any flow document offline. Parses all eight document kinds, prints a per-kind OK line, warns on embedded credentials, exits 0 or 1; with --stdio, answers an editor for each document it sends.
keywords:
  - validate
  - yaml
  - document kinds
  - exit codes
  - errors
  - stdio
  - editor checks
cliCommand: validate
related:
  - cli-run
  - cli-plan
  - flow-overview
  - flow-rpt
  - concept-cli-conventions
sourceRefs:
  - src/SqlFlow.Cli/Program.cs
  - src/SqlFlow.SqlServer/Query/ReportStatements.cs
  - src/SqlFlow.Execution/DocumentLoader.cs
  - src/SqlFlow.Core/Secrets/SecretHygiene.cs
  - src/SqlFlow.Yaml/YamlDocumentLoader.cs
  - src/SqlFlow.Cli/ValidateServe.cs
  - src/SqlFlow.Cli/LocalInspectVerbs.cs
---

# sqlflow validate

## Synopsis

```bash
sqlflow validate <pipeline.flow.yaml> [-v|--verbose]
sqlflow validate --stdio
```

## Description

Parses and validates one flow document without touching a database and without executing anything. The file is loaded through the same shared load path that `sqlflow run` uses (`DocumentLoader.Load` in src/SqlFlow.Execution/DocumentLoader.cs), so a document that validates cleanly is the exact document a run would execute: the same YAML mapping, the same file-relative path fixups, and the same secret-hygiene check.

On success the command prints one `OK  ...` line to stdout describing what the document declares and exits 0. On any load or validation failure it prints one `ERROR  ...` line to stderr (with credential values redacted) and exits 1.

Connection values such as `${env:NAME}` or `${keyvault:vault/secret}` are kept as literal references during validation; they resolve at run time. Validation therefore does not require the referenced environment variables or vault secrets to exist.

## Arguments

| Argument | Required | Description |
| --- | --- | --- |
| `<pipeline.flow.yaml>` | yes | Path to the flow document to validate. Any of the eight document kinds is accepted (see below). Invoking `validate` without a file prints the usage text and exits 1. |

## Options

| Flag | Type | Default | Description |
| --- | --- | --- | --- |
| `-v`, `--verbose` | flag | off | Prints diagnostics to stderr, including which git-ignored `.sqlflow/env` file was applied and how many variables it contributed. |
| `-h`, `--help` | flag | off | Prints the usage text. Exits 0 when a file argument is also present, 1 otherwise. |
| `--stdio` | flag | off | Takes no file: validates each document sent on standard input and answers on standard output, until the input ends. See [Checking documents for an editor](#checking-documents-for-an-editor). |

## Behavior and output notes

### Document kind dispatch

The loader sniffs the document's root `flowType` key (compared case-insensitively) and dispatches to the matching kind. A document with no `flowType` key is a file flow. All eight kinds validate through this one command:

| Kind | Discriminator | OK line shape |
| --- | --- | --- |
| File flow | no `flowType` key | `OK  '<name>' is valid (source: <type>, target: [<schema>].[<table>]).` |
| Ingestion | `flowType: ing` | `OK  '<name>' is valid (ingestion: [<db>].[<schema>].[<table>] -> [<db>].[<schema>].[<table>]).` |
| Export | `flowType: exp` | `OK  '<name>' is valid (export: <source object> -> <trgPath> as <trgFiletype>).` |
| Stored procedure | `flowType: sp` | `OK  '<name>' is valid (stored procedure: EXEC <procedure> on '<server>').` |
| Invoke | `flowType: inv` | `OK  '<invoke alias>' is valid (invoke: <adf\|aut> <pipeline or runbook name>).` |
| Health check | `flowType: hc` | `OK  '<name>' is valid (health check: <N> metric(s) [<metric names>] per <dateColumn> on <target>).` |
| Source control | `flowType: scm` | `OK  '<name>' is valid (source control: database on '<server>' -> <remote url or (local history only)> [<branch>]).` |
| Batch | `flowType: batch` | `OK  '<name>' is valid (batch: include <globs>; onError stop\|continue; maxParallel <N\|unbounded>).` |

Details of the shapes:

- Relational object names print in bracketed form (`[DW].[raw].[Orders]` for three-part ingestion objects, `[dbo].[Orders]` for a file flow target).
- The invoke type code is `adf` (Azure Data Factory pipeline) or `aut` (Azure Automation runbook).
- A source-control flow without a configured remote prints `(local history only)` in place of the remote URL.
- A batch with `maxParallel` unset or `0` prints `unbounded`; the `onError` mode prints lowercased (`stop`, the default, or `continue`).

An unknown `flowType` value fails with the loader's error listing every accepted value:

```text
ERROR  <file>: unknown flowType '<value>'. Use 'ing' for a table-to-table ingestion flow, 'exp' for a file export, 'sp' for a stored-procedure flow, 'inv' for an ADF/Automation trigger, 'hc' for an ML health check, 'scm' for a database source-control snapshot, 'batch' for an ordered multi-flow batch, or omit flowType for a file flow.
```

A document kind the CLI cannot dispatch fails with `ERROR  Unhandled document kind.`.

### Reports

A report (`flowType: rpt`) validates through the same command, and is the one kind whose validation also parses SQL. Once the document reads, each statement is parsed as one read-only `SELECT`; a report with a statement the parser refuses is not valid, and every refused query is named with the reason:

```text
OK  '<name>' is valid (report: <N> quer(y|ies) shown as <M> view(s)[, <P> parameter(s)], on <connection>; read-only, run on demand from its page).

ERROR  <file>: 1 query of the report cannot run:
  query '<query>': Only a SELECT may be run here; this is an INSERT. The query surface is read-only, and nothing that changes data or schema is accepted.
```

The folder form (below) holds each report to the same rule. See [Report (flowType: rpt)](../flow/rpt.md#the-strict-reader).

### File-relative path fixups

Loading applies the same fixups that `run` applies, so `validate` reports the paths a run would actually use:

- A file flow's `source.location`, when relative, resolves against the flow document's own directory (absolute locations and non-file sources pass through unchanged).
- An export flow's `trgPath`, when relative and not a URI (no `://`), resolves against the document's directory. The export OK line prints the resolved absolute path.

Ingestion and stored-procedure flows carry no file path and pass through unchanged.

### Environment file

Before the document loads, the CLI applies the nearest git-ignored `.sqlflow/env` file, searched from the flow document's directory upward; the process environment always wins. With `--verbose`, the applied file and variable count print to stderr. A malformed env file fails the command with an `ERROR` line and exit 1.

### Secret hygiene

Every load runs the embedded-credential check from src/SqlFlow.Core/Secrets/SecretHygiene.cs. A connection value that is not a `${...}` reference and not an `@alias`, and that contains any of the secret-bearing keywords `password=`, `pwd=`, `client secret=`, `clientsecret=`, `secret=`, `accesskey=`, `access key=`, or `sharedaccesskey=` (compared case-insensitively), produces a warning on stderr:

```text
WARN  <file>: connection '<alias>' embeds a credential in the document. Files under source control must carry references instead: use ${env:NAME}, ${keyvault:vault/secret}, or a bare '<alias>:' (which resolves ${env:SQLFLOW_CONN_<ALIAS>}); put local values in the git-ignored .sqlflow/env file. See docs/environment-variables.md.
```

The credential value itself is never echoed, and the warning does not change the exit code: the document still validates and the command still exits 0. The check covers the document-level `connections:` of ingestion, export, stored-procedure, health-check, and source-control documents, plus a file flow's `target.connection`.

### Keys that do nothing

A key the document's loader reads past, and a setting another one leaves without effect, produce a `WARN` line on stderr each, with the line in the file and what was probably meant ([loading and error contract](../flow/overview.md#loading-and-error-contract)). The exit code stays 0: the flow runs, without what the key asked for.

### Error output and redaction

Every failure prints exactly one line to stderr in the form `ERROR  <message>` and exits 1. The message passes through credential redaction first: any value following a secret-bearing keyword (for example inside a quoted connection string in a parser error) collapses to `[redacted]`. Representative messages:

```text
ERROR  Pipeline file not found: '<path>'.
ERROR  <file>: invalid YAML - <parser message>
```

Per-kind validation errors (missing required keys, malformed values) surface the loader's message in the same `ERROR` form.

## Examples

Validate the quickstart CSV file flow (samples/quickstart/orders.flow.yaml):

```bash
sqlflow validate samples/quickstart/orders.flow.yaml
```

```text
OK  'orders' is valid (source: csv, target: [dbo].[Orders]).
```

Validate a table-to-table ingestion flow (samples/ingestion/orders-ingestion.flow.yaml, `flowType: ing`):

```bash
sqlflow validate samples/ingestion/orders-ingestion.flow.yaml
```

```text
OK  'orders-ingestion' is valid (ingestion: [AdventureWorks].[Sales].[Orders] -> [DW].[raw].[Orders]).
```

Validate a batch document (samples/seed/seed-batch.flow.yaml, `flowType: batch`); the default error mode and parallelism are echoed:

```bash
sqlflow validate samples/seed/seed-batch.flow.yaml
```

```text
OK  'seed-batch' is valid (batch: include orders-export.flow.yaml; onError stop; maxParallel unbounded).
```

A document that embeds a credential still validates, but warns on stderr. Given a file flow whose target is `connection: Server=.;Database=DW;User Id=sa;Password=hunter2`:

```bash
sqlflow validate leaky.flow.yaml
```

```text
WARN  leaky.flow.yaml: connection 'target' embeds a credential in the document. Files under source control must carry references instead: use ${env:NAME}, ${keyvault:vault/secret}, or a bare 'target:' (which resolves ${env:SQLFLOW_CONN_TARGET}); put local values in the git-ignored .sqlflow/env file. See docs/environment-variables.md.
OK  'leaky' is valid (source: csv, target: [dbo].[Orders]).
```

## Exit behavior

| Exit code | Condition |
| --- | --- |
| 0 | The document loaded and validated; one `OK` line printed to stdout. Warnings do not affect the exit code. |
| 1 | No file argument was given (usage printed); the file does not exist; the YAML failed to parse; the document failed kind dispatch or per-kind validation; or the `.sqlflow/env` file failed to apply. One redacted `ERROR` line prints to stderr. |

## Validating a whole estate

`validate` also accepts a folder: every `*.yaml` / `*.yml` under it (the `.sqlflow` work area excluded) is
validated through the exact same loader, one line per document, and the exit code is 0 only when every
document parses. With `--json` (on a folder or a single file) stdout becomes a machine-readable report array
of `{file, ok, kind, name, error}`, so a CI step can gate on it structurally:

```
sqlflow validate ./flows            # OK/BROKEN line per document, exit 1 if any is broken
sqlflow validate ./flows --json     # the report array for CI
```

## Checking documents for an editor

`sqlflow validate --stdio` is validate as a long-lived process an editor keeps beside the documents it has open, so what a
run would refuse a document for is shown on the line it is about while the document is written. The host and its modules
are built once; each document is then validated as a file of an estate is (schedule libraries, AI context files,
companion documents and flows alike, with the offline check), from the text the editor holds, saved or not, as the file
at the path it gives, so what the document names beside it resolves from that file's folder. The first answer takes as
long as a `validate` of one file; each later one takes milliseconds.

One request per line on standard input, one answer per line on standard output, in order:

```
{"id":1,"path":"C:/estate/flows/orders.flow.yaml","text":"name: Orders\nsource:\n..."}
{"id":1,"problems":[{"severity":"error","message":"invalid YAML - Exception during deserialization: The input string 'lots' was not in a correct format.","line":10,"column":14}]}
```

- `problems` is empty for a valid document. A problem's `severity` is `error` for what refuses the document and `warning`
  for what loading warns of without refusing it (a credential written into it, a key that does nothing).
- `message` is the loader's sentence without the document's path it starts with, redacted as every error shown is. When
  the loader names a node it names it by its path (`'export.size' must be at least 1, got 0.`), which an editor
  places on that node's key.
- `line` and `column` (from 1) are given when the loader knows the place, as it does for a YAML error and a key it reads
  past. The editor marks such a key itself, and shows the two as one.
- A request that cannot be read is answered with `error` and no problems, and with id 0 when its id cannot be read
  either.

In this mode everything else the command line writes, logs included, goes to standard error, so a line on standard output
is always an answer. The process exits 0 when standard input ends. SQLFlow's language server runs it when its client names
it in the initialization options (`{"checker": {"command": "sqlflow", "args": ["validate", "--stdio"]}}`), as the VS Code
extension does with the command line it carries. The MCP server's `validate_flow` sends it one request per call, through the
command line beside the server (or `SQLFLOW_CLI`), and answers with its problems beside the key census's, each marked with
the check that found it. It waits up to 20 s for that answer, so an assistant's call, which its client limits to about 30 s,
still gets the census's answer, saying the loader's check did not answer in time.

## See also

- [sqlflow run](./run.md): execute the validated document.
- [sqlflow plan](./plan.md): preview the SQL a file flow would run, without changing anything.
- [Flow document overview](../flow/overview.md): the eight document kinds and their shared structure.
- [CLI conventions](../concepts/cli-conventions.md): output streams, exit codes, secret references, and the `.sqlflow/env` file.
