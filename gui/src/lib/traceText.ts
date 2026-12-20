// A trace's lines as the trace view holds them, which of them are problems, and the plain text a copy of some of them
// carries. Kept apart from the view so the unit tier can test it without React.

import { parseUtc } from "./time.ts";

/** One line of a trace, in the terminal-log shape both the run trace and the activity (sync/lineage/...) trace
 * render through. Statement/SQL lines carry `sql`; a failing line carries `error`; `groupKey` draws a separator
 * between successive groups (a run's attempts, an activity's runs). */
export interface TraceLine {
  key: string;
  timestampUtc: string | null;
  /** The short step/kind tag shown in the fixed tag column. */
  tag: string;
  level: "trace" | "debug" | "info" | "warning" | "error";
  message: string;
  sql?: string | null;
  error?: string | null;
  groupKey?: string;
}

/** Whether a line is an error: logged at error level, or carrying a failure of its own (a failing statement). */
export function isErrorLine(line: TraceLine): boolean {
  return line.level === "error" || Boolean(line.error);
}

/** Whether a line is a problem, the kind the trace view's problems filter keeps: an error or a warning. */
export function isProblemLine(line: TraceLine): boolean {
  return line.level === "warning" || isErrorLine(line);
}

/** The full UTC stamp a copied line starts with (`yyyy-MM-dd HH:mm:ss.fffZ`), as a run's trace document writes it;
 * dashes for a line without one, and the value as it came for one that is not a date. */
function stamp(value: string | null): string {
  if (value === null) {
    return "-".repeat(24);
  }

  const date = parseUtc(value);
  if (Number.isNaN(date.getTime())) {
    return value;
  }

  const iso = date.toISOString();
  return `${iso.slice(0, 10)} ${iso.slice(11, 23)}Z`;
}

function splitLines(value: string): string[] {
  return value.replace(/\r\n?/g, "\n").split("\n");
}

/**
 * The plain text of some of a trace's lines, in the line format of a run's whole trace document (`/trace/text`): the
 * full UTC stamp, the level, the tag and the message, a multi-line message continued on `    | ` lines, the SQL
 * indented under it and the error on a `    !! error:` line. It is what Copy puts on the clipboard while the view
 * shows only some of the lines, so a paste reads like the whole trace with the other lines left out.
 */
export function traceLinesText(lines: readonly TraceLine[]): string {
  const out: string[] = [];
  for (const line of lines) {
    const [first, ...rest] = splitLines(line.message);
    out.push(`${stamp(line.timestampUtc)} ${line.level.toUpperCase().padEnd(7)} ${line.tag.padEnd(24)} ${first}`.trimEnd());
    for (const more of rest) {
      out.push(`    | ${more}`);
    }

    if (line.sql) {
      for (const sql of splitLines(line.sql.trimEnd())) {
        out.push(`    ${sql}`);
      }
    }

    if (line.error) {
      out.push(`    !! error: ${line.error.replace(/\r\n|\r|\n/g, " ").trim()}`);
    }
  }

  return out.join("\n");
}
