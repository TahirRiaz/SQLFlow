# Change log

What changed in the SQLFlow extension for VS Code, newest first. The extension carries SQLFlow's version; the changes to
SQLFlow itself are in the [repository's change log](https://github.com/TahirRiaz/SQLFlow/blob/master/CHANGELOG.md).

## [3.0.0]

The first release on the Marketplace, with SQLFlow v3.

### Writing flows

- Completion, hover and problems for every key of every flow kind, offline and with no sign-in, from the language engine
  SQLFlow validates with. A YAML file is recognised as a pipeline document by what it holds, whatever its name.
- Links from a flow to the schedule it joins and the connections it names, read from the workspace and the estate.
- New Document, Validate Document, Validate Repository, Compare with Synced, and Run a Command Line Verb on This Document.
- Search Docs, and Open Docs for Key Under Cursor: SQLFlow's reference pages and its wiki come in the package and open
  in the editor's preview.

### The estate in the editor

- One side bar, the workbench's own navigation: its search, its menu, and a repository's sync.
- The workbench's pages in editor tabs, in the colours of the editor's theme: flows, runs, schedules, reports, lineage
  and the access audit. A tab comes back after a restart on the page it showed.
- Several environments (dev, test, prod), each with its own control plane, with Switch or Add an Environment.

### Sign-in, the assistant and the command line

- Sign in through the browser, Microsoft single sign-on included, or with an access token. The editor, its chat, the
  assistants you connect and the `sqlflow` command line share one sign-in.
- SQLFlow's MCP server is registered with the editor's chat, and Connect an AI Assistant registers it with Claude Code,
  Cursor or Codex.
- The `sqlflow` command line is on the path of every integrated terminal, and can be put on your own path for other
  tools.
- The language server, the MCP server and the command line come in the package for Windows, Linux and macOS (Apple
  silicon and Intel), signed.
