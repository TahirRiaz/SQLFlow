//! Diagrams drawn for the person: the model writes Mermaid, this module renders it as SVG, and the client shows the SVG.
//!
//! A model that draws a diagram itself, in text or by hand-written SVG, draws it poorly. So `render_diagram` takes the
//! diagram as Mermaid, the one form a model writes well, and merman (a headless Rust implementation of Mermaid, checked
//! against Mermaid's own output) lays it out and draws it. The Mermaid is the model's working form only: what reaches the
//! person is the picture.
//!
//! The SVG reaches the client two ways. A client that shows MCP Apps views (the `io.modelcontextprotocol/ui` extension)
//! gets it in the result's `structuredContent`, which it hands to this server's view ([`VIEW_URI`]) and keeps out of the
//! model's context; the model is told only what was drawn. Over stdio the server runs on the person's own machine, so it
//! also saves the SVG as a file ([`DiagramFiles`]) and names the path, which is how a client without views (a terminal)
//! shows it. A session over HTTP whose client shows no views has neither, so the tool is not listed for it.
//!
//! Every diagram is drawn in SQLFlow's own palette (`diagram_theme.json`, the GUI's surfaces, text and chart colours),
//! dark unless the caller asks for light, with its canvas painted in so it reads the same in any viewer. The SVG is the
//! portable kind: labels as SVG text, no HTML inside it, no script and no animation.

use std::fmt;
use std::path::{Path, PathBuf};
use std::sync::OnceLock;
use std::time::{Duration, Instant};

use merman::svg::SvgPipeline;
use merman::theme::{Appearance as ThemeAppearance, ThemeDocument, ThemeSelection};
use merman::{LayoutBackend, OperationControl, RenderError, Renderer, TerminalDiagnosticClass};
use rmcp::model::{
    CallToolResult, ClientCapabilities, ContentBlock, MetaObject, ReadResourceResult, Resource, ResourceContents,
};
use rmcp::schemars::{self, JsonSchema};
use serde::Deserialize;
use serde_json::{json, Value};

/// The tool's name.
pub const RENDER_DIAGRAM: &str = "render_diagram";

/// The view a client that shows MCP Apps views draws a diagram in.
pub const VIEW_URI: &str = "ui://sqlflow/diagram";

/// The MIME type of an MCP Apps view, as the extension names it.
pub const VIEW_MIME_TYPE: &str = "text/html;profile=mcp-app";

/// The MCP Apps extension's identifier, under which a client declares that it shows views.
pub const UI_EXTENSION: &str = "io.modelcontextprotocol/ui";

/// The longest Mermaid the tool takes, in characters: Mermaid's own `maxTextSize`.
pub const MAX_SOURCE_CHARS: usize = 50_000;

/// The longest title the tool keeps, in characters; a longer one is cut at a word.
const MAX_TITLE_CHARS: usize = 120;

/// How long one diagram may take to draw before it is stopped.
const RENDER_DEADLINE: Duration = Duration::from_secs(20);

/// How many saved diagrams a folder keeps: the newest, so the folder stays bounded however long the server runs.
pub const KEPT_FILES: usize = 100;

const VIEW_HTML: &str = include_str!("diagram_view.html");
const THEME_DOCUMENT: &str = include_str!("diagram_theme.json");

/// Which of the palette's two appearances a diagram is drawn in.
#[derive(Clone, Copy, Debug, Default, PartialEq, Eq, Deserialize, JsonSchema)]
#[serde(rename_all = "lowercase")]
pub enum Appearance {
    /// Light text on the GUI's dark surfaces; the default.
    #[default]
    Dark,
    /// Dark text on the GUI's light surfaces.
    Light,
}

impl Appearance {
    /// The appearance's name, as the tool's argument spells it.
    pub fn name(self) -> &'static str {
        match self {
            Appearance::Dark => "dark",
            Appearance::Light => "light",
        }
    }

    fn theme(self) -> ThemeAppearance {
        match self {
            Appearance::Dark => ThemeAppearance::Dark,
            Appearance::Light => ThemeAppearance::Light,
        }
    }
}

/// Which engine lays a diagram out. Compared on the same flowchart, state and ER diagrams, Shoal drew the state and ER
/// diagrams most cleanly and the grouped flowchart nearly as well as ELK, so it is the default. A diagram that names a
/// `layout:` in its own frontmatter keeps it, as Mermaid lets it.
#[derive(Clone, Copy, Debug, Default, PartialEq, Eq, Deserialize, JsonSchema)]
#[serde(rename_all = "lowercase")]
pub enum Layout {
    /// merman's layered engine: ranks, crossings reduced, groups kept together, edges at right angles. The default.
    #[default]
    Shoal,
    /// The Eclipse Layout Kernel's layered engine, Mermaid's `layout: elk`: often the clearest for a large flowchart of
    /// nested groups, with hops where edges cross.
    Elk,
    /// Mermaid's classic layout.
    Dagre,
}

impl Layout {
    const ALL: [Layout; 3] = [Layout::Shoal, Layout::Elk, Layout::Dagre];

    /// The layout's name, as the tool's argument spells it.
    pub fn name(self) -> &'static str {
        match self {
            Layout::Shoal => "shoal",
            Layout::Elk => "elk",
            Layout::Dagre => "dagre",
        }
    }

    fn backend(self) -> LayoutBackend {
        match self {
            Layout::Shoal => LayoutBackend::Shoal,
            Layout::Elk => LayoutBackend::Elk,
            Layout::Dagre => LayoutBackend::Dagre,
        }
    }
}

/// The space a chat shows a diagram in, in CSS pixels, width then height: a column about 700 wide (the GUI's thread is
/// 44rem, a chat client's about the same) and as tall. A viewer fits the drawing into it, never past its drawn size, so a
/// flowchart far wider than tall is shown as a strip of small text, and one far taller than wide as a shrunken column.
pub const CHAT_CANVAS: (f64, f64) = (720.0, 720.0);

/// How much larger a flowchart drawn the other way round must be shown in [`CHAT_CANVAS`] before it is drawn that way: a
/// quarter, so one that fits either way keeps the direction its Mermaid names.
const TURN_GAIN: f64 = 1.25;

/// Whether a flowchart may be drawn the other way round when that fits the chat better ([`CHAT_CANVAS`]).
#[derive(Clone, Copy, Debug, Default, PartialEq, Eq)]
pub enum Orientation {
    /// Drawn the other way round when its own way would be shown much smaller than the other; the default.
    #[default]
    Fit,
    /// Drawn the way its Mermaid names, as when the person asked for that direction.
    AsWritten,
}

impl Orientation {
    fn name(self) -> &'static str {
        match self {
            Orientation::Fit => "fit",
            Orientation::AsWritten => "as-written",
        }
    }
}

/// The way a flowchart's ranks run, as its first line or a subgraph's `direction` names it.
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum Direction {
    TopDown,
    BottomUp,
    LeftToRight,
    RightToLeft,
}

impl Direction {
    /// The direction Mermaid's two letters name.
    fn parse(token: &str) -> Option<Direction> {
        match token {
            "TB" | "TD" => Some(Direction::TopDown),
            "BT" => Some(Direction::BottomUp),
            "LR" => Some(Direction::LeftToRight),
            "RL" => Some(Direction::RightToLeft),
            _ => None,
        }
    }

    /// The direction a flowchart's first line names: the two letters, or the arrow Mermaid also takes there.
    fn parse_header(token: &str) -> Option<Direction> {
        Direction::parse(token).or(match token {
            "v" => Some(Direction::TopDown),
            "^" => Some(Direction::BottomUp),
            ">" => Some(Direction::LeftToRight),
            "<" => Some(Direction::RightToLeft),
            _ => None,
        })
    }

