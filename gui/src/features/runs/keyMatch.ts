// A run's key match (deleted-row detection) as its run keeps it, and the words a page uses for one that withheld its
// action: what it held, why, and what approving does. The run page and a module's pages (a flow that reads the marks) say
// it the same way (sqlflow/docs/reference/flow/ing-match-keys-threshold.md).

import type { KeyMatchApprovalPlan, RunMatchKeys } from "../../api/types.ts";

/** The key match a run keeps (`matchKeysJson` of the run: its run.json's `result.matchKeys`), or null when it keeps none or none that reads. */
export function runMatchKeys(matchKeysJson: string | null | undefined): RunMatchKeys | null {
  if (matchKeysJson === null || matchKeysJson === undefined || matchKeysJson.trim() === "") {
    return null;
  }

  let entry: unknown;
  try {
    entry = JSON.parse(matchKeysJson);
  } catch {
    return null;
  }

  if (typeof entry !== "object" || entry === null || Array.isArray(entry)) {
    return null;
  }

  const read = Object.fromEntries(Object.entries(entry).map(([name, value]) => [name.charAt(0).toLowerCase() + name.slice(1), value]));
  const counts = ["totalRows", "candidateRows", "affectedRows", "thresholdPercent"] as const;
  if (counts.some((name) => typeof read[name] !== "number") || (read.action !== "tag" && read.action !== "delete")) {
    return null;
  }

  return {
    action: read.action,
    thresholdPercent: read.thresholdPercent as number,
    flowThresholdPercent: typeof read.flowThresholdPercent === "number" ? read.flowThresholdPercent : read.thresholdPercent as number,
    thresholdFromRun: read.thresholdFromRun === true,
    thresholdRows: typeof read.thresholdRows === "number" ? read.thresholdRows : null,
    sourceKeys: typeof read.sourceKeys === "number" ? read.sourceKeys : 0,
    totalRows: read.totalRows as number,
    candidateRows: read.candidateRows as number,
    affectedRows: read.affectedRows as number,
    resurrectedRows: typeof read.resurrectedRows === "number" ? read.resurrectedRows : 0,
    withheld: read.withheld === "threshold" || read.withheld === "empty-source" ? read.withheld : null,
  };
}

/** The share the withheld rows are of the rows the key match weighed, to one decimal. */
export function withheldShare(rows: number, weighed: number): number {
  return weighed > 0 ? Math.round((rows * 1000) / weighed) / 10 : 0;
}

/** "640 of 800 rows (80%)": the rows a key match withheld of the rows it weighed. */
export function withheldCount(rows: number, weighed: number): string {
  return `${rows.toLocaleString("en-US")} of ${weighed.toLocaleString("en-US")} row${weighed === 1 ? "" : "s"} (${withheldShare(rows, weighed)}%)`;
}

/**
 * Why a key match withheld its action, as one sentence a stranger reads: the source read no key at all (which no approval lets
 * through), more rows would have gone than a run's bound allowed, or more than the threshold's share.
 */
export function withheldReason(matchKeys: Pick<RunMatchKeys, "withheld" | "thresholdPercent" | "thresholdRows" | "thresholdFromRun" | "candidateRows">): string {
  if (matchKeys.withheld === "empty-source") {
    return "The source's key read came back empty, which is more often a broken read than a source that removed everything, so nothing was marked. Check what the flow reads, then run it again.";
  }

  const bound = matchKeys.thresholdRows;
  const why = typeof bound === "number" && matchKeys.candidateRows > bound
    ? `more than the ${bound.toLocaleString("en-US")} rows its run allowed`
    : `above ${matchKeys.thresholdFromRun ? "its run's own" : "the flow's"} ${matchKeys.thresholdPercent}% threshold`;
  return `That is ${why}, and a sudden loss this large is more often a broken read (an emptied folder, a cut export) than real removals, so nothing was marked.`;
}

/** True when a person can approve what the key match withheld: it withheld for its threshold, not for an empty read. */
export function approvable(matchKeys: RunMatchKeys | null): matchKeys is RunMatchKeys {
  return matchKeys !== null && matchKeys.withheld === "threshold" && matchKeys.candidateRows > 0;
}

/** The bounds an approval echoes back to the control plane: each follower's, as the person was shown it. */
export function followerBounds(plan: KeyMatchApprovalPlan): Record<string, number> {
  return Object.fromEntries(plan.followers.map((follower) => [follower.flowName, follower.bound]));
}

/** The approval's first step in words: the flow run again, its key match letting through at most the rows shown. */
export function approvalFirstStep(plan: Pick<KeyMatchApprovalPlan, "flowName" | "rows" | "action" | "marked">): { title: string; effect: string } | null {
  // Rows the key match already marked need none of the flow again: what follows it is the whole approval.
  if (plan.marked === true) {
    return null;
  }

  const verb = plan.action === "delete" ? "delete" : "mark deleted";
  return {
    title: `Run ${plan.flowName} again, letting its key match ${verb} at most ${plan.rows.toLocaleString("en-US")} row${plan.rows === 1 ? "" : "s"}`,
    effect: plan.action === "delete"
      ? "Its load runs as usual. If the source has lost more rows by then, it deletes none and holds them all again for you to look at. Deleted rows leave the table."
      : "Its load runs as usual. If the source has lost more rows by then, it marks none and holds them all again for you to look at. A row whose key comes back is unmarked on its own.",
  };
}
