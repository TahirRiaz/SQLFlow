// Where a diagram sits in the frame that shows it, and how zooming and panning move it: the arithmetic of the chat's
// diagram canvas, kept apart from the component so the unit suite can run it. A view is the drawing's scale and the
// position of its top left corner in the frame, in CSS pixels.

import type { DrawnSize } from "./diagramImage";

/** A point in the frame, in CSS pixels from its top left corner. */
export interface FramePoint {
  x: number;
  y: number;
}

/**
 * A frame a drawing is shown in: its inner size, and how far past its drawn size the fitted drawing may grow. In the
 * chat it may not (1), so its text stays the size of the answer's; full screen it may, since there the drawing is all
 * there is to see.
 */
export interface DiagramFrame extends DrawnSize {
  grow?: number;
}

/** Where the drawing sits in its frame: the scale it is drawn at and its top left corner. */
export interface DiagramView {
  scale: number;
  x: number;
  y: number;
}

/**
 * The tallest a frame in the chat grows before the drawing is fitted into it. The MCP server sizes its chat canvas the
 * same (CHAT_CANVAS in its diagram module): a flowchart that would be shown much smaller in it is drawn turned.
 */
export const INLINE_MAX_HEIGHT = 720;

/** How far past its drawn size a drawing shown full screen is fitted to the screen. */
export const FULL_SCREEN_GROW = 2;

/** How far one press of a zoom control zooms. */
export const ZOOM_STEP = 1.25;

/** The closest a drawing is zoomed: four times its drawn size, or its fitted scale when that is larger. */
export const MAX_SCALE = 4;

/** How far a press of an arrow key pans, in CSS pixels. */
export const PAN_STEP = 48;

function clamp(value: number, min: number, max: number): number {
  return Math.min(max, Math.max(min, value));
}

/** The scale that shows the whole drawing in the frame, never further past its drawn size than the frame lets it grow. */
export function fitScale(drawing: DrawnSize, frame: DiagramFrame): number {
  return Math.min(frame.grow ?? 1, frame.width / drawing.width, frame.height / drawing.height);
}

/** The scales a view is zoomed between: from the fitted one (there is nothing more to see below it) to MAX_SCALE. */
export function scaleLimits(drawing: DrawnSize, frame: DiagramFrame): { min: number; max: number } {
  const fit = fitScale(drawing, frame);
  return { min: fit, max: Math.max(MAX_SCALE, fit) };
}

/**
 * `view` held in the frame: along an axis where the drawing is larger than the frame it covers the frame, so no empty
 * band opens at an edge; along one where it is smaller it is centred.
 */
export function clampView(view: DiagramView, drawing: DrawnSize, frame: DiagramFrame): DiagramView {
  const { min, max } = scaleLimits(drawing, frame);
  const scale = clamp(view.scale, min, max);
  const place = (at: number, drawn: number, room: number) =>
    drawn <= room ? (room - drawn) / 2 : clamp(at, room - drawn, 0);
  return {
    scale,
    x: place(view.x, drawing.width * scale, frame.width),
    y: place(view.y, drawing.height * scale, frame.height),
  };
}

/** The view that shows the whole drawing, centred in the frame. */
export function fitView(drawing: DrawnSize, frame: DiagramFrame): DiagramView {
  return clampView({ scale: fitScale(drawing, frame), x: 0, y: 0 }, drawing, frame);
}

/** `view` zoomed by `factor` about `at`, which stays over the same spot of the drawing, within the scale limits. */
export function zoomView(
  view: DiagramView,
  factor: number,
  at: FramePoint,
  drawing: DrawnSize,
  frame: DiagramFrame,
): DiagramView {
  const { min, max } = scaleLimits(drawing, frame);
  const scale = clamp(view.scale * factor, min, max);
  const ratio = scale / view.scale;
  return clampView(
    { scale, x: at.x - (at.x - view.x) * ratio, y: at.y - (at.y - view.y) * ratio },
    drawing,
    frame,
  );
}

/** `view` moved by `dx` and `dy`, held in the frame. */
export function panView(view: DiagramView, dx: number, dy: number, drawing: DrawnSize, frame: DiagramFrame): DiagramView {
  return clampView({ ...view, x: view.x + dx, y: view.y + dy }, drawing, frame);
}

/** Whether the drawing is larger than the frame along either axis, so dragging moves it. */
export function canPan(view: DiagramView, drawing: DrawnSize, frame: DiagramFrame): boolean {
  return drawing.width * view.scale > frame.width + 0.5 || drawing.height * view.scale > frame.height + 0.5;
}

/**
 * How far one turn of the wheel zooms: a pixel of scroll zooms by a small step, a line (Firefox's mode 1) by sixteen
 * pixels' worth, so a mouse wheel and a trackpad pinch (which a browser sends as a wheel with Ctrl held) feel alike.
 */
export function wheelFactor(deltaY: number, deltaMode: number): number {
  const pixels = deltaMode === 1 ? deltaY * 16 : deltaMode === 2 ? deltaY * 400 : deltaY;
  return Math.exp(-clamp(pixels, -240, 240) * 0.002);
}