    fn code(self) -> &'static str {
        match self {
            Direction::TopDown => "TD",
            Direction::BottomUp => "BT",
            Direction::LeftToRight => "LR",
            Direction::RightToLeft => "RL",
        }
    }

    /// The direction across this one: ranks that ran down run right, and the other way round.
    fn turned(self) -> Direction {
        match self {
            Direction::TopDown => Direction::LeftToRight,
            Direction::LeftToRight => Direction::TopDown,
            Direction::BottomUp => Direction::RightToLeft,
            Direction::RightToLeft => Direction::BottomUp,
        }
    }

    /// The direction in words, as the model is told it.
    pub fn words(self) -> &'static str {
        match self {
            Direction::TopDown => "top down",
            Direction::BottomUp => "bottom up",
            Direction::LeftToRight => "left to right",
            Direction::RightToLeft => "right to left",
        }
    }
}

/// A flowchart turned the other way round: its Mermaid with every direction turned across, the direction its first line
/// named (top down when it names none, as Mermaid reads it), and the one it names now.
#[derive(Clone, Debug, PartialEq, Eq)]
struct Turned {
    source: String,
    from: Direction,
    to: Direction,
}

/// `source` with its first line's direction and every subgraph's `direction` turned across ([`Direction::turned`]), so
/// a group drawn across its flowchart stays across it. None when `source` is not a flowchart, or its first line names
/// something that is not a direction. Frontmatter, `%%` comments and directives before the first line are kept as
/// they are.
fn turned(source: &str) -> Option<Turned> {
    let mut lines = source.split_inclusive('\n').peekable();
    let mut out = String::with_capacity(source.len() + 4);
    // Frontmatter opens on the very first line and runs to the next `---`.
    if lines.peek().is_some_and(|line| line.trim() == "---") {
        out.push_str(lines.next()?);
        loop {
            let line = lines.next()?;
            out.push_str(line);
            if line.trim() == "---" {
                break;
            }
        }
    }
    let header = loop {
        let line = lines.next()?;
        let trimmed = line.trim();
        if trimmed.is_empty() || trimmed.starts_with("%%") {
            out.push_str(line);
            continue;
        }
        break line;
    };
    let indent = header.len() - header.trim_start().len();
    let keyword = ["flowchart-elk", "flowchart", "graph"].into_iter().find(|keyword| {
        header[indent..]
            .strip_prefix(keyword)
            .is_some_and(|rest| rest.is_empty() || rest.starts_with(|c: char| c.is_whitespace() || c == ';'))
    })?;
    let after = indent + keyword.len();
    let (token_at, token) = word_at(header, after);
    let (from, header) = if token.is_empty() {
        let from = Direction::TopDown;
        (from, format!("{} {}{}", &header[..after], from.turned().code(), &header[after..]))
    } else {
        let from = Direction::parse_header(token)?;
        (from, format!("{}{}{}", &header[..token_at], from.turned().code(), &header[token_at + token.len()..]))
    };
    out.push_str(&header);
    for line in lines {
        match turned_statement(line) {
            Some(turned) => out.push_str(&turned),
            None => out.push_str(line),
        }
    }
    Some(Turned { source: out, from, to: from.turned() })
}

/// The word in `line` after the spaces and tabs at `from`, up to the next whitespace or `;`, and where it starts.
fn word_at(line: &str, from: usize) -> (usize, &str) {
    let rest = &line[from..];
    let at = from + (rest.len() - rest.trim_start_matches([' ', '\t']).len());
    let len = line[at..].find(|c: char| c.is_whitespace() || c == ';').unwrap_or(line.len() - at);
    (at, &line[at..at + len])
}

/// `line` with the direction it states turned across, when it is a subgraph's `direction` statement (`direction LR`,
/// with an optional `;`); none for any other line.
fn turned_statement(line: &str) -> Option<String> {
    let indent = line.len() - line.trim_start().len();
    let after = indent + "direction".len();
    if !line[indent..].starts_with("direction") || !line[after..].starts_with([' ', '\t']) {
        return None;
    }
    let (at, token) = word_at(line, after);
    let direction = Direction::parse(token)?;
    let tail = &line[at + token.len()..];
    if !tail.trim().trim_start_matches(';').trim().is_empty() {
        return None;
    }
    Some(format!("{}{}{tail}", &line[..at], direction.turned().code()))
}

/// The size a drawing is drawn at, width then height: its root's `viewBox`.
fn drawn_size(svg: &str) -> Option<(f64, f64)> {
    let root = &svg[..svg.find('>')?];
    let view_box = root.split("viewBox=\"").nth(1)?.split('"').next()?;
    let numbers: Vec<f64> = view_box
        .split(|c: char| c.is_whitespace() || c == ',')
        .filter(|part| !part.is_empty())
        .map(str::parse)
        .collect::<Result<_, _>>()
        .ok()?;
    match numbers[..] {
        [_, _, width, height] if width > 0.0 && height > 0.0 => Some((width, height)),
        _ => None,
    }
}

/// The scale a drawing is shown at in [`CHAT_CANVAS`]: fitted to it, never past its drawn size.
fn shown_scale(svg: &str) -> Option<f64> {
    let (width, height) = drawn_size(svg)?;
    Some((CHAT_CANVAS.0 / width).min(CHAT_CANVAS.1 / height).min(1.0))
}

/// A drawn diagram.
#[derive(Clone, Debug)]
pub struct Diagram {
    /// The SVG document.
    pub svg: String,
    /// The diagram's type as merman names it on the SVG (`flowchart`, `sequence`, `er`, ...).
    pub kind: String,
    /// The title the caller gave, trimmed; none when it gave none.
    pub title: Option<String>,
    pub appearance: Appearance,
    /// The layout that drew it (a layout the Mermaid names itself wins over it); none when the diagram's type takes only
    /// its own, as a mindmap's tree.
    pub layout: Option<Layout>,
    /// A key of the Mermaid, the appearance, the layout and the orientation: the same diagram drawn twice has the same
    /// key, a different one another. It names the SVG's ids and its saved file.
    pub key: String,
    /// The direction the Mermaid named and the one it was drawn in, when it was drawn the other way round to fit the
    /// chat ([`Orientation::Fit`]).
    pub turned: Option<(Direction, Direction)>,
    /// Whether the Mermaid sets colours of its own (`classDef`, `style`, `fill:`), which can hide text on the theme.
    pub sets_colours: bool,
}

/// Why a diagram was not drawn, worded for the model that wrote the Mermaid, so it can fix it and call again.
#[derive(Clone, Debug, PartialEq, Eq)]
pub enum DiagramError {
    /// The Mermaid is empty.
    Empty,
    /// The Mermaid is longer than [`MAX_SOURCE_CHARS`].
    TooLong { chars: usize },
    /// No diagram type was found on the first line.
    NoDiagram,
    /// The Mermaid does not parse; `at` is its line, column and the line's text when merman points at one.
    Parse { message: String, at: Option<(usize, usize, String)> },
    /// The diagram is larger than the renderer's bounds.
    TooLarge { message: String },
    /// Drawing took longer than the deadline and was stopped.
    TimedOut,
    /// The renderer failed on a diagram it parsed, or this server could not set it up.
    Failed { message: String },
}

