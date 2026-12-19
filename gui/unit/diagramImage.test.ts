// What the chat needs to show a stored diagram: an id worth asking for, the image source, the size it was drawn at,
// the colour of its canvas, and the name it is saved under.

import assert from "node:assert/strict";
import { describe, it } from "node:test";
import {
  DIAGRAM_ID, diagramCanvas, diagramFileName, diagramImageSource, diagramSize,
} from "../src/features/chat/diagramImage.ts";

describe("DIAGRAM_ID", () => {
  it("takes a GUID, in either case, and nothing else", () => {
    assert.ok(DIAGRAM_ID.test("7d2e0c55-1a1b-4c0e-8f43-2b5d6c7e8f90"));
    assert.ok(DIAGRAM_ID.test("7D2E0C55-1A1B-4C0E-8F43-2B5D6C7E8F90"));
    for (const notOne of ["", "7d2e0c55", "7d2e0c551a1b4c0e8f432b5d6c7e8f90", "../chat/conversations", "7d2e0c55-1a1b-4c0e-8f43-2b5d6c7e8f9g"]) {
      assert.equal(DIAGRAM_ID.test(notOne), false, notOne);
    }
  });
});

describe("diagramImageSource", () => {
  it("is a data URL of the SVG, which reads back as the SVG", () => {
    const svg = '<svg viewBox="0 0 10 10"><text>A & "B" #1</text></svg>';
    const source = diagramImageSource(svg);
    assert.ok(source.startsWith("data:image/svg+xml;charset=utf-8,"));
    assert.equal(decodeURIComponent(source.slice("data:image/svg+xml;charset=utf-8,".length)), svg);
    assert.ok(!source.includes("#"), "a # in the markup would end the URL");
  });
});

describe("diagramSize", () => {
  it("is the viewBox's width and height, from the root element alone", () => {
    assert.deepEqual(diagramSize('<svg id="d" viewBox="-50.625 -21 905.25 571" width="100%"><g/></svg>'), { width: 905.25, height: 571 });
    assert.deepEqual(diagramSize('<svg viewBox="0,0,400,300">'), { width: 400, height: 300 });
    assert.equal(diagramSize('<svg width="100%"><svg viewBox="0 0 10 10"/></svg>'), undefined);
    assert.equal(diagramSize('<svg viewBox="0 0 0 10">'), undefined);
    assert.equal(diagramSize('<svg viewBox="0 0 10 0">'), undefined);
    assert.equal(diagramSize("not markup"), undefined);
  });
});

describe("diagramCanvas", () => {
  it("is the hex colour the renderer paints the canvas with, and nothing else", () => {
    const drawn = (fill: string) =>
      `<svg id="d" viewBox="0 0 10 10"><g class="merman-theme-canvas" aria-hidden="true" pointer-events="none"><rect x="0" y="0" width="10" height="10" fill="${fill}"/></g><style></style></svg>`;
    assert.equal(diagramCanvas(drawn("#111A28")), "#111A28");
    assert.equal(diagramCanvas(drawn("#F6F8FB")), "#F6F8FB");
    assert.equal(diagramCanvas(drawn("red;background:url(x)")), undefined, "only a hex colour goes into a style");
    assert.equal(diagramCanvas('<svg viewBox="0 0 10 10"><rect fill="#fff"/></svg>'), undefined, "a rectangle of the drawing is not its canvas");
  });
});

describe("diagramFileName", () => {
  it("is the title, or else the type, in plain words", () => {
    assert.equal(diagramFileName("WellLog source_file_name lineage", "flowchart"), "welllog-source-file-name-lineage.svg");
    assert.equal(diagramFileName(null, "sequence"), "sequence.svg");
    assert.equal(diagramFileName("--", "flowchart"), "diagram.svg");
    assert.ok(diagramFileName("x".repeat(200), "flowchart").length <= 52);
  });
});
