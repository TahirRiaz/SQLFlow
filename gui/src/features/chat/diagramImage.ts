// What a stored diagram needs to be shown as an image in the chat: an id worth asking for, the image source, the width
// it was drawn at, and the name it is saved under. Kept apart from the component so the unit suite can run it.

/** A diagram's id as the answer's `diagram` block names it: a GUID. */
export const DIAGRAM_ID = /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i;

/** The SVG as an image source. Drawn as an image, nothing in the markup runs. */
export function diagramImageSource(svg: string): string {
  return `data:image/svg+xml;charset=utf-8,${encodeURIComponent(svg)}`;
}

/** The width the diagram was drawn at (its viewBox's), so a small diagram is not stretched across the chat; undefined
 * when the SVG names none. */
export function diagramWidth(svg: string): number | undefined {
  const root = svg.slice(0, svg.indexOf(">") + 1);
  const match = /viewBox="\s*[-\d.]+[\s,]+[-\d.]+[\s,]+([\d.]+)[\s,]+[\d.]+\s*"/.exec(root);
  const width = match ? Number(match[1]) : Number.NaN;
  return Number.isFinite(width) && width > 0 ? Math.ceil(width) : undefined;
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
