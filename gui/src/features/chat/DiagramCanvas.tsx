// The canvas a diagram is shown on: the drawing fitted to its frame, then zoomed and panned in place. In the chat the
// frame is as wide as the answer and no taller than INLINE_MAX_HEIGHT, and the drawing is never shown past the size it
// was drawn at, so its text matches the answer's; full screen the frame fills the dialog and the drawing grows to fill
// it, up to FULL_SCREEN_GROW. Ctrl (or Cmd) with the wheel, or a trackpad's pinch, zooms where the pointer is (full
// screen the wheel alone does, since there is no page to scroll); dragging pans a drawing larger than its frame, and two
// fingers pinch; a double click zooms in where it lands; the keys + - 0 and the arrows do the same from the keyboard;
// and the control in the lower left corner zooms, shows the whole drawing again, and opens it full screen.

import {
  useEffect, useLayoutEffect, useMemo, useRef, useState, type CSSProperties, type KeyboardEvent, type MouseEvent, type PointerEvent,
  type ReactNode,
} from "react";
import { Expand, Maximize, Minus, Plus } from "lucide-react";
import { Tooltip, TooltipContent, TooltipTrigger } from "@/components/ui/tooltip";
import { cn } from "@/lib/utils";
import type { DrawnSize } from "./diagramImage";
import {
  FULL_SCREEN_GROW, INLINE_MAX_HEIGHT, PAN_STEP, ZOOM_STEP, canPan, clampView, fitView, panView, scaleLimits,
  wheelFactor, zoomView, type DiagramFrame, type DiagramView, type FramePoint,
} from "./diagramView";

/** A glyph of the control, as on the lineage canvas: what it does is said on hover, so the drawing carries no words. */
const BUTTON = "inline-flex h-7 min-w-7 shrink-0 cursor-pointer items-center justify-center p-0 text-muted-foreground hover:bg-accent hover:text-foreground focus-visible:z-10 focus-visible:outline-2 focus-visible:outline-ring disabled:cursor-default disabled:opacity-40 disabled:hover:bg-transparent disabled:hover:text-muted-foreground [&_svg]:size-3.5";

function ControlButton({ label, onClick, disabled, testId, children }: {
  label: string;
  onClick: () => void;
  disabled?: boolean;
  testId: string;
  children: ReactNode;
}) {
  return (
    <Tooltip>
      <TooltipTrigger asChild>
        <button type="button" className={BUTTON} aria-label={label} disabled={disabled} onClick={onClick} data-testid={testId}>
          {children}
        </button>
      </TooltipTrigger>
      <TooltipContent side="top">{label}</TooltipContent>
    </Tooltip>
  );
}

const distance = (a: FramePoint, b: FramePoint) => Math.hypot(a.x - b.x, a.y - b.y);
const midpoint = (a: FramePoint, b: FramePoint): FramePoint => ({ x: (a.x + b.x) / 2, y: (a.y + b.y) / 2 });