impl fmt::Display for DiagramError {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        match self {
            DiagramError::Empty => write!(f, "The mermaid argument is empty: pass the whole diagram, starting with its type."),
            DiagramError::TooLong { chars } => write!(
                f,
                "The Mermaid is {chars} characters, and a diagram takes at most {MAX_SOURCE_CHARS}. Split it into \
                 smaller diagrams and draw each with its own call."
            ),
            DiagramError::NoDiagram => write!(
                f,
                "No Mermaid diagram was found. The first line names the diagram's type: flowchart LR (or TD), \
                 sequenceDiagram, classDiagram, stateDiagram-v2, erDiagram, gantt, pie, mindmap, timeline, \
                 journey, gitGraph, C4Context, architecture-beta, block-beta, quadrantChart, xychart-beta, sankey-beta."
            ),
            DiagramError::Parse { message, at } => {
                write!(f, "The Mermaid did not parse. {message}.")?;
                if let Some((line, column, text)) = at {
                    write!(f, "\nAt line {line}, column {column}: {text}")?;
                }
                write!(f, "\nFix it and call render_diagram again with the whole diagram.")
            }
            DiagramError::TooLarge { message } => write!(
                f,
                "The diagram is larger than the renderer draws ({message}). Split it into smaller diagrams and draw \
                 each with its own call."
            ),
            DiagramError::TimedOut => write!(
                f,
                "Drawing the diagram took longer than {} seconds and was stopped. Draw fewer nodes, or split it into \
                 smaller diagrams.",
                RENDER_DEADLINE.as_secs()
            ),
            DiagramError::Failed { message } => write!(f, "The diagram could not be drawn: {message}"),
        }
    }
}

/// The two renderers, one per appearance, set up once: the theme document is read and checked the first time a
/// diagram is drawn, not at every call.
struct Renderers {
    /// One per appearance and layout, and one per appearance that sets none (each diagram type's own): merman takes the
    /// layout engine as a renderer's default, not per request.
    each: Vec<((Appearance, Option<Layout>), Renderer)>,
}

impl Renderers {
    fn build() -> Result<Self, String> {
        let document: ThemeDocument = serde_json::from_str(THEME_DOCUMENT)
            .map_err(|e| format!("the diagram theme (diagram_theme.json) is not a theme document: {e}"))?;
        let mut each = Vec::new();
        for appearance in [Appearance::Dark, Appearance::Light] {
            for layout in std::iter::once(None).chain(Layout::ALL.into_iter().map(Some)) {
                let theme = ThemeSelection::document(document.clone(), Some(appearance.theme()))
                    .map_err(|e| format!("the diagram theme's {} appearance: {e}", appearance.name()))?;
                let builder = Renderer::builder().with_native_theme(theme).with_svg_pipeline(SvgPipeline::resvg_safe());
                let builder = match layout {
                    Some(layout) => builder.with_default_layout(layout.backend()),
                    None => builder,
                };
                let renderer = builder.build().map_err(|e| {
                    format!("the {} diagram renderer laid out by {}: {e}", appearance.name(), layout_name(layout))
                })?;
                each.push(((appearance, layout), renderer));
            }
        }
        Ok(Renderers { each })
    }

    fn get(&self, appearance: Appearance, layout: Option<Layout>) -> Result<&Renderer, DiagramError> {
        self.each
            .iter()
            .find(|(of, _)| *of == (appearance, layout))
            .map(|(_, renderer)| renderer)
            .ok_or_else(|| DiagramError::Failed {
                message: format!("no {} renderer laid out by {} was set up", appearance.name(), layout_name(layout)),
            })
    }
}

/// A layout's name, or what draws a diagram when none is set.
fn layout_name(layout: Option<Layout>) -> &'static str {
    layout.map_or("its type's own layout", Layout::name)
}

/// Whether merman refused the layout asked for because the diagram's type, or a construct in it, does not take it.
fn layout_refused(error: &RenderError) -> bool {
    matches!(
        error,
        RenderError::Svg(
            merman_render::Error::UnsupportedLayoutBackend { .. } | merman_render::Error::UnsupportedLayoutConstruct { .. }
        )
    )
}

fn renderers() -> Result<&'static Renderers, DiagramError> {
    static RENDERERS: OnceLock<Result<Renderers, String>> = OnceLock::new();
    RENDERERS
        .get_or_init(Renderers::build)
        .as_ref()
        .map_err(|message| DiagramError::Failed { message: message.clone() })
}

/// Draws `source` as SVG in `appearance`, laid out by `layout` unless the Mermaid names a layout itself. A flowchart
/// that would be shown much smaller in a chat ([`CHAT_CANVAS`]) than the same flowchart turned the other way round is
/// drawn turned, unless `orientation` keeps it as written. It blocks while merman lays out and draws, so an async caller
/// runs it on a blocking thread.
pub fn render(
    source: &str,
    title: Option<&str>,
    appearance: Appearance,
    layout: Layout,
    orientation: Orientation,
) -> Result<Diagram, DiagramError> {
    if source.trim().is_empty() {
        return Err(DiagramError::Empty);
    }
    let chars = source.chars().count();
    if chars > MAX_SOURCE_CHARS {
        return Err(DiagramError::TooLong { chars });
    }
    let started = Instant::now();
    let key = key_of(source, appearance, layout, orientation);
    let (mut svg, mut laid_out_by) = draw(source, appearance, layout, &key, RENDER_DEADLINE)?;
    let mut was_turned = None;
    if orientation == Orientation::Fit {
        let shown = shown_scale(&svg).unwrap_or(1.0);
        // The turned drawing gets what is left of the one deadline, so a diagram never takes longer than it allows.
        let left = RENDER_DEADLINE.saturating_sub(started.elapsed());
        let worth_trying = shown * TURN_GAIN <= 1.0 && !left.is_zero();
        if let Some(turned) = worth_trying.then(|| turned(source)).flatten() {
            match draw(&turned.source, appearance, layout, &key, left) {
                Ok((other, other_layout)) if shown_scale(&other).is_some_and(|s| s >= shown * TURN_GAIN) => {
                    svg = other;
                    laid_out_by = other_layout;
                    was_turned = Some((turned.from, turned.to));
                }
                Ok(_) => {}
                Err(error) => tracing::warn!(
                    diagram = %key,
                    error = %error,
                    "the flowchart turned to fit the chat could not be drawn; it is drawn as its Mermaid names"
                ),
            }
        }
    }
    Ok(Diagram {
        kind: kind_of(&svg),
        svg,
        title: title.map(clean_title).filter(|t| !t.is_empty()),
        appearance,
        layout: laid_out_by,
        key,
        turned: was_turned,
        sets_colours: sets_colours(source),
    })
}

/// Draws `source` in `appearance` laid out by `layout`, within `deadline`, with ids named by `key`: the SVG, and the
/// layout that drew it. A type that does not take the layout asked for (a mindmap keeps its own tree) is drawn with
/// its own, and the layout is none.
fn draw(
    source: &str,
    appearance: Appearance,
    layout: Layout,
    key: &str,
    deadline: Duration,
) -> Result<(String, Option<Layout>), DiagramError> {
    let renderers = renderers()?;
    let draw_with = |renderer: &Renderer| {
        let mut request = renderer.default_svg_request();
        // Ids of their own, so two diagrams on one page never style each other's elements.
        request.options.diagram_id = Some(format!("diagram-{key}"));
        renderer
            .render_svg_with(source, request, OperationControl::new().with_deadline(deadline))
            .map(|output| output.svg().to_string())
    };
    let drawn = match draw_with(renderers.get(appearance, Some(layout))?) {
        Err(error) if layout_refused(&error) => draw_with(renderers.get(appearance, None)?).map(|svg| (svg, None)),
        drawn => drawn.map(|svg| (svg, Some(layout))),
    };
    drawn.map_err(|e| error_of(source, e))
}

