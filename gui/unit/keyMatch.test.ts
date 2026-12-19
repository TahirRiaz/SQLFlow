// A run's key match as its run keeps it, and the words a page uses for one that withheld its action: the count of what it
// held of what it weighed, why, whether a person can approve it, and what approving runs first.

import assert from "node:assert/strict";
import { describe, it } from "node:test";
import type { KeyMatchApprovalPlan, RunMatchKeys } from "../src/api/types.ts";
import {
  approvable, approvalFirstStep, followerBounds, runMatchKeys, withheldCount, withheldReason, withheldShare,
} from "../src/features/runs/keyMatch.ts";

const WITHHELD = JSON.stringify({
  action: "tag", thresholdPercent: 20, flowThresholdPercent: 20, thresholdFromRun: false, sourceKeys: 3,
  totalRows: 24, candidateRows: 21, affectedRows: 0, resurrectedRows: 0, withheld: "threshold",
});

function keyMatch(overrides: Partial<RunMatchKeys>): RunMatchKeys {
  return {
    action: "tag", thresholdPercent: 20, flowThresholdPercent: 20, thresholdFromRun: false, thresholdRows: null, sourceKeys: 3,
    totalRows: 24, candidateRows: 21, affectedRows: 0, resurrectedRows: 0, withheld: "threshold", ...overrides,
  };
}

describe("a run's key match", () => {
  it("is read from what the run keeps of it, whatever the case of its member names", () => {
    const read = runMatchKeys(WITHHELD);
    assert.deepEqual(read, keyMatch({}));
    const pascal = JSON.stringify({ Action: "delete", ThresholdPercent: 100, TotalRows: 5, CandidateRows: 2, AffectedRows: 2, ThresholdRows: 2 });
    assert.deepEqual(runMatchKeys(pascal), {
      action: "delete", thresholdPercent: 100, flowThresholdPercent: 100, thresholdFromRun: false, thresholdRows: 2, sourceKeys: 0,
      totalRows: 5, candidateRows: 2, affectedRows: 2, resurrectedRows: 0, withheld: null,
    });
  });

  it("is null for a run that keeps none, or none that reads", () => {
    for (const result of [null, undefined, "", "  ", "not json", "[]", "{}", "4", "null",
      JSON.stringify({ action: "drop", totalRows: 1, candidateRows: 1, affectedRows: 0, thresholdPercent: 20 }),
      JSON.stringify({ action: "tag", totalRows: "24", candidateRows: 1, affectedRows: 0, thresholdPercent: 20 })]) {
      assert.equal(runMatchKeys(result), null, String(result));
    }
  });
});

describe("what a key match withheld, in words", () => {
  it("counts the held rows of the weighed ones with their share to one decimal", () => {
    assert.equal(withheldShare(21, 24), 87.5);
    assert.equal(withheldShare(1, 3), 33.3);
    assert.equal(withheldShare(4, 0), 0);
    assert.equal(withheldCount(21, 24), "21 of 24 rows (87.5%)");
    assert.equal(withheldCount(1, 1), "1 of 1 row (100%)");
    assert.equal(withheldCount(1500, 2000), "1,500 of 2,000 rows (75%)");
  });

  it("says why: the flow's threshold, the run's own, the rows the run allowed, or an empty read", () => {
    assert.match(withheldReason(keyMatch({})), /above the flow's 20% threshold/);
    assert.match(withheldReason(keyMatch({ thresholdFromRun: true, thresholdPercent: 50 })), /above its run's own 50% threshold/);
    assert.match(withheldReason(keyMatch({ thresholdFromRun: true, thresholdPercent: 100, thresholdRows: 640, candidateRows: 700 })),
      /more than the 640 rows its run allowed/);
    assert.match(withheldReason(keyMatch({ withheld: "empty-source" })), /key read came back empty/);
  });

  it("is approvable only when the threshold held rows, never for an empty read", () => {
    assert.equal(approvable(keyMatch({})), true);
    assert.equal(approvable(keyMatch({ withheld: "empty-source" })), false);
    assert.equal(approvable(keyMatch({ withheld: null })), false);
    assert.equal(approvable(keyMatch({ candidateRows: 0 })), false);
    assert.equal(approvable(null), false);
  });
});

describe("an approval", () => {
  const plan: KeyMatchApprovalPlan = {
    runId: "r", repoId: "p", flowName: "orders-02-ing", pipelineId: "f", target: "[ods].[arc].[Orders]", action: "tag",
    rows: 640, weighed: 800, share: 80, thresholdPercent: 20, thresholdRows: null, thresholdFromRun: false, reason: "threshold",
    approvable: true, followers: [
      { flowName: "orders-05-archive", flowKind: "hc", pipelineId: "x", does: "archives their orders", bound: 652, confirm: "prod" },
    ],
    confirm: "prod",
  };

  it("echoes each follower's bound as the person was shown it", () => {
    assert.deepEqual(followerBounds(plan), { "orders-05-archive": 652 });
    assert.deepEqual(followerBounds({ ...plan, followers: [] }), {});
  });

  it("first runs the flow again, letting its key match through for at most the rows shown", () => {
    const first = approvalFirstStep(plan);
    assert.equal(first?.title, "Run orders-02-ing again, letting its key match mark deleted at most 640 rows");
    assert.match(first?.effect ?? "", /marks none and holds them all again/);
    assert.match(approvalFirstStep({ ...plan, action: "delete", rows: 1 })?.title ?? "", /delete at most 1 row$/);
  });

  it("runs none of the flow for rows its key match already marked: what follows it is the whole approval", () => {
    assert.equal(approvalFirstStep({ flowName: "orders-02-ing", rows: 640, action: "tag", marked: true }), null);
    assert.notEqual(approvalFirstStep({ flowName: "orders-02-ing", rows: 640, action: "tag", marked: false }), null);
  });
});
