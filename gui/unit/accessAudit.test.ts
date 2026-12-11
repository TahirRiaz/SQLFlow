// The Access audit page's rules: how it names the action codes the control plane records, where each time window starts,
// the query a choice of filters asks the API for, and what the table says when nothing matches.

import assert from "node:assert/strict";
import { describe, it } from "node:test";
import {
  actionLabel, AUDIT_ACTIONS, AUDIT_WINDOWS, auditQuery, emptyMessage, isAuditWindow, windowStart, WINDOW_LABELS, type AuditFilters,
} from "../src/features/access-audit/accessAudit.ts";

const now = new Date("2026-12-11T12:00:00.000Z");
const every: AuditFilters = { search: "", action: "all", outcome: "all", window: "all" };

describe("action codes", () => {
  it("names every code the control plane records, once", () => {
    const codes = AUDIT_ACTIONS.map((action) => action.code);
    assert.deepEqual(codes, [
      "signin.succeeded", "signin.failed", "signin.locked", "token.created", "token.revoked", "device.approved", "device.denied",
      "user.created", "user.role-changed", "user.activated", "user.deactivated", "user.password-set", "user.profile-changed",
      "user.deleted", "node-credential.provisioned", "trigger.exchanged",
    ]);
    assert.equal(new Set(AUDIT_ACTIONS.map((action) => action.label)).size, AUDIT_ACTIONS.length);
  });

  it("shows a code it does not know as it is", () => {
    assert.equal(actionLabel("signin.locked"), "Sign-in locked out");
    assert.equal(actionLabel("future.thing"), "future.thing");
  });
});

describe("time windows", () => {
  it("starts each window that far before now, and everything kept nowhere", () => {
    assert.equal(windowStart("24h", now), "2026-12-10T12:00:00.000Z");
    assert.equal(windowStart("7d", now), "2026-12-04T12:00:00.000Z");
    assert.equal(windowStart("30d", now), "2026-11-11T12:00:00.000Z");
    assert.equal(windowStart("90d", now), "2026-09-12T12:00:00.000Z");
    assert.equal(windowStart("all", now), undefined);
  });

  it("knows its own windows, and only those", () => {
    assert.ok(AUDIT_WINDOWS.every((value) => isAuditWindow(value) && WINDOW_LABELS[value].length > 0));
    assert.equal(isAuditWindow("1y"), false);
  });
});

describe("the query", () => {
  it("asks for the page alone when nothing narrows it", () => {
    assert.deepEqual(auditQuery(every, 1, 50, now), { page: 1, pageSize: 50 });
  });

  it("names only the filters chosen, the search trimmed", () => {
    assert.deepEqual(
      auditQuery({ search: "  10.0.0.7 ", action: "signin.failed", outcome: "failed", window: "24h" }, 3, 25, now),
      { page: 3, pageSize: 25, from: "2026-12-10T12:00:00.000Z", action: "signin.failed", outcome: "failed", q: "10.0.0.7" },
    );
    assert.deepEqual(auditQuery({ ...every, search: "   " }, 1, 50, now), { page: 1, pageSize: 50 });
  });
});

describe("an empty table", () => {
  it("says how the search matches when one is typed", () => {
    const message = emptyMessage({ ...every, search: " alice ", window: "30d" });
    assert.match(message, /^No event in the last 30 days holds "alice"\./);
    assert.match(message, /anywhere in the action, the person, the account/);
  });

  it("says the window is empty, or holds nothing of the kind chosen", () => {
    assert.equal(emptyMessage({ ...every, window: "7d" }), "No event in the last 7 days.");
    assert.equal(emptyMessage({ ...every, outcome: "failed" }), "No event of this kind in the audit.");
  });
});