export function DiagramCanvas({ source, size, canvas, name, fullScreen, onFullScreen }: {
  /** The drawing as an image source. */
  source: string;
  /** The size it was drawn at. */
  size: DrawnSize;
  /** The colour of its canvas, which the frame takes so a zoomed or panned drawing has no seam. */
  canvas: string | undefined;
  name: string;
  /** Shown full screen: the frame fills its container and the wheel zooms without a key. */
  fullScreen: boolean;
  /** Opens the drawing full screen; none where it already is. */
  onFullScreen?: () => void;
}) {
  const frameRef = useRef<HTMLDivElement>(null);
  const [frame, setFrame] = useState<DrawnSize | null>(null);
  // None while the whole drawing is shown, which then follows the frame's size; set once the person zooms or pans.
  const [moved, setMoved] = useState<DiagramView | null>(null);
  const [dragging, setDragging] = useState(false);
  const pointers = useRef(new Map<number, FramePoint>());

  // The frame's inner size, measured before it is painted and again whenever it changes. The size an element lays out
  // at, not its box on screen, so a dialog opening with a zoom animation is measured at its size.
  useLayoutEffect(() => {
    const element = frameRef.current;
    if (element === null) {
      return;
    }
    const measure = () => {
      const width = element.clientWidth;
      const height = element.clientHeight;
      setFrame((last) => (last !== null && last.width === width && last.height === height ? last : { width, height }));
    };
    measure();
    const observer = new ResizeObserver(measure);
    observer.observe(element);
    return () => observer.disconnect();
  }, []);

  const measured = useMemo<DiagramFrame | null>(
    () => (frame !== null && frame.width > 0 && frame.height > 0 ? { ...frame, grow: fullScreen ? FULL_SCREEN_GROW : 1 } : null),
    [frame, fullScreen],
  );
  const view = measured === null ? null : moved === null ? fitView(size, measured) : clampView(moved, size, measured);

  // The wheel zooms. React listens to the wheel passively, so it is listened to here, where the page's scroll can be
  // held back; in the chat only with Ctrl or Cmd held (which a trackpad's pinch sends), so the wheel still scrolls it.
  useEffect(() => {
    const element = frameRef.current;
    if (element === null || measured === null) {
      return;
    }
    const onWheel = (event: WheelEvent) => {
      if (!fullScreen && !event.ctrlKey && !event.metaKey) {
        return;
      }
      event.preventDefault();
      const box = element.getBoundingClientRect();
      const at = { x: event.clientX - box.left - element.clientLeft, y: event.clientY - box.top - element.clientTop };
      const factor = wheelFactor(event.deltaY, event.deltaMode);
      setMoved((current) => zoomView(current ?? fitView(size, measured), factor, at, size, measured));
    };
    element.addEventListener("wheel", onWheel, { passive: false });
    return () => element.removeEventListener("wheel", onWheel);
  }, [measured, size, fullScreen]);

  if (view === null || measured === null) {
    return <div ref={frameRef} className={frameClass(fullScreen)} style={frameStyle(size, canvas, fullScreen)} />;
  }

  const limits = scaleLimits(size, measured);
  const pannable = canPan(view, size, measured);
  const centre = { x: measured.width / 2, y: measured.height / 2 };
  const zoom = (factor: number, at: FramePoint = centre) => setMoved(zoomView(view, factor, at, size, measured));
  const pan = (dx: number, dy: number) => setMoved(panView(view, dx, dy, size, measured));

  const pointOf = (event: MouseEvent<HTMLDivElement>): FramePoint => {
    const element = event.currentTarget;
    const box = element.getBoundingClientRect();
    return { x: event.clientX - box.left - element.clientLeft, y: event.clientY - box.top - element.clientTop };
  };

  const onPointerDown = (event: PointerEvent<HTMLDivElement>) => {
    if ((event.pointerType === "mouse" && event.button !== 0) || (event.target as Element).closest("[data-diagram-control]")) {
      return;
    }
    pointers.current.set(event.pointerId, pointOf(event));
    event.currentTarget.setPointerCapture(event.pointerId);
    setDragging(pannable || pointers.current.size > 1);
  };

  const onPointerMove = (event: PointerEvent<HTMLDivElement>) => {
    const last = pointers.current.get(event.pointerId);
    if (last === undefined) {
      return;
    }
    const next = pointOf(event);
    const other = [...pointers.current].find(([id]) => id !== event.pointerId)?.[1];
    pointers.current.set(event.pointerId, next);
    if (other !== undefined) {
      // Two fingers: zoom by how far they spread, about the point between them, and follow that point as it moves.
      const before = midpoint(last, other);
      const after = midpoint(next, other);
      const spread = distance(last, other) > 0 ? distance(next, other) / distance(last, other) : 1;
      setMoved((current) => {
        const zoomed = zoomView(current ?? fitView(size, measured), spread, before, size, measured);
        return panView(zoomed, after.x - before.x, after.y - before.y, size, measured);
      });
    } else if (pannable) {
      setMoved((current) => panView(current ?? fitView(size, measured), next.x - last.x, next.y - last.y, size, measured));
    }
  };

  const onPointerEnd = (event: PointerEvent<HTMLDivElement>) => {
    pointers.current.delete(event.pointerId);
    if (pointers.current.size === 0) {
      setDragging(false);
    }
  };

  const onKeyDown = (event: KeyboardEvent<HTMLDivElement>) => {
    const keys: Record<string, () => void> = {
      "+": () => zoom(ZOOM_STEP),
      "=": () => zoom(ZOOM_STEP),
      "-": () => zoom(1 / ZOOM_STEP),
      _: () => zoom(1 / ZOOM_STEP),
      "0": () => setMoved(null),
      ArrowLeft: () => pan(PAN_STEP, 0),
      ArrowRight: () => pan(-PAN_STEP, 0),
      ArrowUp: () => pan(0, PAN_STEP),
      ArrowDown: () => pan(0, -PAN_STEP),
    };
    const act = event.ctrlKey || event.metaKey || event.altKey ? undefined : keys[event.key];
    if (act !== undefined) {
      event.preventDefault();
      act();
    }
  };

  return (
    <div
      ref={frameRef}
      tabIndex={0}
      role="group"
      aria-roledescription="diagram"
      aria-label={`${name}. Zoom with + and -, pan with the arrow keys, 0 shows it whole.`}
      data-testid={fullScreen ? "diagram-canvas-full" : "diagram-canvas"}
      data-scale={view.scale.toFixed(3)}
      className={cn(frameClass(fullScreen), pannable && (dragging ? "cursor-grabbing" : "cursor-grab"))}
      style={frameStyle(size, canvas, fullScreen)}
      onPointerDown={onPointerDown}
      onPointerMove={onPointerMove}
      onPointerUp={onPointerEnd}
      onPointerCancel={onPointerEnd}
      onDoubleClick={(event) => {
        if (!(event.target as Element).closest("[data-diagram-control]")) {
          zoom(2, pointOf(event));
        }
      }}
      onKeyDown={onKeyDown}
    >
      <img
        src={source}
        alt={name}
        draggable={false}
        className="pointer-events-none absolute top-0 left-0 block max-w-none select-none"
        style={{
          width: size.width * view.scale,
          height: size.height * view.scale,
          transform: `translate(${view.x}px, ${view.y}px)`,
        }}
      />
      <div
        role="group"
        aria-label="Zoom"
        data-diagram-control
        className="absolute bottom-2 left-2 flex cursor-default overflow-hidden rounded-md border border-border bg-card shadow-sm"
        onDoubleClick={(event) => event.stopPropagation()}
      >
        <ControlButton label="Zoom in (Ctrl + wheel)" onClick={() => zoom(ZOOM_STEP)} disabled={view.scale >= limits.max - 1e-6} testId="diagram-zoom-in">
          <Plus aria-hidden />
        </ControlButton>
        <ControlButton label="Zoom out" onClick={() => zoom(1 / ZOOM_STEP)} disabled={view.scale <= limits.min + 1e-6} testId="diagram-zoom-out">
          <Minus aria-hidden />
        </ControlButton>
        <ControlButton label="Show the whole diagram" onClick={() => setMoved(null)} disabled={moved === null} testId="diagram-zoom-fit">
          <Maximize aria-hidden />
        </ControlButton>
        {onFullScreen !== undefined && (
          <ControlButton label="Full screen" onClick={onFullScreen} testId="diagram-full-screen">
            <Expand aria-hidden />
          </ControlButton>
        )}
      </div>
    </div>
  );
}

function frameClass(fullScreen: boolean): string {
  return cn(
    "relative w-full overflow-hidden rounded-md border border-border bg-card outline-none focus-visible:ring-2 focus-visible:ring-ring",
    fullScreen && "h-full",
  );
}

/**
 * In the chat the frame keeps the drawing's proportions at the answer's width, no taller than the drawing or
 * INLINE_MAX_HEIGHT: a wide drawing fills the width, a small one sits whole in the middle of its own canvas colour.
 * One finger still scrolls the chat up and down there; full screen every touch is the drawing's.
 */
function frameStyle(size: DrawnSize, canvas: string | undefined, fullScreen: boolean): CSSProperties {
  return fullScreen
    ? { backgroundColor: canvas, touchAction: "none" }
    : {
        backgroundColor: canvas,
        touchAction: "pan-y",
        aspectRatio: `${size.width} / ${size.height}`,
        // The frame's 1px border sits inside its height, so the drawing at its drawn size fits within it.
        maxHeight: Math.ceil(Math.min(size.height, INLINE_MAX_HEIGHT)) + 2,
      };
}
