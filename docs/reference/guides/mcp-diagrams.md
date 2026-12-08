---
id: guide-mcp-diagrams
title: "Diagrams from the MCP server: render_diagram draws the Mermaid a model writes"
type: guide
summary: render_diagram, the MCP tool a model draws with. It writes Mermaid, merman draws it as SVG in the GUI's palette, and the client shows the picture.
keywords:
  - diagram
  - render_diagram
  - mermaid
  - merman
  - svg
  - flowchart
  - sequence diagram
  - mcp apps
  - ui resource
  - view
  - picture
  - chart
  - dark theme
  - zoom
  - pan
  - full screen
  - keep_direction
related:
  - guide-chat-assistant
  - guide-slack-assistant
sourceRefs:
  - tools/sqlflow-mcp/src/diagram.rs
  - tools/sqlflow-mcp/src/diagram_view.html
  - tools/sqlflow-mcp/src/diagram_theme.json
  - tools/sqlflow-mcp/src/server.rs
  - tools/sqlflow-mcp/src/config.rs
  - tools/sqlflow-mcp/src/control_plane.rs
  - src/SqlFlow.ControlPlane/Api/ChatEndpoints.cs
  - src/SqlFlow.Assistant/AssistantSettings.cs
  - gui/src/features/chat/DiagramEmbed.tsx
  - gui/src/features/chat/DiagramCanvas.tsx
  - gui/src/features/chat/diagramView.ts
---

# Diagrams from the MCP server

