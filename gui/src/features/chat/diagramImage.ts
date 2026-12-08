// What a stored diagram needs to be shown as an image in the chat: an id worth asking for, the image source, the size
// it was drawn at, the colour of its canvas, and the name it is saved under. Kept apart from the component so the unit
// suite can run it.

/** A diagram's id as the answer's `diagram` block names it: a GUID. */
export const DIAGRAM_ID = /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i;

/** The size a diagram was drawn at, in CSS pixels. */
export interface DrawnSize {
  width: number;
  height: number;
}

/** The SVG as an image source. Drawn as an image, nothing in the markup runs. */
export function diagramImageSource(svg: string): string {
  return `data:image/svg+xml;charset=utf-8,${encodeURIComponent(svg)}`;
}

/** The root element of the SVG: the markup up to its first `>`. */
function rootOf(svg: string): string {
  return svg.slice(0, svg.indexOf(">") + 1);
}

/** The size the diagram was drawn at: its root's viewBox. Undefined when the root names none, or an empty one. */
export function diagramSize(svg: string): DrawnSize | undefined {
  const match = /viewBox="\s*[-\d.]+[\s,]+[-\d.]+[\s,]+([\d.]+)[\s,]+([\d.]+)\s*"/.exec(rootOf(svg));
  const width = match ? Number(match[1]) : Number.NaN;
  const height = match ? Number(match[2]) : Number.NaN;
  return Number.isFinite(width) && width > 0 && Number.isFinite(height) && height > 0 ? { width, height } : undefined;
}

/**
 * The colour the diagram paints its canvas with (the MCP server's renderer draws it as the first rectangle, in a group
 * of its own), so the frame around a zoomed or panned drawing is the same colour. Only a hex colour is taken, since it
 * goes into a style; undefined otherwise.
 */
export function diagramCanvas(svg: string): string | undefined {
  const match = /<g class="merman-theme-canvas"[^>]*>\s*<rect [^>]*fill="(#[0-9a-f]{3,8})"/i.exec(svg.slice(0, 4096));
  return match?.[1];
}

/** The file a diagram is saved as: its title (or type) in lowercase words joined by hyphens, as an .svg. */
export function diagramFileName(title: string | null, kind: string): string {
  const stem = (title ?? kind)
    .toLowerCase()
    .replace(/[^a-z0-9]+/g, "-")
    .replace(/^-+|-+$/g, "")
    .slice(0, 48)
    .replace(/-+$/, "");
  return `${stem || "diagram"}.svg`;
}
