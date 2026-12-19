---
id: cli-control-plane
title: sqlflow control-plane verbs
type: cli-command
summary: Remote CLI verbs over the control plane's /api/v1 surface, covering what the GUI does from a terminal plus whoami, doctor, run history, and completions.
keywords:
  - control plane
  - login
  - trigger
  - runs
  - groups
  - schedules
  - repos
  - pipelines
  - datasources
  - search
  - lineage
  - whoami
  - doctor
  - completions
  - powerbi
  - pbix
  - report specification
  - ai-context
  - approve
  - revoke
cliCommand: control-plane
related:
  - cli-run
  - cli-validate
  - cli-db
  - cli-worker
sourceRefs:
  - src/SqlFlow.Cli/Program.cs
  - src/SqlFlow.Cli/Remote/RemoteVerbs.cs
  - src/SqlFlow.Cli/Remote/RemoteVerbs.Estate.cs
  - src/SqlFlow.Cli/Remote/RemoteVerbs.PowerBi.cs
  - src/SqlFlow.Cli/Remote/RemoteVerbs.AiContext.cs
  - src/SqlFlow.Lineage/Collection/ReportSpecs.cs
  - src/SqlFlow.Cli/Remote/ControlPlaneClient.cs
---

# Control-plane verbs

The `sqlflow` binary drives the same `/api/v1` API the GUI uses, so anything verified in the browser can be
verified from a terminal, a shell script, or an LLM integration. The target resolves from `--url` or
`SQLFLOW_URL`; the credential from `--token`, then `SQLFLOW_TOKEN` (both suppliable through the git-ignored
`.sqlflow/env`), then the per-URL store `login` writes (`~/.sqlflow/credentials.json`, relocatable with
`SQLFLOW_CREDENTIALS_FILE`). Human output goes to stdout with notes on stderr; `--json` switches stdout to the
raw API shapes. Exit codes: 0 success, 1 error or a followed run that did not succeed, 130 on Ctrl+C.

## Signing in

```
sqlflow login --url https://sqlflow.example.com                      # opens the browser: sign in as in the GUI, then approve
sqlflow login --device                                               # the same, printing the link, for a machine with no browser
sqlflow login --username tahir                                       # a local account: password from a hidden prompt / piped stdin
                                                                     # (with Entra on, the break-glass admin alone)
sqlflow login --with-token                                           # paste an existing sqlf_ personal access token
sqlflow login --username ci-bot --no-store                           # print the minted secret once (CI bootstrap)
sqlflow logout                                                       # revoke the stored token and remove it
sqlflow use https://sqlflow.example.com                              # the control plane a command reaches when nothing names one
sqlflow use                                                          # which one a command reaches now, and why
sqlflow whoami                                                       # subject, role, scopes, credential source
```

`sqlflow login` opens the browser on the control plane's approval, which goes on to the GUI, so a person signs in as they do
there, Microsoft Entra single sign-on included, and approves the code. It keeps the credential in `~/.sqlflow/credentials.json`,
per control plane, which the MCP server reads and writes too: signing in to either signs in the other, a session is renewed by
whichever client is running.

A command reaches the control plane `--url` names, else `SQLFLOW_URL` (the shell's, or the one a repository's git-ignored
`.sqlflow/env` sets), else the **current control plane**, else the only one the credential file holds. The current one is
the control plane last signed in to, by this command line or by the MCP server (an editor signing in, or switching to
another), or the one `sqlflow use` names; it is kept in `current-control-plane.json` beside the credential file, and
signing out of it forgets it. A person signed in to several control planes reaches the current one from any shell or script
with no `--url`, the way `kubectl config use-context` and `az account set` work, and a repository that names its own control
plane keeps it.

Password and device sign-ins mint a personal access token (`--token-name`, `--expires-days` default 90,
`--no-expiry`, `--scopes "read operate"` to narrow) and store that, never the password and never the
expiring session JWT, so the stored credential is always revocable server-side. A token lives at most as long as the
control plane allows (`ControlPlane:Auth:MaxTokenDays`, a year by default): a longer `--expires-days` is refused, and
`--no-expiry` gets the longest allowed, or a token that never expires where the setting is 0.

```
sqlflow user reset-password <username> [--db <conn-ref>]   # local-user password reset, direct against the catalog
```

