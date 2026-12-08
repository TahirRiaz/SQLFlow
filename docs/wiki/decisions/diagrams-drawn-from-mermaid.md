---
id: wiki-diagrams-drawn-from-mermaid
title: "A diagram is drawn by the MCP server from Mermaid the model writes"
type: decision
summary: "Why render_diagram draws Mermaid with merman, how its SVG reaches a client (a view's content, a file, or the chat's stored diagram), and what was rejected."
keywords:
  - render_diagram
  - diagram
  - mermaid
  - merman
  - svg
  - mcp apps
  - structuredContent
  - ui resource
  - mermaid-rs-renderer
  - dark theme
  - chat diagram
  - diagram block
  - zoom
  - pan
  - keep_direction
sourceRefs:
  - tools/sqlflow-mcp/src/diagram.rs
  - tools/sqlflow-mcp/src/diagram_view.html
  - tools/sqlflow-mcp/src/diagram_theme.json
  - tools/sqlflow-mcp/src/server.rs
  - tools/sqlflow-mcp/Cargo.toml
  - Dockerfile.mcp
  - src/SqlFlow.ControlPlane/Api/ChatEndpoints.cs
  - gui/src/features/chat/DiagramEmbed.tsx
  - gui/src/features/chat/DiagramCanvas.tsx
  - gui/src/features/chat/diagramView.ts
referenceRefs:
  - guide-mcp-diagrams
  - guide-chat-assistant
related:
  - wiki-the-mcp-server-is-the-assistants-one-definition
updated: 2026-12-08
---

# A diagram is drawn by the MCP server from Mermaid the model writes

