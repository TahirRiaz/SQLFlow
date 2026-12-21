# SQLFlow developer tooling

Language intelligence, editor integration, and AI tooling for SQLFlow
`.flow.yaml` projects. Three components share one Cargo workspace plus a
TypeScript VSCode extension; all of them are driven by the machine-readable
reference corpus under [`../docs/reference`](../docs/reference).

| Component | Language | What it is |
| --- | --- | --- |
| [`sqlflow-lang`](sqlflow-lang) | Rust (lib) | Protocol-free analysis engine: parses `.flow.yaml`, resolves cursor→path against the key census, and produces completion / hover / diagnostics / document symbols / code actions. |
| [`sqlflow-lsp`](sqlflow-lsp) | Rust (bin) | Language Server Protocol server over stdio, a thin shell over `sqlflow-lang`. |
| [`sqlflow-mcp`](sqlflow-mcp) | Rust (lib + bin) | Model Context Protocol server: the embedded reference corpus (doc tools) plus a live proxy over the control plane's `/api/v1` surface (catalog, lineage, runs, schedules, search) with device-flow auth. A library a host composes with modules of its own; the binary is that library run with none. |
| [`sqlflow-vscode`](sqlflow-vscode) | TypeScript (lib + extension) | VSCode extension: recognises pipeline documents by their content, launches the LSP, reads the estate through the MCP server and shares its browser sign-in, follows runs, searches the bundled docs, and registers the server with the editor's assistants. A library a host composes with modules of its own; its extension is that library with none. |

The design mirrors DeltaForge's protocol/analysis split, but SQLFlow authors
**YAML flow documents** (not SQL), so the analysis engine is driven by the
per-`flowType` `keys*.json` census files rather than a SQL parser.

## Module census files

A host module that adds flow kinds, or documents of its own, gives the engine a census for each at run time, in the
same `keys` format as SQLFlow's own files with the kind it describes at the top level:

```json
{
  "flowType": "widget",
  "strictKeys": true,
  "includeEnvelope": true,
  "keys": [
    { "path": "source.colour", "type": "enum(red|blue)", "enumValues": ["red", "blue"], "description": "..." },
    { "path": "body", "type": "object", "freeForm": true, "description": "..." }
  ]
}
```

- `flowType` names a flow kind the module adds, or `documentType` a document of its own (the value of its root
  `documentType` key). A file names exactly one; SQLFlow's own flow kinds cannot be replaced.
- `strictKeys: true` says the kind's loader refuses a document with an undocumented key, so the editor reports one as
  an error rather than as a key the loader ignores.
- `includeEnvelope: true` documents the platform envelope (`name`, `description`, `batch`, `schedule`, `mode`,
  `lifecycle`) as the file flow's census does; `includeShared: true` adds the shared blocks (`connections`, the invoke
  hooks, `servicePrincipals`).
- An entry with `freeForm: true` takes any content below it, such as an object an author writes whole.
- An entry with `sameAs` takes the keys documented below another path, because the loader reads both with one model:
  `"sameAs": "source.request"` names a path in the same file, `"sameAs": "keys.hc.json:ml"` one in a SQLFlow file. The
  keys are copied below the entry when the file is read, so they are written once; a key the file documents itself
  under the entry wins over the copy, for a place where it means something else (a different default, say).