`user reset-password` is a direct-catalog break-glass verb (it does not call the API): it resets a local user's
password in the catalog database addressed by `--db` (default `${env:SQLFLOW_CATALOG_DB}`), for recovering an
account when no one can sign in. It only affects local users; an SSO (Entra) user's credential lives in the
external identity provider, not the catalog. A `--db` value that embeds a literal credential warns on stderr.

## Execution

```
sqlflow trigger --repo bb --flow load_orders [--pool p] [--commit sha] [--full|--from d --to d|--file-pattern g]
sqlflow trigger --repo bb --flow load_orders --match-keys-threshold 100
                                                  # one run's own key match threshold (ing flows that run the key match)
sqlflow trigger --repo bb --flow load_orders --scope node --preview   # the flow + descendants, shown, not enqueued
sqlflow trigger --repo bb --flow load_orders --scope node [--from d --to d] --follow
                                                  # the flow + descendants, live-streamed; only a window applies
sqlflow schedules run <id>                        # a whole source: its schedule's members (--scope batch is gone)
sqlflow runs list [--status failed --flow orders --latest]            # the run inbox, each row with what started it
sqlflow runs list --started-by user                                   # only the runs a person or client asked for
                                                                      # (schedule|chain|user|trigger|cli|unknown)
sqlflow runs show <runId> [--files --statements --assertions --keys --metrics]
                                                                      # 'started by:', and for a chained run each
                                                                      # fire behind it ('after:'); a run that raised
                                                                      # warnings says how many after its status
sqlflow runs trace <runId> [--follow]                                 # consolidated trace; --follow rides the live SSE
sqlflow runs cancel <runId>                                           # API when a URL is configured; --db forces the
                                                                      # direct-catalog break-glass route
sqlflow groups show <groupId> [--follow] | cancel <groupId> | rerun <groupId>
                                                  # show: the rollup, when the group ran and how long it took
                                                  # (first member's start to last member's end) and waited, then
                                                  # each member with its duration
```

## Estate

```
sqlflow summary                                    # the dashboard rollup
sqlflow nodes                                      # the worker fleet, heartbeat-derived liveness
sqlflow schedules list | show <id> | create --repo r --flow f (--cron "0 6 * * *"|--interval 3600)
                 # list: each schedule's next fire and LAST TOOK, how long its last fire took ("running" while it does)
                 [--timezone Europe/Oslo] [--disabled] [--catchup]
                 | pause <id> | resume <id> | delete <id>
sqlflow repos list | show <name> | sync <name>     # git source sync-now, or local-path re-sync
sqlflow repos register --name bb --remote-url https://... --credential-ref '${env:GIT_TOKEN}'   # admin
                 [--branch main] [--interval 3600] [--credential-user git] [--disabled]
sqlflow repos register --name bb --local-path C:\flows [--interval 60]
                 # a directory the control plane reads live on its interval, no git step: uncommitted and
                 # untracked files sync as they sit on disk; the control plane must run where the directory is
sqlflow repos discover --remote-url https://...    # admin: preview a remote's flows without importing
sqlflow repos auto-sync <name> on|off            # admin: sync on its interval, or only when a trigger request
                 # or 'repos sync' asks, holding its commit until then (concepts/repository-auto-sync.md)
sqlflow pipelines list [--repo r --kind ing --active true] | show <id> [--yaml|--definition]
                 | columns <id> | files <id>
sqlflow search <term> [--objects|--columns|--definitions|--files|--flows]
```

## Datasources (remote compute)

The remote twins of `catalog` and `detect-unique-key`: operations queue as compute tasks and execute on a
worker node inside the network, so no direct database reachability is needed from this machine. The worker's
JSON result prints on stdout.

```
sqlflow datasources list
sqlflow datasources test --ref '${env:SQLFLOW_CONN_DW}'
sqlflow datasources objects --ref '${env:SQLFLOW_CONN_DW}' --schema dbo --like Ord
sqlflow datasources introspect --ref '${env:SQLFLOW_CONN_DW}' --object dbo.Orders
sqlflow datasources detect-unique-key --ref '${env:SQLFLOW_CONN_DW}' --object dbo.Orders
sqlflow datasources tasks | task <id> | cancel <id>
```

## Power BI reports