/// The model's reading of a render error.
fn error_of(source: &str, error: RenderError) -> DiagramError {
    match error {
        RenderError::NoDiagram => DiagramError::NoDiagram,
        RenderError::Parse(diagnostic) => {
            let message = diagnostic.terminal_safe_message();
            match diagnostic.class() {
                TerminalDiagnosticClass::Cancelled => DiagramError::TimedOut,
                TerminalDiagnosticClass::ResourceLimit => DiagramError::TooLarge { message },
                TerminalDiagnosticClass::Parse => {
                    let at = diagnostic.terminal_diagnostic_details().span.map(|span| position(source, span.start));
                    DiagramError::Parse { message: message.trim_end_matches('.').to_string(), at }
                }
                _ => DiagramError::Failed { message },
            }
        }
        other => DiagramError::Failed { message: other.to_string() },
    }
}

/// The 1-based line and column of byte `offset` in `source`, and that line's text.
fn position(source: &str, offset: usize) -> (usize, usize, String) {
    let mut at = offset.min(source.len());
    while !source.is_char_boundary(at) {
        at -= 1;
    }
    let before = &source[..at];
    let line_start = before.rfind('\n').map_or(0, |i| i + 1);
    let line_end = source[at..].find('\n').map_or(source.len(), |i| at + i);
    let line = before.matches('\n').count() + 1;
    let column = source[line_start..at].chars().count() + 1;
    (line, column, source[line_start..line_end].trim_end_matches('\r').to_string())
}

/// The diagram's type, as merman writes it on the SVG's root (`aria-roledescription`), without a `-v2` suffix.
fn kind_of(svg: &str) -> String {
    let root = svg.find('>').map_or(svg, |end| &svg[..end]);
    root.split("aria-roledescription=\"")
        .nth(1)
        .and_then(|rest| rest.split('"').next())
        .map(|kind| kind.trim_end_matches("-v2").to_string())
        .filter(|kind| !kind.is_empty())
        .unwrap_or_else(|| "diagram".to_string())
}

/// Whether the Mermaid colours elements itself, which on the theme's canvas can leave text unreadable.
fn sets_colours(source: &str) -> bool {
    source.lines().map(str::trim_start).any(|line| {
        line.starts_with("classDef ") || line.starts_with("style ") || line.starts_with("linkStyle ") || line.contains("fill:")
    })
}

/// A title on one line, at most [`MAX_TITLE_CHARS`] characters, cut at a word when longer.
fn clean_title(title: &str) -> String {
    let one_line = title.split_whitespace().collect::<Vec<_>>().join(" ");
    if one_line.chars().count() <= MAX_TITLE_CHARS {
        return one_line;
    }
    let cut: String = one_line.chars().take(MAX_TITLE_CHARS).collect();
    match cut.rfind(' ') {
        Some(space) if space > MAX_TITLE_CHARS / 2 => cut[..space].to_string(),
        _ => cut,
    }
}

/// A stable key of `source` drawn with these settings: 64-bit FNV-1a, as 16 hex digits.
fn key_of(source: &str, appearance: Appearance, layout: Layout, orientation: Orientation) -> String {
    let mut hash: u64 = 0xcbf2_9ce4_8422_2325;
    let settings = format!("{}\n{}\n{}\n", appearance.name(), layout.name(), orientation.name());
    for byte in settings.bytes().chain(source.bytes()) {
        hash ^= u64::from(byte);
        hash = hash.wrapping_mul(0x0000_0100_0000_01b3);
    }
    format!("{hash:016x}")
}

/// How a diagram a session draws reaches the person. A session it would reach no way is not offered the tool.
#[derive(Clone, Debug, PartialEq, Eq)]
pub struct Reach {
    /// The GUI chat conversation the session answers in: the drawing is stored there through the control plane and the
    /// answer places it with a `diagram` block. The model's provider runs the tool, so its own MCP Apps support says
    /// nothing about what the person sees, and a session on the assistant surface reaches the person this way or not
    /// at all.
    pub chat: Option<String>,
    /// The client shows MCP Apps views, and the view gets the SVG.
    pub view: bool,
    /// The server runs on the person's machine (stdio) and saves the SVG as a file.
    pub file: bool,
}

impl Reach {
    /// Decides the reach of a session: over stdio (`http` false) a file, and the view when the client shows views;
    /// over HTTP on the assistant surface the chat conversation its address names, if any; over HTTP elsewhere the view
    /// when the client shows views.
    pub fn of(http: bool, assistant_surface: bool, conversation: Option<String>, shows_views: bool) -> Option<Reach> {
        let reach = match (http, assistant_surface) {
            (false, _) => Reach { chat: None, view: shows_views, file: true },
            (true, true) => Reach { chat: conversation, view: false, file: false },
            (true, false) => Reach { chat: None, view: shows_views, file: false },
        };
        (reach.chat.is_some() || reach.view || reach.file).then_some(reach)
    }
}

/// `value` as a chat conversation id, when it is one: a GUID in its 36-character form, as the control plane names it.
/// Anything else names no conversation, so it never reaches a control-plane path.
pub fn conversation_id(value: &str) -> Option<String> {
    let groups: Vec<&str> = value.split('-').collect();
    let shaped = value.len() == 36
        && groups.iter().map(|g| g.len()).eq([8, 4, 4, 4, 12])
        && groups.iter().all(|g| g.chars().all(|c| c.is_ascii_hexdigit()));
    shaped.then(|| value.to_ascii_lowercase())
}

/// What render_diagram stores in a chat conversation (`SaveChatDiagramRequest` in the control plane).
pub fn chat_body(diagram: &Diagram) -> Value {
    json!({ "svg": diagram.svg, "title": diagram.title, "kind": diagram.kind })
}

/// The tool's answer when the drawing was stored in the chat conversation as `diagram_id`: the block the answer places
/// it with, which the chat draws. The model is never handed the SVG.
pub fn chat_answer(diagram: &Diagram, diagram_id: &str) -> CallToolResult {
    let what = match &diagram.title {
        Some(title) => format!("the {} \"{title}\"", diagram.kind),
        None => format!("the {}", diagram.kind),
    };
    let colours = if diagram.sets_colours {
        "\nThe Mermaid sets colours of its own (classDef, style or fill), which can hide text on the theme: next time \
         leave colour out and let the theme colour the diagram."
    } else {
        ""
    };
    CallToolResult::success(vec![ContentBlock::text(format!(
        "Drew {what}. The chat shows the picture where your answer has this block, on lines of its own, exactly as \
         written here:\n```diagram\n{diagram_id}\n```\nPut it after the sentence that introduces the diagram. Do not \
         repeat the Mermaid or describe the picture unless asked.{}{colours}",
        turned_note(diagram)
    ))])
}

/// What the model is told when its flowchart was drawn the other way round: the way it runs now, so the answer does
/// not describe it the other way, and how to keep the direction the person asked for.
fn turned_note(diagram: &Diagram) -> String {
    match diagram.turned {
        Some((from, to)) => format!(
            " It is drawn {}, not {} as the Mermaid says, because that shows it larger in the chat's width; if the \
             person asked for {}, call render_diagram again with keep_direction true.",
            to.words(),
            from.words(),
            from.words()
        ),
        None => String::new(),
    }
}