- `enumMatch` says how a written value is compared with `enumValues`, as the loader compares it: `ignoreCase` (the
  default), `ignoreCaseAndSeparators` (a loader that strips `-` and `_` before matching an enum's names), or `exact`.

SQLFlow's own files name, in `sharedBlocks`, the blocks of `keys.shared.json` their kind's loader reads (`connections`,
`invokes`, `servicePrincipals`, `preProcess`, `postProcess`, `preInvoke`, `postInvoke`); only those are merged in, so a
block a loader would ignore is reported rather than accepted. `KeyCensusModelTests` holds every file to the YAML model its
loader reads: each key the model binds is documented, each documented key is bound, `sharedBlocks` names what the model
binds, and a number or a boolean is typed so.

A host that does not offer part of what SQLFlow's own flow kinds document (a source type it has no reader for) narrows
SQLFlow's census with a file whose top level is `narrow`, registered through the same calls as a module's census:

```json
{
  "narrow": {
    "values": { "source.type": ["sqlite"] },
    "keys": ["source.options.sqliteMode"],
    "descriptions": { "source.type": "The readers this host has: ..." }
  }
}
```

- `values` withholds values of a key that takes values, `keys` withholds keys with every key below each, and
  `descriptions` gives a key the description it reads with instead of SQLFlow's, for one whose text names what was left
  out. The editor then neither completes nor documents what was withheld, and flags it where an author writes it.
- Every path and value must be one SQLFlow's flow censuses document, so a key renamed upstream stops the registration
  rather than going on being offered. The file names no `flowType` or `documentType` and documents no key; registered
  again, it replaces the one before (`census::register` answers `CensusKind::Narrowing`).

`sqlflow-lsp` registers every `*.json` file of the directories its client names in the initialization options
(`{ "censusDirectories": ["..."] }`) and logs what it registered and what it skipped; the WebAssembly engine takes a file
through `register_census(json)`, which the GUI calls for each census a GUI module contributes. A document whose
`documentType` has no census is not analysed as a flow: the editor says once that its keys are not checked.

What the census cannot tell, the loader can: whether a value passes the rules between keys, whether what a flow names
beside it is on disk, whatever a run would refuse the document for. A client that names a checker in the initialization
options (`{ "checker": { "command": "sqlflow", "args": ["validate", "--stdio"] } }`, see
[validate](../docs/reference/cli/validate.md#checking-documents-for-an-editor)) has `sqlflow-lsp` keep it running and
show its findings beside the engine's: each saved file is checked when it opens, once its edits pause, and again when any
file is saved. A finding is placed on the node the loader's sentence names (`'export.size' must be at least 1, got 0.`
on `size`, `transform.columns['amount'] is virtual and must declare an 'expr'.` on the column named `amount`), and held
there by its path while lines above it change. A checker that stops is started again, at most three times in five minutes.

The engine marks a YAML syntax error on its whole line and keeps checking the keys above it. `sqlflow-lsp` sends only one
kind of semantic token, an enum value its key allows: an editor colours YAML with a grammar of its own, and a token
paints over that colour, so a key keeps its theme's colour while it is typed.

## Build

```sh
# Rust binaries (release)
cargo build --release -p sqlflow-lsp -p sqlflow-mcp

# The GUI's packages, which the pages the extension shows are built with
(cd ../gui && npm ci)

# VSCode extension: bundle for a checkout (stages the programs, the docs and the pages)
cd sqlflow-vscode
npm ci
npm run bundle
npm run package         # a .vsix for this machine's platform, with its three programs built (below)
```

`esbuild.mjs` copies `../docs/reference` into `dist/reference` and `../docs/wiki`
into `dist/wiki` (so the docs browser works offline), stages the built programs
into `bin/` (`programs.mts`: `sqlflow-lsp` and `sqlflow-mcp` from `target/`, and
the `sqlflow` command line from `publish/cli/`), and builds the pages and the
side bar the extension shows into `dist/hosted` (the GUI's hosted build,
`npm run build:hosted` in `../gui`; `npm run bundle:hosted` builds them again
after the GUI changed). A checkout runs a debug build of a server when it has no
release one; the extension also takes a server from the `sqlflow.lspBinaryPath` /
`sqlflow.mcpBinaryPath` settings, which a workspace cannot set: only the person's
own settings name a program it runs.

### SQLFlow's version, and a product's

Everything SQLFlow ships states SQLFlow's version, 3.0.0: `../Directory.Build.props`
for every assembly, `Cargo.toml` for every crate (the servers report it on
startup), and the `package.json` of the GUI and of this extension. Raise them
together.

A product that builds SQLFlow's code into its own keeps its version apart, so
what it ships never reports SQLFlow's as its own:

- **.NET.** It states its version as `Version` in `SqlFlow.Product.props`, in the
  folder that holds SQLFlow's (beside `sqlflow/` when SQLFlow is vendored there).
  `Directory.Build.props` imports that file first and sets SQLFlow's version only
  when the product stated none, so every SQLFlow assembly the product builds
  carries the product's version. SQLFlow built on its own has no such file.
- **Rust.** Its packager names its version to the build in `SQLFLOW_PRODUCT_VERSION`,
  and the language server reports that in its `serverInfo`
  (`sqlflow_lang::version`). An MCP host already reports its own name and
  version (`McpHost::new`).

### A package per platform

A package holds three programs built for its platform (the language server, the
MCP server and the `sqlflow` command line, a self-contained single file of
`../src/SqlFlow.Cli.Host`), so there is one package per platform: `win32-x64`,
`linux-x64`, `darwin-arm64` and `darwin-x64`. `npm run package` (`package.mjs`)
builds the one for the machine it runs on, from release builds only, and stops
when a program is missing. `node package.mjs --programs-only` builds the programs
and lists where each is, for signing before packaging, and
`node package.mjs --skip-programs` packages the ones already built.

Every package carries `THIRD-PARTY-NOTICES.txt`, written as it is packaged from
what the builds left (`notices.mts`): each npm package bundled into the pages and
the extension, each Rust crate compiled into the two servers, and each NuGet
package and the .NET runtime published into the command line, with its license.
A component that states no license stops the package. A version is packaged only
once the extension's `CHANGELOG.md` has its section, since the Marketplace shows
it as the release notes. The extension carries SQLFlow's version, which
`Directory.Build.props`, `Cargo.toml` and the GUI's `package.json` state too.

```sh
npm test                 # the unit tests, which need no packages installed
npm run test:packaging   # the Windows signing step's tests, after npm ci
```

### Publishing it

The extension is published as `delta-forge.sqlflow`, under DeltaForge's
Marketplace publisher, in two workflows run by hand. **Nothing publishes it on
its own.** Both start only when a person runs them (`workflow_dispatch`): no push,
merge, tag, release or schedule builds or publishes the extension, and no other
workflow starts either of them, which `test/package.test.ts` holds them to.

1. **VS Code extension · build** (`.github/workflows/vscode-build.yml`) builds the
   three programs on a GitHub runner of each platform, signs them, and packages
   one `.vsix` per platform, kept as artifacts for 30 days. The macOS programs are
   signed with a Developer ID certificate under the hardened runtime and
   notarized, the command line with the entitlements its .NET runtime needs
   (`signing/sqlflow.entitlements.plist`); the Linux ones are not signed. Signing
   is on unless unticked.

   The Windows programs are signed with DigiCert KeyLocker, which counts one
   signature for every file it signs against an allowance that is paid for, so
   they are signed in a job of their own, **Sign the Windows programs**, that
   starts only when every platform has built, tested and packaged. It takes the
   programs out of the finished Windows package, signs each once and puts them
   back (`signing/windows.mts`), so a build spends exactly three signatures. It
   stops before signing anything when the package holds any other Windows
   program, or when the Marketplace already holds the version for Windows. It
   keeps each program the moment it is signed, so when a build fails, **Re-run
   failed jobs** finishes it without signing again; a new build signs again.
2. **VS Code extension · publish** (`.github/workflows/vscode-publish.yml`)
   publishes the packages of a build, the latest successful one unless a run is
   named. It refuses an unsigned build. A platform the Marketplace already holds
   at that version counts as published, so running it again retries only what
   failed.

| Secret | For |
| --- | --- |
| `VSCE_PAT` | Publishing: a token of the publisher `delta-forge` with the scope Marketplace (Manage). |
| `SM_HOST`, `SM_API_KEY`, `SM_CLIENT_CERT_FILE_B64`, `SM_CLIENT_CERT_PASSWORD`, `SM_KEYPAIR_ALIAS` | Signing on Windows, with DigiCert KeyLocker. |
| `APPLE_CERT_P12_B64`, `APPLE_CERT_PASSWORD`, `APPLE_ID`, `APPLE_APP_PASSWORD`, `APPLE_TEAM_ID` | Signing and notarizing on macOS. |

The Marketplace takes a version once, so raise SQLFlow's version and add its
section to the extension's `CHANGELOG.md` before the next one. A product that
composes this extension (below) carries the same commands and views, so a person
installs one of the two.

## The VSCode extension

The extension signs in through the MCP server and shows the GUI's own pages. It starts the server on first use and signs
in through its `login` tool: the browser opens the control plane's approval, which goes on to the GUI, so an account that
signs in with Microsoft Entra approves there. The server keeps the session, and an assistant registered with the same
program shares it. The extension registers the server with VS Code's own assistants, once per mode, and with Claude Code
when the person signs in; **Connect an AI Assistant** prints another client's registration from the server's `install`. A
package may carry the `sqlflow` command line beside the server, as `bin/sqlflow`: the extension puts it on the PATH of
every integrated terminal and, once the person signs in, copies it with the server to `~/.sqlflow/bin` on their own PATH.
The server finds it there and `get_environment` tells an assistant how to call it and what its verbs do, a module's among
them (`McpModule::cli_uses`), so what would be a person clicking can be a script. A person
signs in once: `~/.sqlflow/credentials.json`, the file `sqlflow login` keeps per control plane, is shared by the command line
and the server, which reads what another client wrote on its next call.

### One drawn side bar, and the GUI's pages in tabs

The extension contributes one view, a webview, and no tree of the editor's own. The view and every page are the GUI
itself: `../gui/src/embed` is a second entry to the workbench's sources (the hosted build), which renders the pages
without the workbench's chrome, wears the host design (its tokens are the editor theme's `--vscode-*` variables, so a
page follows the person's theme), and hands every call to its host instead of to the browser.

| Part | Where | What it does |
| --- | --- | --- |
| The contract | `../gui/src/embed/protocol.ts` | Every message a page and its host exchange, compiled by both sides. |
| The page's transport | `../gui/src/embed/hostTransport.ts` | The API client's calls, carried by the host and answered as fetch answers. |
| The carrier | `src/gui/carrier.ts` | Makes a page's call to the control plane with the person's credential, and streams what streams. |
| The credential | `src/gui/credentials.ts` | Reads the credential the server keeps, where the server reads it. Never writes. |
| The page of a webview | `src/gui/hostedHtml.ts` | The HTML and its content security policy. |
| A webview's link | `src/gui/hostedLink.ts` | Everything said between one webview and the extension, each message checked. |
| The tabs | `src/gui/hostedPages.ts` | A page per tab, reused by address, restored after a restart. |
| The side bar | `src/gui/hostedSideBar.ts` | The workbench's search and menu, a repository's sync, and who is signed in. The files are the editor's Explorer's. |

A page is given no credential. Its content security policy admits no host (`connect-src` is the extension's own files),
so it reaches the control plane only by asking the extension, which makes the call under the person's sign-in and refuses
any address but the control plane's, any method the API does not have, and any header a page has no reason to set. A page
therefore shows what the same person sees in the GUI, and nothing a model reads: the MCP server's rule about what an
assistant is told is untouched.

A YAML file is a pipeline document by what it holds (`src/documents/recognition.ts`, which follows
`FlowDocumentRecognition` and the engine's document kinds), since a repository's flows are plain `*.yaml` files. What one
file cannot know, such as the schedule a flow joins or the connections other flows use, comes from
`src/editor/references.ts`, which reads the workspace and the estate.

A product composes the extension as it composes the MCP server. `src/host.ts` is the library; a host is a package of its
own that compiles these sources in place and calls `activateHost`:

```ts
export async function activate(context: vscode.ExtensionContext) {
    return activateHost(context, {
        product: 'Widget',
        mcp: { program: 'widget-mcp', providerId: 'widget.mcp', searchPaths: () => [] },
        lspSearchPaths: () => [],
        censusDirectories: (extensionPath) => [path.join(extensionPath, 'dist', 'census')],
        docCorpora: (extensionPath) => [path.join(extensionPath, 'dist', 'reference')],
        skeletons: [],
        cliVerbs: [],
        modules: [widgetModule],
    });
}
```

| A module adds | With | What it gets |
| --- | --- | --- |
| A page | `pages.open` | A page of the GUI, its own among them, in a tab of the editor. |
| References | `references.register` | What a key may hold and the file a value refers to, as completion, links and go to definition. |
| Lenses | `lenses.register` | Actions at the top of a document. |
| Commands | `command` | A command that reads the estate: a failure is shown, a missing sign-in offers one. |

A module's pages are its GUI module's: a host builds the hosted entries with its modules registered (`renderHosted`,
`renderHostedSideBar`) and lays the build out with `../gui/hosted.build.ts`, so the extension finds the same files in a
host's `dist/hosted` as in its own.

VS Code reads a manifest as a file, so a host's `package.json` restates what this one contributes under the same `sqlflow.*`
ids, and a host's extension replaces this one rather than sitting beside it.

```sh
npm run compile   # type check
npm test          # the unit tests, which need no editor
```

## Test

```sh
cargo test --workspace
```

## MCP server

Register the built binary with an AI assistant (or use the extension's
**SQLFlow: Set Up MCP Server** command):

```sh
claude mcp add sqlflow --env SQLFLOW_CONTROL_PLANE_URL=http://localhost:8080 -- /path/to/sqlflow-mcp
```

Then, from the assistant, run the `login` tool (device flow) or
`set_access_token`. The device flow is served by the control plane at
`POST /api/v1/auth/device` and approved in a browser at `/device`. Over HTTP
(`sqlflow-mcp http`) every call carries its caller's bearer, so those sign-in
tools are not listed there.

The server's instructions are the assistant's one set of rules: the GUI chat
and the Slack bot read them from the server's `initialize` answer and add only
how their surface renders an answer, and an editor's assistant reads the same
text. A conversation is in estate mode or data mode (`src/modes.rs`), and only
the person's command moves it: a message starting with `!data` or a bare `!` puts
it in data mode until `!exit` (or `!estate`), so follow-ups need no command, and
every session refuses a call of a tool its mode does not answer. A client that
opens a session per message reads the command itself and names the mode on the
address (`?mode=data`, `?mode=estate`): the session lists only that mode's tools
and no switch. A session that names none lists every tool and starts in estate
mode; its model passes the person's message to `start_data_mode` or
`end_data_mode`, and the server switches only on the command it reads there.
`get_mode` says which mode a session is in and what set it. The grammar of a
command is one for every reader, held by `tests/assistant-commands.json`. A session is given the
instructions of its mode at `initialize`, naming only what it lists: a data-mode
session gets the modes, the rules for a question answered from data and the rules
every answer follows, a small part of the whole; an estate-mode session everything
but the data rules. The rule that every stated fact is a value a tool returned is
stated once there, not in each tool's description.

An editor's assistant keeps one session and may not refresh its tools, so it
lists every tool unless the server is registered in a mode (Claude Code's
terminal runs a message starting with `!` as a shell command, so there it is): `sqlflow-mcp --mode
data` (or `--mode estate`, or `SQLFLOW_MCP_MODE`) lists that mode's tools and the
sign-in tools, gives that mode's instructions, and stays in the mode: the switch
tools are not listed, and a call of the other mode's tool says which registration
answers it. Register the server once per mode
(`sqlflow-mcp install claude --mode data` prints `claude mcp add sqlflow-data --
<path> --mode data`) and turn on the one a chat needs; a data-mode registration
lists about a dozen tools. An unknown argument or mode stops the server with its
usage.

To write SQL, start from `find_similar_questions`: when no saved answer is
trusted, its answer's `grounding` carries the semantic layer the question needs
(the tables, their allowed columns, keys, joins, measures, the examples close to
the question, and each context's instructions). The layer's own tools find a
table the grounding does not hold: `get_semantic_layer` (the layer's
instructions, where its tables live, and its measures), `search_semantic_layer`
(tables, columns, and measures by name or business synonym), and
`describe_semantic_table` (one table's allowed columns, key, joins, measures,
example queries, and consumers). They serve only the tables and columns on the
column allow-list, and they are the only schema tools a data-mode session lists.

For lineage and code questions, browse with `list_schemas` (every server/database/
schema and its object count) and `lineage_objects` (filter by database, schema,
kind, or name). Then, for a specific object, `describe_object` returns its
identity, columns, generating script, module body, and lineage edges in one
payload.

### Two change histories, two tool families

The estate versions two different things, so "what changed" has two answers and the tools stay separate rather
than merging into one ambiguous search:

| Question | Tools | Reads |
| --- | --- | --- |
| What changed in a managed **database** (tables, views, procedures)? | `database_schema_changes`, `database_schema_history_databases`, `database_object_compare`, `database_object_ddl` | The schema history the source-control (`scm`) flows record when they snapshot each database |
| What changed in a **pipeline definition** (the flow YAML)? | `flow_definition_history`, `flow_definition_file_history`, `flow_definition_diff` | The git history of the repository the estate syncs |

Both are served by the control plane, which resolves the git credential itself from the reference stored against
the repo source or the scm flow. The MCP server holds no git credential and cannot address an arbitrary remote:
only repositories the estate already manages are readable.

Every online result carries a `links` object per row: the GUI page for the row
itself, its lineage graph, and the entities it references (its flow, the objects
a lineage step touches, the run behind a file). Use them when an answer names a
table, flow, or run, so the reader can open it instead of hunting for it.

Every SQL field of a result (`sql`, and any field whose name ends in `Sql`, such
as `sourceSql`, `reportSql` or `failedStatementSql`) comes laid out on lines, a
clause to a line and two spaces to an indent, because the control plane holds
most statements as one line and an editor or Slack shows them as they come
(`src/sql_format.rs`). Only the whitespace between tokens changes: names,
literals, comments and keyword case stay as written, and a statement that cannot
be laid out without changing a token comes back exactly as it was. A host
module's results, rendered with `json_str`, get the same layout.

Environment: `SQLFLOW_CONTROL_PLANE_URL` (default `http://localhost:8080`),
`SQLFLOW_CONTROL_PLANE_TOKEN` (optional token override), `SQLFLOW_GUI_URL`
(public GUI base URL; makes those links absolute instead of root-relative),
`SQLFLOW_MCP_LOG` (log filter). Config and token are persisted under
`~/.sqlflow/`.

A flow of a kind a host module registers is run with `trigger_run` like any other, with the kind's own arguments in
place of the built-in overrides: `operation` (what the run does, by the name the kind gives it), `values` (the flow's
parameter values) and `payload` (a JSON object the kind owns). The control plane hands them to the kind, which
validates them; SQLFlow's own kinds refuse them.

### Host modules

A product built on SQLFlow composes the control plane, the CLI and the GUI with modules of its own, and its MCP server
the same way. `sqlflow-mcp` is a library (`sqlflow_mcp`) whose binary is the host with no modules; a host crate depends
on it, names its program, and adds what its module contributes:

```rust
use sqlflow_mcp::rmcp::handler::server::wrapper::Parameters;
use sqlflow_mcp::rmcp::{self, schemars, tool, tool_router};
use sqlflow_mcp::{EmptyInput, McpContext, McpHost, McpModule};

#[derive(Clone)]
struct WidgetTools { ctx: McpContext }

#[tool_router(router = router)]
impl WidgetTools {
    #[tool(description = "List the widgets the estate holds.")]
    async fn list_widgets(&self, Parameters(_): Parameters<EmptyInput>) -> String {
        self.ctx.get("/api/v1/widgets", &[]).await
    }
}

#[tokio::main]
async fn main() -> anyhow::Result<()> {
    let module = McpModule::new("widget")
        .tools(|ctx| (WidgetTools { ctx }, WidgetTools::router()))
        .instructions("WIDGETS:\n- list_widgets lists them.");
    sqlflow_mcp::run(
        McpHost::new("widget-mcp", env!("CARGO_PKG_VERSION"))
            .registered_as("widget")
            .state_prefix("widget-mcp")
            .with_module(module),
    )
    .await
}
```

| A module adds | With | What it gets |
| --- | --- | --- |
| Tools | `McpModule::tools` | A service type of its own carrying `#[tool]` methods, listed beside SQLFlow's and called through the server's one dispatch. `McpContext` is the control-plane client (`get`, `get_about`, `post`, and `follow_task` for a compute task an endpoint queued), the GUI links, and whether the server runs over HTTP. Over HTTP a module's requests carry the calling user's bearer, as SQLFlow's do. |
| Instructions | `McpModule::instructions` | Its section of the text a client reads at `initialize`, after SQLFlow's own. |
| Reference pages | `McpModule::docs` | `DocPage`s (metadata plus an `include_str!` body) the doc tools search and fetch beside the embedded corpus. |
| GUI links | `McpModule::link_rule` | A rule that recognises its rows and links them to its pages. A rule that returns a `page` claims the row, so it is not read as one of SQLFlow's that carries the same fields; the row's references (its run, its flow) are still linked. |
| Key census files | `McpModule::census` | The census of each flow kind and document it adds (the format above), so `validate_flow`, `list_flow_keys` and `describe_flow_key` cover them. |

The host itself names the program (`--version`, the server's reported implementation, the user agent, the label of the
access token it mints), the name `install` registers it under, and the prefix of its two state files under
`~/.sqlflow/`, so it can be installed beside `sqlflow-mcp` and signed in to a control plane of its own.

A host also says which of SQLFlow's own tools it does not offer (`McpHost::without_tools`): a product that answers from
metadata alone leaves out the tools that read rows (`prepare_query`, `run_query` and the rest of the data-operations
surface). A tool left out is neither listed nor callable, and the instructions end by naming what is not offered, since
other tools' descriptions still refer to it. In the same way it leaves out pages of SQLFlow's documentation
(`McpHost::without_docs`), such as the page of a source type it has no reader for: a page left out is neither listed,
searched nor fetched, a related list naming it leaves it out, and a module may index a page of its own under its id. An
id that is not one of SQLFlow's pages stops the host at start.

Everything a module declares is checked when the host starts, and a problem stops the server with a message naming the
module: a name another module took, a tool SQLFlow's server already has, a page id already indexed, a census that does
not parse. The same goes for a tool the host leaves out that SQLFlow's server does not have, so one renamed upstream is
never offered again by accident. `tests/host_module.rs` composes a probe module through this public API and drives it over both transports.