Asked to show something as a diagram, a model drew it itself, in text, ASCII art or hand-written SVG, and the result was
poor: boxes that do not line up, edges that cross labels, nothing a person would keep. Laying a graph out is the hard
part, and it is work for a layout engine, not for a model. A model does write Mermaid well, so `render_diagram` takes
the diagram as Mermaid and the server draws it. The Mermaid is the model's working form only: the person was always
meant to see the picture, never the script (the user's words when the tool was asked for: "mermaid is never going to be
sent back").

## Why merman

The server is Rust, so a Rust renderer links straight into it, with no browser and no Node. Four were weighed:

| Crate | What decided |
| --- | --- |
| merman | Checked against Mermaid 12.4.1's own SVGs, family by family, across 37 families; the Zed editor's Mermaid backend; MIT or Apache-2.0. Taken. |
| mermaid-rs-renderer | Its README says its output may not yet match mermaid-cli; 23 families. |
| selkie-rs, rusty-mermaid | No parity corpus published; early releases. |

An independent benchmark (mermaid-rust-benchmark, November 2026) drew a complex flowchart in 1.3 ms with merman and
111.5 ms with mermaid-rs-renderer; a probe of merman 0.12.2 drew each of nine families in under 14 ms. merman also bounds
what one render may use, sanitizes labels and links, and reads no file and no network, which matters for input a model
wrote. Mermaid itself (mermaid-cli) was not considered for the server: it needs a headless browser beside it.

merman 0.12 needs Rust 1.95, which moved the MCP image's build stage (`Dockerfile.mcp`) up from 1.94.

## Why Shoal lays them out

The first version used Dagre, Mermaid's default, with curved edges. The same lineage flowchart, state diagram and ER
diagram were then drawn with Dagre, ELK and Shoal (merman's layered engine), all with right-angle edges. Dagre stacked a
left-to-right flowchart's groups vertically under crossing curves and left state labels floating off their edges. ELK
drew the grouped flowchart best, but crowded the state diagram's edges and hid ER cardinality markers behind the boxes.
Shoal drew the state and ER diagrams cleanest and the flowchart nearly as well as ELK, so it is the default; the tool's
`layout` argument picks ELK or Dagre, and a layout the Mermaid names itself wins. ELK is licensed `EPL-2.0 OR
GPL-3.0-or-later`, which fits SQLFlow's GPL-3.0-or-later. A type that takes none of them (a mindmap keeps its tree) is
drawn with its own: merman refuses the layout with a typed error, and the server draws it again without one.

## Why a flowchart too wide for the chat is drawn turned

Once diagrams reached the chat, some came out as "a small line rather than a rich canvas that uses the available width"
(the user's words). The cause was the tool's own advice: its description asked for LR on flows and pipelines, so a model
wrote a pipeline of eight steps left to right, about 1,600 pixels wide and 130 tall, and the chat, a column about 700
pixels wide that fits a drawing and never stretches it, showed it at under half its size. The same Mermaid drawn top
down is 200 pixels wide and shown at full size; a pipeline with a fan-out at its end, 1,603 by 311 left to right, is 588
by 839 top down.

Telling the model alone was not enough, since a model follows such advice only most of the time, so the server checks
the drawing. A flowchart that would be shown at under 80% of its size in a 720 by 720 canvas is drawn the other way
round as well, and the turned drawing is kept when it is shown at least a quarter larger; the answer tells the model so
its words match the picture, and `keep_direction` keeps a direction the person asked for. Turning means rewriting the
direction on the flowchart's first line and on each subgraph's `direction` line, which Mermaid's grammar makes exact;
other diagram types have no such switch, or none a reader expects turned, so they are drawn as written. Wrapping a long
chain into rows, which would fill the width better still, has no form in Mermaid and no option in merman's engines.

Zoom and pan came with it, because a drawing that fits the column can still be too dense to read, and a person asked
for them: the chat's canvas zooms with Ctrl and the wheel or a pinch, pans by dragging, and opens full screen. The
wheel alone keeps scrolling the chat, since a canvas that takes the wheel traps a reader scrolling past it. The view
the MCP Apps clients show does the same in its own script, as it loads nothing from anywhere.

## Why the SVG reaches the client as a view's content

An MCP tool can answer with an image block, but the SVG cannot ride there: Claude's API takes PNG, JPEG, GIF and WebP
images, not SVG, and whatever a tool puts in `content` reaches the model as context. The MCP Apps extension
(`io.modelcontextprotocol/ui`) gives a tool a page of its own, `ui://sqlflow/diagram`: a client that shows views reads
the page and hands it the result, whose `structuredContent` (the SVG) the extension keeps out of the model's context.
The model is told only what it drew.

A client without views gets something else, decided per session from what it declared at `initialize`:

- Over stdio the server runs on the person's machine, so it saves the SVG as a file and the model gives the path.
- Over HTTP without views nothing would reach the person, so the tool is not listed there and a call is refused.

## Why the GUI chat stores the drawing

The GUI chat and the Slack bot run the tools through a model provider's MCP connector (Anthropic's, or Azure AI
Foundry's Responses API), on the assistant surface. The provider runs the tool and feeds its answer to the model; the
control plane never sees it. The first version decided reach from the client's declared capabilities alone, and
Foundry's connector declares MCP Apps: the server answered "the person sees it in the chat", handed the SVG to the
provider, and the chat showed nothing. On the assistant surface the provider's views are not where the person is, so
they now count for nothing there.

Two ways back to the chat were weighed. Putting the SVG in the tool's text, for the control plane to lift out of the
provider's stream, makes the model carry it: a diagram is tens of kilobytes of markup, roughly 15,000 to 25,000 tokens,
and the transcript replays it on every later turn. Storing it costs a table: each chat run names its conversation on
the MCP address (`conversation=<id>`), the server stores the drawing there with the run's delegated token, and the tool
hands the model a `diagram` block holding the stored id, the way a query's result reaches the chat as a `query-result`
block. The chat draws the stored SVG as an image. A diagram belongs to its conversation and goes with it, through every
path a conversation is deleted by. The Slack bot's runs name no conversation, and Slack draws no SVG, so it is not
offered the tool.

A PNG for the model to look at was weighed and left out: rasterizing needs fonts compiled in (a probe binary with PNG
and bundled fonts was 36 MB), and the person, not the model, is who the picture is for.

## Why the portable SVG, in the GUI's palette

merman's default SVG matches Mermaid's markup, including HTML labels inside `<foreignObject>`, which many viewers do not
draw. The resvg-safe pipeline turns those labels into SVG text and drops script and animation, so the same file reads in
a browser, an editor and an image viewer. Every diagram also carries ids of its own, since merman otherwise names every
diagram `merman` and two on one page would style each other.

The palette is the GUI's (`diagram_theme.json`, from `gui/src/index.css`), dark unless the caller asks for light, as
the person asked when the tool was built. The theme paints the canvas, so a dark diagram does not depend on the page
behind it. A probe found the one way around it: a colour the Mermaid sets itself (`classDef`, `style`) wins over the
theme, and a light fill on the dark canvas hid its label. So the description asks the model to leave colour to the
theme, and an answer to a diagram that sets colours says so again.
