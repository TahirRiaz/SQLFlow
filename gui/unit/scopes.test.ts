// What the GUI offers a session: each scope is read from the session's own scopes, as the control plane's policies read
// them from its token, and a page that leaves an action out says which roles carry it.

import assert from "node:assert/strict";
import { describe, it } from "node:test";
import { holdsScope, scopeNeeded, whoHolds } from "../src/auth/scopes.ts";

describe("holdsScope", () => {
  it("grants a viewer reading and nothing else", () => {
    const viewer = ["read"];
    assert.equal(holdsScope(viewer, "read"), true);
    assert.equal(holdsScope(viewer, "operate"), false);
    assert.equal(holdsScope(viewer, "author"), false);
    assert.equal(holdsScope(viewer, "admin"), false);
  });

  it("grants an operator running and authoring, but not administration", () => {
    const operator = ["read", "operate", "author"];
    assert.equal(holdsScope(operator, "operate"), true);
    assert.equal(holdsScope(operator, "author"), true);
    assert.equal(holdsScope(operator, "admin"), false);
  });

  it("grants a session no scope it does not hold, and nothing without a session", () => {
    assert.equal(holdsScope(["operate"], "read"), false);
    assert.equal(holdsScope([], "read"), false);
    assert.equal(holdsScope(null, "read"), false);
    assert.equal(holdsScope(undefined, "read"), false);
  });
});

describe("whoHolds", () => {
  it("names the built-in roles carrying each scope", () => {
    assert.equal(whoHolds("read"), "every role");
    assert.equal(whoHolds("operate"), "the operator and admin roles");
    assert.equal(whoHolds("author"), "the operator and admin roles");
    assert.equal(whoHolds("admin"), "the admin role");
    assert.equal(whoHolds("node"), "the roles granting the node scope");
  });
});

describe("scopeNeeded", () => {
  it("says what takes the scope and who holds it", () => {
    assert.equal(
      scopeNeeded("Starting a fire", "operate"),
      "Starting a fire takes the operate scope, held by the operator and admin roles.",
    );
    assert.equal(scopeNeeded("Registering a source", "admin"), "Registering a source takes the admin scope, held by the admin role.");
  });
});