/// Whether a client with `capabilities` shows MCP Apps views: it declares the extension, with this view's MIME type
/// among the ones it names (an extension declared with no MIME types takes the extension's own, which this is).
pub fn shows_views(capabilities: Option<&ClientCapabilities>) -> bool {
    let Some(settings) = capabilities.and_then(|c| c.extensions.as_ref()).and_then(|e| e.get(UI_EXTENSION)) else {
        return false;
    };
    match settings.get("mimeTypes") {
        None => true,
        Some(types) => types
            .as_array()
            .is_some_and(|types| types.iter().any(|t| t.as_str() == Some(VIEW_MIME_TYPE))),
    }
}

/// The tool's `_meta`: the view a client that shows views draws its result in.
pub fn tool_meta() -> MetaObject {
    let mut meta = MetaObject::new();
    meta.0.insert("ui".into(), json!({ "resourceUri": VIEW_URI }));
    meta
}

/// The view, as `resources/list` names it.
pub fn view_resource() -> Resource {
    Resource::new(VIEW_URI, "diagram")
        .with_title("Diagram")
        .with_description("Shows a diagram render_diagram drew, in the chat.")
        .with_mime_type(VIEW_MIME_TYPE)
}

/// The view's page, as `resources/read` answers it. It loads nothing from anywhere, so it asks for no domains, and the
/// diagram paints its own canvas, so it asks for no border.
pub fn read_view() -> ReadResourceResult {
    let mut meta = MetaObject::new();
    meta.0.insert("ui".into(), json!({ "prefersBorder": false }));
    ReadResourceResult::new(vec![ResourceContents::TextResourceContents {
        uri: VIEW_URI.to_string(),
        mime_type: Some(VIEW_MIME_TYPE.to_string()),
        text: VIEW_HTML.to_string(),
        meta: Some(meta),
    }])
}

/// The tool's answer for a drawn `diagram`. `shown` is whether the client shows views: only then does the SVG ride in
/// `structuredContent`, which such a client keeps out of the model's context (another client could hand it to the
/// model as text). `saved` is where a stdio server saved it, or why it could not.
pub fn answer(diagram: &Diagram, shown: bool, saved: Option<Result<&Path, String>>) -> CallToolResult {
    let what = match &diagram.title {
        Some(title) => format!("the {} \"{title}\"", diagram.kind),
        None => format!("the {}", diagram.kind),
    };
    let colours = if diagram.sets_colours {
        " The Mermaid sets colours of its own (classDef, style or fill), which can hide text on the theme: next time \
         leave colour out and let the theme colour the diagram."
    } else {
        ""
    };
    const QUIET: &str = "Do not repeat the Mermaid or describe the picture unless asked; refer to it in a sentence.";
    let (text, failed) = match (shown, &saved) {
        (true, Some(Ok(path))) => (
            format!("Drew {what}. The person sees it in the chat, and it is saved as {}. {QUIET}", path.display()),
            false,
        ),
        (true, Some(Err(why))) => {
            (format!("Drew {what}. The person sees it in the chat; it could not be saved as a file ({why}). {QUIET}"), false)
        }
        (true, None) => (format!("Drew {what}. The person sees it in the chat. {QUIET}"), false),
        (false, Some(Ok(path))) => (
            format!(
                "Drew {what} and saved it as {}. This client shows no diagrams in the chat, so give the person that \
                 path to open (any browser shows an SVG). Do not paste the Mermaid in its place.",
                path.display()
            ),
            false,
        ),
        (false, Some(Err(why))) => (
            format!("Drew {what}, but this client shows no diagrams in the chat and the file could not be saved: {why}"),
            true,
        ),
        (false, None) => (
            format!("Drew {what}, but this client shows no diagrams in the chat and this server saves no files for it."),
            true,
        ),
    };
    let mut result = if failed {
        CallToolResult::error(vec![ContentBlock::text(text)])
    } else {
        CallToolResult::success(vec![ContentBlock::text(format!("{text}{}{colours}", turned_note(diagram)))])
    };
    if shown && !failed {
        let mut content = json!({
            "svg": diagram.svg,
            "kind": diagram.kind,
            "appearance": diagram.appearance.name(),
            "layout": layout_name(diagram.layout),
        });
        if let Some(title) = &diagram.title {
            content["title"] = Value::String(title.clone());
        }
        if let Some(Ok(path)) = saved {
            content["file"] = Value::String(path.display().to_string());
        }
        result.structured_content = Some(content);
    }
    result
}

/// The folder a stdio server saves its diagrams in, holding the newest [`KEPT_FILES`].
#[derive(Clone, Debug)]
pub struct DiagramFiles {
    folder: PathBuf,
}

impl DiagramFiles {
    pub fn new(folder: PathBuf) -> Self {
        DiagramFiles { folder }
    }

    pub fn folder(&self) -> &Path {
        &self.folder
    }

    /// Saves `diagram` as `<title or kind>-<key>.svg` and removes the oldest files past [`KEPT_FILES`]. The same
    /// diagram saved twice is one file. A file that cannot be removed is left and logged: the diagram is saved either way.
    pub fn save(&self, diagram: &Diagram) -> std::io::Result<PathBuf> {
        std::fs::create_dir_all(&self.folder)?;
        let stem = slug(diagram.title.as_deref().unwrap_or(&diagram.kind));
        let path = self.folder.join(format!("{stem}-{}.svg", diagram.key));
        std::fs::write(&path, &diagram.svg)?;
        self.prune(&path);
        Ok(path)
    }

    fn prune(&self, just_saved: &Path) {
        let entries = match std::fs::read_dir(&self.folder) {
            Ok(entries) => entries,
            Err(e) => {
                tracing::warn!(folder = %self.folder.display(), error = %e, "could not list the saved diagrams to prune them");
                return;
            }
        };
        let mut files: Vec<(std::time::SystemTime, PathBuf)> = entries
            .filter_map(Result::ok)
            .map(|entry| entry.path())
            .filter(|path| path.extension().is_some_and(|ext| ext == "svg") && path != just_saved)
            .filter_map(|path| Some((std::fs::metadata(&path).and_then(|m| m.modified()).ok()?, path)))
            .collect();
        // The one just saved is the newest and stays; of the others, the newest KEPT_FILES - 1 stay.
        files.sort_by_key(|(modified, _)| std::cmp::Reverse(*modified));
        for (_, path) in files.into_iter().skip(KEPT_FILES.saturating_sub(1)) {
            if let Err(e) = std::fs::remove_file(&path) {
                tracing::warn!(file = %path.display(), error = %e, "could not remove an old saved diagram");
            }
        }
    }
}

