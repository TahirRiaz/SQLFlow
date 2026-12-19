// Where a diagram sits in its frame, and how zooming and panning move it: fitted whole and never past its drawn size,
// zoomed about the point under the pointer, and held so no empty band opens at an edge.

import assert from "node:assert/strict";
import { describe, it } from "node:test";
import {
  FULL_SCREEN_GROW, MAX_SCALE, canPan, clampView, fitScale, fitView, panView, scaleLimits, wheelFactor, zoomView,
} from "../src/features/chat/diagramView.ts";

const wide = { width: 1600, height: 300 };
const column = { width: 680, height: 128 };

describe("fitScale and fitView", () => {
  it("shows the whole drawing, centred, and never past the size it was drawn at", () => {
    assert.equal(fitScale(wide, { width: 800, height: 600 }), 0.5);
    assert.equal(fitScale({ width: 200, height: 500 }, { width: 680, height: 500 }), 1);
    assert.equal(fitScale({ width: 200, height: 1000 }, { width: 680, height: 500 }), 0.5);
    assert.deepEqual(fitView({ width: 200, height: 500 }, { width: 680, height: 500 }), { scale: 1, x: 240, y: 0 });
    assert.deepEqual(fitView(wide, { width: 800, height: 600 }), { scale: 0.5, x: 0, y: 225 });
  });

  it("grows a small drawing to fill a frame that lets it, as full screen does, no further than it allows", () => {
    const small = { width: 200, height: 500 };
    assert.equal(fitScale(small, { width: 1200, height: 800, grow: FULL_SCREEN_GROW }), 1.6);
    assert.equal(fitScale(small, { width: 1200, height: 2000, grow: FULL_SCREEN_GROW }), FULL_SCREEN_GROW);
    assert.equal(fitScale(small, { width: 1200, height: 800 }), 1, "the chat's frame does not");
  });
});

describe("zoomView", () => {
  it("keeps the point under the pointer over the same spot of the drawing", () => {
    const fitted = fitView(wide, column);
    const at = { x: 500, y: 60 };
    const zoomed = zoomView(fitted, 2, at, wide, column);
    assert.equal(zoomed.scale, fitted.scale * 2);
    const spot = (view: typeof fitted) => ({ x: (at.x - view.x) / view.scale, y: (at.y - view.y) / view.scale });
    assert.ok(Math.abs(spot(zoomed).x - spot(fitted).x) < 1e-9 && Math.abs(spot(zoomed).y - spot(fitted).y) < 1e-9);
  });

  it("goes no smaller than the whole drawing and no closer than MAX_SCALE", () => {
    const fitted = fitView(wide, column);
    assert.deepEqual(zoomView(fitted, 0.5, { x: 10, y: 10 }, wide, column), fitted, "nothing more to see below the fit");
    const close = zoomView(fitted, 1000, { x: 340, y: 64 }, wide, column);
    assert.equal(close.scale, MAX_SCALE);
    assert.deepEqual(scaleLimits(wide, column), { min: fitScale(wide, column), max: MAX_SCALE });
  });
});

describe("panView and clampView", () => {
  it("moves a drawing larger than its frame, up to its edges and no further", () => {
    const zoomed = zoomView(fitView(wide, column), 4, { x: 0, y: 0 }, wide, column);
    assert.ok(canPan(zoomed, wide, column));
    const right = panView(zoomed, -100, 0, wide, column);
    assert.equal(right.x, zoomed.x - 100);
    const past = panView(zoomed, -1e6, -1e6, wide, column);
    assert.equal(past.x, column.width - wide.width * zoomed.scale, "the right edge stops at the frame's");
    assert.equal(past.y, column.height - wide.height * zoomed.scale, "the bottom edge stops at the frame's");
    assert.deepEqual(panView(zoomed, 1e6, 1e6, wide, column), { ...zoomed, x: 0, y: 0 });
  });

  it("keeps a drawing smaller than its frame centred, which dragging does not move", () => {
    const small = { width: 200, height: 100 };
    const fitted = fitView(small, column);
    assert.equal(canPan(fitted, small, column), false);
    assert.deepEqual(panView(fitted, 50, 20, small, column), fitted);
    assert.deepEqual(clampView({ scale: 0.1, x: -999, y: 999 }, small, column), fitted, "a scale below the fit is raised to it");
  });
});

describe("wheelFactor", () => {
  it("zooms in on a wheel turned up, out on one turned down, alike for pixels and lines, and bounded", () => {
    assert.ok(wheelFactor(-100, 0) > 1 && wheelFactor(100, 0) < 1);
    assert.equal(wheelFactor(-3, 1), wheelFactor(-48, 0), "a line is sixteen pixels");
    assert.equal(wheelFactor(-10_000, 0), wheelFactor(-240, 0), "one jump of the wheel is bounded");
    assert.ok(Math.abs(wheelFactor(100, 0) * wheelFactor(-100, 0) - 1) < 1e-12, "up and down undo each other");
  });
});
