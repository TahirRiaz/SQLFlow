// Which trace lines are problems, and the text Copy carries while the trace view shows only them: each line in the
// line format of a run's whole trace document, nothing else.

import assert from "node:assert/strict";
import { describe, it } from "node:test";
import { isErrorLine, isProblemLine, traceLinesText, type TraceLine } from "../src/lib/traceText.ts";

function line(overrides: Partial<TraceLine>): TraceLine {
  return {
    key: "1",
    timestampUtc: "2026-12-17T10:06:15.957Z",
    tag: "run",
    level: "info",
    message: "",
    ...overrides,
  };
}

describe("isProblemLine", () => {
  it("keeps warnings, errors and a line that carries a failure, and leaves the rest", () => {
    assert.equal(isProblemLine(line({ level: "warning" })), true);
    assert.equal(isProblemLine(line({ level: "error" })), true);
    assert.equal(isProblemLine(line({ level: "trace", sql: "select 1", error: "Invalid object name 'x'." })), true);
    assert.equal(isProblemLine(line({ level: "info" })), false);
    assert.equal(isProblemLine(line({ level: "debug", error: "" })), false);
  });

  it("counts a warning as a problem but not as an error", () => {
    assert.equal(isErrorLine(line({ level: "warning" })), false);
    assert.equal(isErrorLine(line({ level: "trace", error: "failed" })), true);
  });
});

describe("traceLinesText", () => {
  it("writes each line with its full UTC stamp, level, tag and message, one line apiece", () => {
    const text = traceLinesText([
      line({ level: "error", message: "[orders] Load stopped: 73 row(s) could not be merged into the target." }),
      line({ key: "2", timestampUtc: "2026-12-17T10:06:15.958", level: "warning", message: "The source folder held no new files." }),
    ]);

    assert.equal(text, [
      "2026-12-17 10:06:15.957Z ERROR   run                      [orders] Load stopped: 73 row(s) could not be merged into the target.",
      "2026-12-17 10:06:15.958Z WARNING run                      The source folder held no new files.",
    ].join("\n"));
  });

  it("continues a multi-line message, indents the SQL under it and puts the error on a line of its own", () => {
    const text = traceLinesText([
      line({
        level: "error",
        tag: "target.merge",
        message: "The merge failed.\r\nIt was rolled back.",
        sql: "MERGE dbo.Wells AS t\nUSING #stage AS s ON t.Id = s.Id;\n",
        error: "Violation of PRIMARY KEY constraint.\nThe duplicate key value is (7).",
      }),
    ]);

    assert.equal(text, [
      "2026-12-17 10:06:15.957Z ERROR   target.merge             The merge failed.",
      "    | It was rolled back.",
      "    MERGE dbo.Wells AS t",
      "    USING #stage AS s ON t.Id = s.Id;",
      "    !! error: Violation of PRIMARY KEY constraint. The duplicate key value is (7).",
    ].join("\n"));
  });

  it("writes dashes for a line without a time and ends a line with no message at its tag", () => {
    const text = traceLinesText([line({ timestampUtc: null, level: "trace", tag: "statement", sql: "select 1", error: "boom" })]);

    assert.equal(text, [
      "------------------------ TRACE   statement",
      "    select 1",
      "    !! error: boom",
    ].join("\n"));
  });

  it("keeps a time it cannot read as it came, and gives nothing for no lines", () => {
    assert.equal(traceLinesText([line({ timestampUtc: "yesterday", message: "m" })]).startsWith("yesterday INFO"), true);
    assert.equal(traceLinesText([]), "");
  });
});