Ask an assistant connected to the SQLFlow MCP server for a diagram ("draw how this flow's files reach the warehouse",
"show the run's steps as a sequence diagram") and it answers with a picture. The model does not draw the picture
itself: it writes the diagram in [Mermaid](https://mermaid.js.org/), calls `render_diagram` with it, and the server
draws it as SVG with [merman](https://github.com/Latias94/merman), a headless Rust implementation of Mermaid checked
against Mermaid's own output. The Mermaid is the model's working form only; the person sees the drawing.

## The tool

| Argument | Meaning |
| --- | --- |
| `mermaid` | The whole diagram, its type on the first line (`flowchart LR`, `sequenceDiagram`, `erDiagram`, ...). At most 50,000 characters, Mermaid's own limit. Required. |
| `title` | A short title shown above the diagram, which also names its saved file. One line, at most 120 characters. |
| `appearance` | `dark` (the default) or `light`. |
| `layout` | `shoal` (the default: merman's layered engine, crossings reduced, groups kept together, edges at right angles), `elk` (the Eclipse Layout Kernel, often clearest for a large flowchart of nested groups) or `dagre` (Mermaid's classic layout). A `layout:` the Mermaid names in its own frontmatter wins. A type that takes none of them (a mindmap's tree) is drawn with its own, and the result says so. |
| `keep_direction` | `true` draws a flowchart in the direction its Mermaid names even when it does not fit a chat ([fitted to the chat](#fitted-to-the-chat)). Set only when the person asked for that direction. |

Every Mermaid diagram type merman draws is accepted: flowchart, sequence, class, state, entity relationship, Gantt,
pie, mindmap, timeline, user journey, git graph, C4, architecture, block, quadrant, XY chart, Sankey, requirement,
packet, radar, treemap, kanban and the rest. Shoal, ELK and Dagre lay them out (see `layout`), Cytoscape where Mermaid
uses it, and every edge is drawn at right angles (the theme's `orthogonal` edge style).

The tool reads nothing: no control plane, no catalog, no data. A diagram of the estate is drawn from what the other
tools answered.

## What the person sees

The SVG is the portable kind: labels are SVG text (no HTML inside the SVG), it carries no script or animation, links
use only safe schemes, and its canvas is painted in, so it reads the same in a browser, an editor or an image viewer.
Its element ids are its own (`diagram-<key>`), so two diagrams on one page never restyle each other.

How it reaches the person depends on the client:

| Client | What happens |
| --- | --- |
| The GUI chat (the assistant surface, `surface=assistant`, with the run's conversation on the address, `conversation=<id>`) | The model's provider runs the tool, so the chat never sees its answer. The server stores the SVG in the conversation through the control plane, as the caller (`POST /api/v1/chat/conversations/{id}/diagrams`), and hands the model a fenced `diagram` block holding the stored id; the answer places the block, and the chat draws the picture there ([the chat assistant](chat-assistant.md#diagrams)). The provider's own MCP Apps support is ignored on this surface: its views are not where the person is. |
| Shows MCP Apps views, anywhere but the assistant surface (declares the `io.modelcontextprotocol/ui` extension at `initialize`) | The tool names its view, `ui://sqlflow/diagram`, in `_meta.ui.resourceUri`; the client reads that page (`resources/read`) and shows the SVG in the chat, inline, with full screen where the client offers it. The SVG rides in the result's `structuredContent`, which such a client keeps out of the model's context. |
| Over stdio, without views (a terminal assistant such as Claude Code) | The server runs on the person's machine, so it saves the SVG and the model gives the person the file's path. |
| Over HTTP otherwise (the Slack bot's runs, which name no conversation, and a client without views) | `render_diagram` is not listed: a drawn diagram would reach nobody. A call made anyway is refused, so the model answers in words. |

Over stdio the SVG is always saved, whether or not the client shows views, as `<title or type>-<key>.svg` in
`~/.sqlflow/<prefix>-diagrams/` (`mcp-diagrams` for SQLFlow's own server). The key comes from the Mermaid and the
arguments it was drawn with, so drawing the same diagram again writes the same file. The folder keeps the newest 100 diagrams.

The model is told what it drew and where, never handed the SVG, and is asked not to repeat the Mermaid in its answer.

## Fitted to the chat

A chat shows a diagram in a column about 700 pixels wide, and fits the drawing into it, never past the size it was
drawn at. A pipeline of eight steps drawn left to right is about 1,600 pixels wide and 130 tall, so it would be shown
at under half its size: a strip of small text across the column. Drawn top down it is 200 pixels wide and fills the
column at full size.

So a flowchart is fitted to a 720 by 720 pixel canvas. When the drawing as written would be shown there at under 80% of
its size, the server draws it again the other way round (left to right becomes top down, top down becomes left to
right, and each subgraph's own `direction` turns with it), and keeps the turned drawing when that is shown at least a
quarter larger. The answer tells the model which way the drawing runs, so it does not describe it the other way. A
flowchart that fits either way keeps its direction, other diagram types are never turned, and `keep_direction` keeps the
direction the person asked for. The tool's description asks the model to draw most flowcharts top down in the first
place.

## Zoom and pan

The GUI chat and the MCP Apps view show the drawing on a canvas of its own colour, fitted to the answer's width and no
taller than 720 pixels, with a control in its lower left corner:

| To | Do |
| --- | --- |
| Zoom where the pointer is | Ctrl (or Cmd) and the wheel, or pinch on a trackpad or touch screen; double click zooms in. In the chat the wheel alone still scrolls the chat. |
| Pan | Drag a drawing larger than its frame. |
| Zoom, pan or see it whole from the keyboard | Focus the drawing, then `+` and `-`, the arrow keys, and `0`. |
| See the whole drawing again | **Show the whole diagram** in the control. |
| Use the whole screen | **Full screen** in the control (in the MCP Apps view, where the client offers full screen). There the wheel zooms without a key, and the drawing grows to fill the screen, up to twice its drawn size. |

A drawing zooms to four times its drawn size and no further out than the whole drawing. It is drawn afresh at each
size, so text stays sharp.

## Colours

Every diagram is drawn in the GUI's own palette (`diagram_theme.json`: the surfaces, text and chart colours of
`gui/src/index.css`), dark unless `appearance` is `light`. A `%%{init: {"theme": ...}}%%` directive in the Mermaid
does not override it. A `classDef`, `style` or `fill:` written in the Mermaid does, and a light fill on the dark
canvas can leave a label unreadable, so the tool's description asks the model to leave colour to the theme, and the
answer to a diagram that sets colours repeats it.

## When the Mermaid is wrong

A diagram that does not parse is not drawn. The tool answers the model with merman's message, the line and column it
points at and that line's text, so the model fixes the line and calls again:

```text
The Mermaid did not parse. Diagram parse error (flowchart-v2): Unterminated node label (missing `]`).
At line 2, column 4:   A[Start --> B
Fix it and call render_diagram again with the whole diagram.
```

A first line that names no diagram type is answered with the types that do. Drawing is bounded: a diagram larger than
the renderer's limits, or one that takes longer than 20 seconds, is stopped and the model is asked to split it.