```
sqlflow powerbi extract reports/Sales.pbix                 # writes reports/Sales.pbix.yaml
sqlflow powerbi extract Sales.pbix --out - > spec.yaml     # to standard output
sqlflow powerbi extract Sales.pbix --remote                # read by the control plane's isolated extractor
sqlflow powerbi publish Sales.pbix --repo bb --subscriber Dashboard_Salg
sqlflow powerbi publish reports/Sales.pbix.yaml --repo bb --subscriber Dashboard_Salg
sqlflow powerbi list [--repo bb] [--subscriber Dashboard_Salg]
sqlflow powerbi remove <id>
```

`extract` turns a `.pbix` into its report specification, the file a subscriber declares with
`pbix: reports/Sales.pbix.yaml` (see [subscribers.yaml](../flow/subscribers.md)). The default output is the
report's own path plus `.yaml`; `--out -` writes to standard output and moves the summary to stderr. The report is
read by the local `pbix-extract` tool when one is found (`SQLFLOW_PBIX_EXTRACT`, then beside the CLI, then `PATH`),
and otherwise by the control plane's isolated extractor, which needs `--url`/`SQLFLOW_URL`, a sign-in, and
`ControlPlane:AiContext:ReportExtraction` enabled on the server. `--remote` forces the control plane even when a
local tool exists. With neither available the verb fails and says how to get one. `--report-file` sets the label
the report's pages carry (default: the file name).

`publish` stores a report in the semantic layer for a PowerBI subscriber the repo already declares, instead of
committing its specification. A `.pbix` is extracted first (as for `extract`); a `.yaml` specification is checked
locally, then sent. Publishing the same report name again replaces the earlier upload. For a repo synced from git
the managed sync is queued to apply it; a repo synced from a local path applies it on its next `sqlflow db sync`.
`list` shows every stored report, including the copies syncs kept of declared `.pbix` files, and marks one whose
subscriber the repository no longer declares; `remove` deletes one by id. `publish`, `list`, and `remove` need the
admin scope.

## AI contexts

```
sqlflow ai-context list [--json]
sqlflow ai-context show sales [--json]
sqlflow ai-context approve sales --version 3f9c2a1b7d04e8a6...
sqlflow ai-context revoke sales
sqlflow ai-context export [--out earlier.ai-context.yaml | --out -]
```

The AI contexts repository files propose (see [ai-context.yaml](../flow/ai-context.md)). `list` prints each
context's status (`awaiting-approval`, `approved`, `changed`, `invalid`), the version its file proposes, the tables it
proposes and serves, its repository and file, and how many problems it has. `show` prints one context: its file, the
version proposed and the one approved (by whom and when), its tables and their open columns, and either its problems
or what approving would change, followed by the exact `approve` command for the version shown.

`approve` needs `--version`, the version `show` printed, so what is approved is always a version someone looked at:
the control plane refuses it when the file proposes another version by now, or when the version has problems.
`revoke` stops serving the context; its version then waits for approval again. `export` writes what the GUI held
before contexts were files as one context file (default `earlier-gui-content.ai-context.yaml`, `--out -` for
standard output), or says there is none. Every verb needs the admin scope.

## Lineage as data

A console cannot draw the GUI's graph, but the dataset behind it prints, and with `--json` it is directly
consumable by an LLM or an integration test.

```
sqlflow lineage objects [--name Orders --kind view]
sqlflow lineage edges --repo bb [--object <key>] [--relation write]
sqlflow lineage waves --repo bb                    # the execution plan
sqlflow lineage script <key|flow>                  # the code behind any node (YAML or SQL)
```

The offline `sqlflow lineage <folder>` computation over a local flow estate is unchanged.

## Environment and testing helpers

```
sqlflow health                                     # anonymous /health/live + /health/ready probe; exit 0 when both 200
sqlflow doctor                                     # env file, SQLFLOW_* presence, control plane, credential, catalog
sqlflow validate <folder> [--json]                 # every document in the estate; exit 0 only when all parse (CI gate)
sqlflow runs local [folder] [--flow x] [--last N]  # the on-disk .sqlflow/runs history, no catalog needed
sqlflow completions bash|zsh|powershell            # shell completion script on stdout
```

`sqlflow health` needs no credential (both probes are anonymous): it reports the `/health/live` and `/health/ready` status codes and bodies, and exits 0 only when both answer 200. A failing `ready` under a passing `live` usually means the catalog database is unreachable from the control plane.