/// A file-name stem: lowercase letters and digits joined by single hyphens, at most 48 characters.
fn slug(text: &str) -> String {
    let mut slug = String::new();
    for c in text.chars().flat_map(char::to_lowercase) {
        if c.is_ascii_alphanumeric() {
            slug.push(c);
        } else if !slug.is_empty() && !slug.ends_with('-') {
            slug.push('-');
        }
        if slug.len() >= 48 {
            break;
        }
    }
    let slug = slug.trim_end_matches('-').to_string();
    if slug.is_empty() {
        "diagram".to_string()
    } else {
        slug
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    const FLOW: &str = "flowchart LR\n  src[Source files] --> pre[Pre flow]\n  pre --> out[(Warehouse)]\n";

    fn temp_folder(name: &str) -> PathBuf {
        let folder = std::env::temp_dir().join(format!("sqlflow-mcp-diagram-{name}-{}", std::process::id()));
        let _ = std::fs::remove_dir_all(&folder);
        folder
    }

    #[test]
    fn a_flowchart_is_drawn_as_portable_svg_in_the_dark_palette_by_default() {
        let diagram = render(FLOW, Some("  Where the  files go "), Appearance::default(), Layout::default(), Orientation::Fit).expect("drawn");
        assert!(diagram.svg.starts_with("<svg"), "{}", &diagram.svg[..80]);
        assert!(!diagram.svg.contains("<foreignObject"), "portable SVG carries no HTML");
        assert!(!diagram.svg.contains("<script"), "portable SVG carries no script");
        assert!(diagram.svg.contains("#111A28"), "the dark canvas is painted in");
        assert!(diagram.svg.contains(&format!("id=\"diagram-{}\"", diagram.key)), "the SVG's ids are its own");
        assert!(diagram.svg.contains("Pre flow") && diagram.svg.contains("Warehouse"));
        assert_eq!(diagram.kind, "flowchart");
        assert_eq!(diagram.title.as_deref(), Some("Where the files go"));
        assert!(!diagram.sets_colours);
    }

    #[test]
    fn light_is_drawn_on_the_light_canvas_under_a_key_of_its_own() {
        let dark = render(FLOW, None, Appearance::Dark, Layout::default(), Orientation::Fit).expect("dark");
        let light = render(FLOW, None, Appearance::Light, Layout::default(), Orientation::Fit).expect("light");
        assert!(light.svg.contains("#F6F8FB") && !light.svg.contains("#111A28"));
        assert_ne!(dark.key, light.key);
        assert_eq!(dark.key, render(FLOW, None, Appearance::Dark, Layout::default(), Orientation::Fit).expect("again").key, "the same diagram, the same key");
    }

    #[test]
    fn a_theme_directive_in_the_mermaid_does_not_override_the_palette() {
        let source = "%%{init: {\"theme\": \"forest\"}}%%\nflowchart LR\n  A --> B\n";
        let diagram = render(source, None, Appearance::Dark, Layout::default(), Orientation::Fit).expect("drawn");
        assert!(diagram.svg.contains("#111A28"), "the dark canvas, whatever theme the Mermaid names");
    }

    /// A grouped flowchart with fan-in and a back edge, where the layouts differ most.
    const GROUPED: &str = "flowchart LR\n  subgraph Sources\n    a[Orders CSV]\n    b[Customers API]\n  end\n  \
subgraph Flows\n    p[pre] --> i[ing] --> o[report]\n  end\n  a --> p\n  b --> p\n  o --> l[(Warehouse)]\n  l -. trace .-> a\n";

    #[test]
    fn each_layout_draws_the_diagram_its_own_way_shoal_by_default() {
        assert_eq!(Layout::default(), Layout::Shoal);
        let drawn: Vec<(Layout, Diagram)> = Layout::ALL
            .iter()
            .map(|layout| {
                (*layout, render(GROUPED, None, Appearance::Dark, *layout, Orientation::Fit).unwrap_or_else(|e| panic!("{}: {e}", layout.name())))
            })
            .collect();
        for (i, (layout, a)) in drawn.iter().enumerate() {
            assert_eq!(a.layout, Some(*layout), "a flowchart takes every layout");
            assert!(a.svg.starts_with("<svg") && !a.svg.contains("<foreignObject"), "{}", layout.name());
            for (other, b) in &drawn[i + 1..] {
                assert_ne!(a.svg, b.svg, "{} and {} draw it alike", layout.name(), other.name());
                assert_ne!(a.key, b.key, "{} and {} share a key, so a saved file", layout.name(), other.name());
            }
        }
    }

    #[test]
    fn a_type_that_does_not_take_the_layout_is_drawn_with_its_own() {
        let mindmap = "mindmap\n  root((Estate))\n    Flows\n    Runs\n";
        for layout in Layout::ALL {
            let drawn = render(mindmap, None, Appearance::Dark, layout, Orientation::Fit).unwrap_or_else(|e| panic!("{}: {e}", layout.name()));
            assert_eq!(drawn.kind, "mindmap");
            if drawn.layout.is_none() {
                let answered = answer(&drawn, true, None);
                assert_eq!(answered.structured_content.expect("content")["layout"], json!("its type's own layout"));
            }
        }
        let shoal = render(mindmap, None, Appearance::Dark, Layout::Shoal, Orientation::Fit).expect("drawn");
        assert_eq!(shoal.layout, None, "a mindmap keeps its own tree");
    }

    #[test]
    fn a_layout_the_mermaid_names_itself_wins() {
        let named = format!("---\nconfig:\n  layout: elk\n---\n{GROUPED}");
        let by_frontmatter = render(&named, None, Appearance::Dark, Layout::Shoal, Orientation::Fit).expect("drawn");
        let by_argument = render(&named, None, Appearance::Dark, Layout::Elk, Orientation::Fit).expect("drawn");
        let strip_ids = |svg: &str, key: &str| svg.replace(&format!("diagram-{key}"), "diagram");
        assert_eq!(
            strip_ids(&by_frontmatter.svg, &by_frontmatter.key),
            strip_ids(&by_argument.svg, &by_argument.key),
            "a diagram that names elk is laid out by elk whatever the argument"
        );
    }

    #[test]
    fn every_common_family_draws() {
        for source in [
            "sequenceDiagram\n  A->>B: ask\n  B-->>A: answer\n",
            "classDiagram\n  Flow <|-- IngFlow\n",
            "stateDiagram-v2\n  [*] --> Planned\n  Planned --> Done\n",
            "erDiagram\n  WELL ||--o{ WELLBORE : has\n",
            "gantt\n  dateFormat YYYY-MM-DD\n  section Load\n  Land :a1, 2026-01-01, 2d\n",
            "pie title States\n  \"Done\" : 8\n  \"Failed\" : 2\n",
            "mindmap\n  root((Estate))\n    Flows\n    Runs\n",
            "architecture-beta\n  service db(database)[Catalog]\n  service api(server)[API]\n  db:L -- R:api\n",
        ] {
            let diagram = render(source, None, Appearance::Dark, Layout::default(), Orientation::Fit).unwrap_or_else(|e| panic!("{source}\n{e}"));
            assert!(diagram.svg.starts_with("<svg") && !diagram.svg.contains("<foreignObject"), "{source}");
        }
    }

    #[test]
    fn a_parse_error_names_its_line_and_column() {
        let error = render("flowchart LR\n  A[Start --> B\n", None, Appearance::Dark, Layout::default(), Orientation::Fit).expect_err("unterminated");
        let DiagramError::Parse { message, at } = &error else { panic!("{error:?}") };
        assert!(message.contains("Unterminated node label"), "{message}");
        assert_eq!(at, &Some((2, 4, "  A[Start --> B".to_string())));
        let text = error.to_string();
        assert!(text.contains("At line 2, column 4:") && text.contains("call render_diagram again"), "{text}");
    }

    #[test]
    fn what_is_not_a_diagram_is_refused_with_what_would_be() {
        assert_eq!(render("  \n", None, Appearance::Dark, Layout::default(), Orientation::Fit).unwrap_err(), DiagramError::Empty);
        let unknown = render("flowchar LR\n  A --> B\n", None, Appearance::Dark, Layout::default(), Orientation::Fit).unwrap_err();
        assert_eq!(unknown, DiagramError::NoDiagram);
        assert!(unknown.to_string().contains("sequenceDiagram"));
        let long = format!("flowchart LR\n{}", "  A --> B\n".repeat(MAX_SOURCE_CHARS / 10 + 1));
        assert!(matches!(render(&long, None, Appearance::Dark, Layout::default(), Orientation::Fit), Err(DiagramError::TooLong { .. })));
    }

    #[test]
    fn a_position_counts_characters_and_stays_on_char_boundaries() {
        let source = "flowchart LR\n  å[Ünïcode --> B\nnext";
        let offset = source.find("-->").expect("arrow");
        assert_eq!(position(source, offset), (2, 13, "  å[Ünïcode --> B".to_string()));
        assert_eq!(position(source, source.len() + 10).0, 3, "an offset past the end is the last line");
        assert_eq!(position("é", 1), (1, 1, "é".to_string()), "an offset inside a character moves back to its start");
    }

    #[test]
    fn colours_written_in_the_mermaid_are_noticed() {
        assert!(sets_colours("flowchart LR\n  A --> B\n  classDef hot fill:#f00\n"));
        assert!(sets_colours("flowchart LR\n  A --> B\n  style A stroke:#333\n"));
        assert!(!sets_colours(FLOW));
        let diagram = render("flowchart LR\n  A --> B\n  style A fill:#e8f1fb\n", None, Appearance::Dark, Layout::default(), Orientation::Fit).expect("drawn");
        let answered = answer(&diagram, true, None);
        assert!(text_of(&answered).contains("leave colour out"), "{}", text_of(&answered));
    }

    #[test]
    fn titles_are_one_line_and_bounded() {
        assert_eq!(clean_title(" a\n b\tc "), "a b c");
        let long = "word ".repeat(40);
        let cut = clean_title(&long);
        assert!(cut.chars().count() <= MAX_TITLE_CHARS && !cut.ends_with(' '), "{cut:?}");
    }

    fn text_of(result: &CallToolResult) -> String {
        result.content[0].as_text().map(|t| t.text.clone()).unwrap_or_default()
    }

    #[test]
    fn a_client_that_shows_views_gets_the_svg_and_the_model_only_what_was_drawn() {
        let diagram = render(FLOW, Some("Delivery path"), Appearance::Dark, Layout::default(), Orientation::Fit).expect("drawn");
        let shown = answer(&diagram, true, Some(Ok(Path::new("/tmp/delivery-path.svg"))));
        assert_ne!(shown.is_error, Some(true));
        let content = shown.structured_content.as_ref().expect("the view's content");
        assert_eq!(content["svg"].as_str(), Some(diagram.svg.as_str()));
        assert_eq!(content["title"], json!("Delivery path"));
        assert_eq!(content["appearance"], json!("dark"));
        let text = text_of(&shown);
        assert!(text.starts_with("Drew the flowchart \"Delivery path\". The person sees it"), "{text}");
        assert!(!text.contains("<svg"), "the model is not handed the SVG");

        let saved_only = answer(&diagram, false, Some(Ok(Path::new("/tmp/delivery-path.svg"))));
        assert!(saved_only.structured_content.is_none(), "a client without views never gets the SVG as content");
        assert!(text_of(&saved_only).contains("give the person that path"));

        let nowhere = answer(&diagram, false, None);
        assert_eq!(nowhere.is_error, Some(true));
        assert!(nowhere.structured_content.is_none());
    }

    #[test]
    fn a_client_shows_views_when_it_declares_the_apps_extension_with_this_views_type() {
        let declared = |settings: Value| -> ClientCapabilities {
            serde_json::from_value(json!({ "extensions": { UI_EXTENSION: settings } })).expect("capabilities")
        };
        assert!(shows_views(Some(&declared(json!({ "mimeTypes": [VIEW_MIME_TYPE] })))));
        assert!(shows_views(Some(&declared(json!({})))));
        assert!(!shows_views(Some(&declared(json!({ "mimeTypes": ["text/uri-list"] })))));
        assert!(!shows_views(Some(&ClientCapabilities::default())));
        assert!(!shows_views(None));
    }

    #[test]
    fn the_view_is_a_self_contained_mcp_apps_page() {
        let read = read_view();
        let ResourceContents::TextResourceContents { uri, mime_type, text, meta } = &read.contents[0] else {
            panic!("the view is text")
        };
        assert_eq!(uri, VIEW_URI);
        assert_eq!(mime_type.as_deref(), Some(VIEW_MIME_TYPE));
        assert!(text.starts_with("<!DOCTYPE html>"));
        for handshake in ["ui/initialize", "ui/notifications/initialized", "ui/notifications/tool-result", "ui/notifications/size-changed"] {
            assert!(text.contains(handshake), "the view speaks {handshake}");
        }
        assert!(!text.contains("http://") && !text.contains("https://"), "the view loads nothing from anywhere");
        assert_eq!(meta.as_ref().map(|m| m.0["ui"]["prefersBorder"].clone()), Some(json!(false)));
        assert_eq!(tool_meta().0["ui"]["resourceUri"], json!(VIEW_URI));
        assert!(VIEW_URI.starts_with("ui://"));
    }

    #[test]
    fn saved_diagrams_are_named_by_title_and_key_and_bounded() {
        let folder = temp_folder("save");
        let files = DiagramFiles::new(folder.clone());
        let diagram = render(FLOW, Some("Where the files go!"), Appearance::Dark, Layout::default(), Orientation::Fit).expect("drawn");
        let path = files.save(&diagram).expect("saved");
        assert_eq!(path.file_name().and_then(|n| n.to_str()), Some(format!("where-the-files-go-{}.svg", diagram.key).as_str()));
        assert_eq!(std::fs::read_to_string(&path).expect("read back"), diagram.svg);
        assert_eq!(files.save(&diagram).expect("again"), path, "the same diagram is one file");

        for i in 0..KEPT_FILES + 5 {
            let mut other = diagram.clone();
            other.key = format!("{i:016x}");
            files.save(&other).expect("saved");
        }
        let count = std::fs::read_dir(&folder).expect("listed").count();
        assert_eq!(count, KEPT_FILES, "the folder keeps the newest {KEPT_FILES}");
        let _ = std::fs::remove_dir_all(&folder);
    }

    #[test]
    fn a_drawing_reaches_the_person_by_the_chat_a_view_or_a_file_and_otherwise_is_not_offered() {
        let conversation = Some("3f1c1b0e-8a53-4c1e-9d5e-6f0b7a2c9e41".to_string());
        // Over stdio: always the file, and the view when the client shows views.
        assert_eq!(Reach::of(false, false, None, false), Some(Reach { chat: None, view: false, file: true }));
        assert_eq!(Reach::of(false, false, None, true), Some(Reach { chat: None, view: true, file: true }));
        // On the assistant surface the provider's views are not the person's: only the chat conversation counts.
        assert_eq!(
            Reach::of(true, true, conversation.clone(), true),
            Some(Reach { chat: conversation.clone(), view: false, file: false })
        );
        assert_eq!(Reach::of(true, true, None, true), None, "the Slack bot's sessions name no conversation");
        // Over HTTP elsewhere, the view or nothing.
        assert_eq!(Reach::of(true, false, None, true), Some(Reach { chat: None, view: true, file: false }));
        assert_eq!(Reach::of(true, false, conversation, false), None);
    }

    #[test]
    fn only_a_guid_names_a_chat_conversation() {
        assert_eq!(
            conversation_id("3F1C1B0E-8A53-4C1E-9D5E-6F0B7A2C9E41").as_deref(),
            Some("3f1c1b0e-8a53-4c1e-9d5e-6f0b7a2c9e41")
        );
        for not_one in ["", "3f1c1b0e8a534c1e9d5e6f0b7a2c9e41", "../../runs", "3f1c1b0e-8a53-4c1e-9d5e-6f0b7a2c9e4g", "3f1c1b0e-8a53-4c1e-9d5e6-f0b7a2c9e41"] {
            assert_eq!(conversation_id(not_one), None, "{not_one}");
        }
    }

    #[test]
    fn a_drawing_stored_for_the_chat_is_answered_with_the_block_that_places_it() {
        let diagram = render(FLOW, Some("Delivery path"), Appearance::Dark, Layout::default(), Orientation::Fit).expect("drawn");
        let body = chat_body(&diagram);
        assert_eq!((body["kind"].clone(), body["title"].clone()), (json!("flowchart"), json!("Delivery path")));
        assert_eq!(body["svg"].as_str(), Some(diagram.svg.as_str()));

        let answered = chat_answer(&diagram, "7d2e0c55-1a1b-4c0e-8f43-2b5d6c7e8f90");
        assert_ne!(answered.is_error, Some(true));
        assert!(answered.structured_content.is_none());
        let text = text_of(&answered);
        assert!(text.contains("\n```diagram\n7d2e0c55-1a1b-4c0e-8f43-2b5d6c7e8f90\n```\n"), "{text}");
        assert!(!text.contains("<svg"), "{text}");
    }

    #[test]
    fn slugs_are_plain() {
        assert_eq!(slug("Wells: delivery (v2)"), "wells-delivery-v2");
        assert_eq!(slug("--"), "diagram");
        assert!(slug(&"x".repeat(200)).len() <= 48);
    }

    /// A pipeline of eight steps, as a model writes one: left to right, far wider than a chat column.
    const PIPELINE: &str = "flowchart LR\n  a[Landing zone] --> b[Pre flow] --> c[Staging table] --> d[ing flow]\n  \
d --> e[Keyed rows] --> f[Mapping] --> g[Delivery flow] --> h[(Warehouse)]\n";

    #[test]
    fn a_flowchart_turned_across_names_the_other_direction_everywhere_and_keeps_the_rest() {
        let turned_to = |source: &str| turned(source).map(|t| (t.source, t.from, t.to));
        assert_eq!(
            turned_to("flowchart LR\n  A --> B\n"),
            Some(("flowchart TD\n  A --> B\n".to_string(), Direction::LeftToRight, Direction::TopDown))
        );
        assert_eq!(turned_to("graph TB;A-->B").map(|t| t.0), Some("graph LR;A-->B".to_string()));
        assert_eq!(turned_to("flowchart RL\r\n  A --> B\r\n").map(|t| t.0), Some("flowchart BT\r\n  A --> B\r\n".to_string()));
        assert_eq!(turned_to("flowchart >\n  A --> B\n").map(|t| t.0), Some("flowchart TD\n  A --> B\n".to_string()));
        // A first line that names no direction is top down, as Mermaid reads it.
        assert_eq!(
            turned_to("flowchart\n  A --> B\n"),
            Some(("flowchart LR\n  A --> B\n".to_string(), Direction::TopDown, Direction::LeftToRight))
        );
        // Frontmatter, comments and directives before the first line are kept as they are.
        let framed = "---\ntitle: LR\nconfig:\n  layout: elk\n---\n%% LR on purpose\n%%{init: {}}%%\nflowchart LR\n  A --> B\n";
        assert_eq!(
            turned_to(framed).map(|t| t.0),
            Some("---\ntitle: LR\nconfig:\n  layout: elk\n---\n%% LR on purpose\n%%{init: {}}%%\nflowchart TD\n  A --> B\n".to_string())
        );
        // A subgraph drawn across its flowchart stays across it; a label that says direction is left alone.
        let grouped = "flowchart LR\n  subgraph S\n    direction TB\n    a --> b\n  end\n  subgraph T\n    direction LR;\n  end\n  \
c[direction TB] --> S\n";
        assert_eq!(
            turned_to(grouped).map(|t| t.0),
            Some("flowchart TD\n  subgraph S\n    direction LR\n    a --> b\n  end\n  subgraph T\n    direction TD;\n  end\n  \
c[direction TB] --> S\n".to_string())
        );
        for not_one in ["sequenceDiagram\n  A->>B: hi\n", "stateDiagram-v2\n  direction LR\n", "graphs LR\n", "flowchart XY\n  A\n", "---\nunclosed\n"] {
            assert_eq!(turned_to(not_one), None, "{not_one}");
        }
    }

    #[test]
    fn a_flowchart_far_wider_than_the_chat_is_drawn_the_other_way_round_and_the_model_is_told() {
        let as_written = render(PIPELINE, None, Appearance::Dark, Layout::default(), Orientation::AsWritten).expect("drawn");
        let fitted = render(PIPELINE, None, Appearance::Dark, Layout::default(), Orientation::Fit).expect("drawn");
        let (wide, _) = drawn_size(&as_written.svg).expect("sized");
        assert!(wide > CHAT_CANVAS.0 * TURN_GAIN, "the pipeline as written is far wider than a chat: {wide}");
        assert_eq!(as_written.turned, None);
        assert_eq!(fitted.turned, Some((Direction::LeftToRight, Direction::TopDown)));
        let (shown_as_written, shown_fitted) = (shown_scale(&as_written.svg).expect("as written"), shown_scale(&fitted.svg).expect("fitted"));
        assert!(shown_fitted >= shown_as_written * TURN_GAIN, "{shown_fitted} against {shown_as_written}");
        assert_ne!(as_written.key, fitted.key, "a drawing kept as written is a file of its own");
        assert!(fitted.svg.contains("Keyed rows") && fitted.svg.contains("Warehouse"));

        let told = text_of(&answer(&fitted, true, None));
        assert!(told.contains("It is drawn top down, not left to right as the Mermaid says"), "{told}");
        assert!(told.contains("keep_direction true"), "{told}");
        assert!(text_of(&chat_answer(&fitted, "7d2e0c55-1a1b-4c0e-8f43-2b5d6c7e8f90")).contains("It is drawn top down"));
        assert!(!text_of(&answer(&as_written, true, None)).contains("It is drawn"), "a drawing as written says nothing of it");
    }

    #[test]
    fn a_drawing_that_fits_the_chat_keeps_its_direction() {
        let short = render(FLOW, None, Appearance::Dark, Layout::default(), Orientation::Fit).expect("drawn");
        assert_eq!(short.turned, None, "three steps left to right fit a chat column");
        assert_eq!(shown_scale(&short.svg), Some(1.0));
        let sequence = render("sequenceDiagram\n  A->>B: ask\n  B-->>A: answer\n", None, Appearance::Dark, Layout::default(), Orientation::Fit)
            .expect("drawn");
        assert_eq!(sequence.turned, None, "only a flowchart is turned");
    }

    #[test]
    fn a_drawing_is_sized_by_its_root_view_box() {
        assert_eq!(drawn_size(r#"<svg id="d" viewBox="-24 -21 588 838.5" width="100%"><g/></svg>"#), Some((588.0, 838.5)));
        assert_eq!(drawn_size(r#"<svg viewBox="0,0,400,300">"#), Some((400.0, 300.0)));
        assert_eq!(drawn_size(r#"<svg width="100%"><svg viewBox="0 0 10 10"/></svg>"#), None);
        assert_eq!(drawn_size(r#"<svg viewBox="0 0 0 10">"#), None);
        assert_eq!(drawn_size("not markup"), None);
        assert_eq!(shown_scale(r#"<svg viewBox="0 0 1440 100">"#), Some(0.5));
        assert_eq!(shown_scale(r#"<svg viewBox="0 0 100 1440">"#), Some(0.5));
        assert_eq!(shown_scale(r#"<svg viewBox="0 0 300 200">"#), Some(1.0), "never past its drawn size");
    }
}
