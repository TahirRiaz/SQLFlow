// Tokens for the APIs a module reaches on the signed-in person's behalf (src/auth/entraAccess.ts): which answers from
// Entra are relayed to the page waiting in a hidden frame, which are a redirect for a token coming home, what such a
// redirect carries there and back, and what each failure to get a token means.

import assert from "node:assert/strict";
import { describe, it } from "node:test";
import {
  EntraAccessError,
  encodeEntraAccessState,
  entraAccessMessage,
  entraAccessReason,
  holdEntraAccessAnswer,
  isRelayedEntraAnswer,
  noteEntraAccessFailure,
  readEntraAnswer,
  takeEntraAccessAnswer,
  takeEntraAccessFailure,
} from "../src/auth/entraAccess.ts";

/** The state MSAL writes: base64 of its own `{ id, meta }`, then `|` and the GUI's state when it gave one. */
function msalState(interactionType: string | null, userState?: string, urlSafe = false): string {
  const library = JSON.stringify(interactionType === null ? { id: "1" } : { id: "1", meta: { interactionType } });
  let encoded = Buffer.from(library, "utf-8").toString("base64");
  if (urlSafe) {
    encoded = encoded.replace(/\+/g, "-").replace(/\//g, "_").replace(/=+$/, "");
  }

  return userState === undefined ? encoded : `${encoded}|${userState}`;
}

/** An answer in an address part, as Entra writes it: the code (or the error) and the state, URL-encoded. */
function answer(prefix: "#" | "?", state: string, error = false): string {
  const params = new URLSearchParams(error ? { error: "interaction_required", state } : { code: "0.AXk", state });
  return `${prefix}${params.toString()}`;
}

describe("readEntraAnswer", () => {
  it("reads a visit, with no fragment or query or with ones of the GUI's own, as no answer", () => {
    assert.equal(readEntraAnswer("", ""), null);
    assert.equal(readEntraAnswer("#", "?"), null);
    assert.equal(readEntraAnswer("", "?status=failed&id=x"), null);
    assert.equal(readEntraAnswer("#code=abc", ""), null);
  });

  it("reads how MSAL sent the request from the state it wrote", () => {
    assert.equal(readEntraAnswer(answer("#", msalState("silent")), "")?.interaction, "silent");
    assert.equal(readEntraAnswer(answer("#", msalState("popup")), "")?.interaction, "popup");
    assert.equal(readEntraAnswer(answer("#", msalState("redirect")), "")?.interaction, "redirect");
  });

  it("reads MSAL's state written base64url, without padding", () => {
    assert.equal(readEntraAnswer(answer("#", msalState("silent", undefined, true)), "")?.interaction, "silent");
  });

  it("reads an answer in the query as well as in the fragment, and says which", () => {
    const inQuery = readEntraAnswer("", answer("?", msalState("silent")));
    assert.equal(inQuery?.interaction, "silent");
    assert.equal(inQuery?.inFragment, false);
    assert.equal(readEntraAnswer(answer("#", msalState("silent")), "")?.inFragment, true);
  });

  it("reads an error answer as an answer", () => {
    assert.equal(readEntraAnswer(answer("#", msalState("silent"), true), "")?.interaction, "silent");
  });

  it("leaves the interaction unknown when the state is not MSAL's", () => {
    assert.equal(readEntraAnswer(answer("#", "not-base64!"), "")?.interaction, null);
    assert.equal(readEntraAnswer(answer("#", Buffer.from("[1]").toString("base64")), "")?.interaction, null);
    assert.equal(readEntraAnswer(answer("#", msalState("elsewhere")), "")?.interaction, null);
  });

  it("reads a redirect for a token with the address it goes back to", () => {
    const read = readEntraAnswer(answer("#", msalState("redirect", encodeEntraAccessState("/runs?status=failed"))), "");
    assert.deepEqual(read?.access, { purpose: "access", returnTo: "/runs?status=failed" });
  });

  it("reads a sign-in's state as no redirect for a token", () => {
    const signIn = JSON.stringify({ remember: true, returnTo: "/runs" });
    assert.equal(readEntraAnswer(answer("#", msalState("redirect", signIn)), "")?.access, null);
    assert.equal(readEntraAnswer(answer("#", msalState("redirect")), "")?.access, null);
    assert.equal(readEntraAnswer(answer("#", msalState("redirect", "{not json")), "")?.access, null);
  });

  it("never sends a redirect for a token anywhere but a path of the GUI's own", () => {
    const foreign = JSON.stringify({ purpose: "access", returnTo: "https://elsewhere.example.com/" });
    assert.equal(readEntraAnswer(answer("#", msalState("redirect", foreign)), "")?.access?.returnTo, "/");
    const protocolRelative = JSON.stringify({ purpose: "access", returnTo: "//elsewhere.example.com/" });
    assert.equal(readEntraAnswer(answer("#", msalState("redirect", protocolRelative)), "")?.access?.returnTo, "/");
  });
});

describe("isRelayedEntraAnswer", () => {
  it("relays an answer to a silent or popup request, framed or not", () => {
    assert.equal(isRelayedEntraAnswer(readEntraAnswer(answer("#", msalState("silent")), ""), true), true);
    assert.equal(isRelayedEntraAnswer(readEntraAnswer(answer("#", msalState("popup")), ""), false), true);
  });

  it("never relays a redirect's answer, which the tab itself finishes", () => {
    assert.equal(isRelayedEntraAnswer(readEntraAnswer(answer("#", msalState("redirect")), ""), true), false);
    assert.equal(isRelayedEntraAnswer(readEntraAnswer(answer("#", msalState("redirect")), ""), false), false);
  });

  it("relays an answer whose state cannot be read only in a frame", () => {
    const unread = readEntraAnswer(answer("#", "opaque"), "");
    assert.equal(isRelayedEntraAnswer(unread, true), true);
    assert.equal(isRelayedEntraAnswer(unread, false), false);
  });

  it("relays nothing for a visit", () => {
    assert.equal(isRelayedEntraAnswer(null, true), false);
  });
});

describe("encodeEntraAccessState", () => {
  it("writes the purpose and the address, and keeps the address to the GUI's own paths", () => {
    assert.deepEqual(JSON.parse(encodeEntraAccessState("/pipelines/1")), { purpose: "access", returnTo: "/pipelines/1" });
    assert.deepEqual(JSON.parse(encodeEntraAccessState("https://x.example.com")), { purpose: "access", returnTo: "/" });
  });
});

describe("held answers and failures", () => {
  it("hands a held answer over once", () => {
    holdEntraAccessAnswer("#code=a&state=b");
    assert.equal(takeEntraAccessAnswer(), "#code=a&state=b");
    assert.equal(takeEntraAccessAnswer(), null);
  });

  it("hands a noted failure over once, as an EntraAccessError whatever was thrown", () => {
    noteEntraAccessFailure(new Error("declined"));
    const failure = takeEntraAccessFailure();
    assert.ok(failure instanceof EntraAccessError);
    assert.equal(failure.reason, "failed");
    assert.equal(failure.message, "declined");
    assert.equal(takeEntraAccessFailure(), null);

    const refused = new EntraAccessError("refused", "no permission", "invalid_resource");
    noteEntraAccessFailure(refused);
    assert.equal(takeEntraAccessFailure(), refused);
  });
});

describe("entraAccessReason", () => {
  it("reads MSAL's interaction codes as a sign-in Microsoft needs", () => {
    for (const code of ["interaction_required", "consent_required", "login_required", "no_tokens_found", "monitor_window_timeout"]) {
      assert.equal(entraAccessReason(code, ""), "sign-in-needed", code);
    }
  });

  it("reads Entra's numbers for consent and a stale session as a sign-in Microsoft needs", () => {
    assert.equal(entraAccessReason("invalid_grant", "AADSTS65001: The user or administrator has not consented"), "sign-in-needed");
    assert.equal(entraAccessReason("invalid_grant", "AADSTS700082: The refresh token has expired due to inactivity"), "sign-in-needed");
  });

  it("reads a permission the app registration lacks as refused, whatever MSAL's code", () => {
    assert.equal(entraAccessReason("invalid_grant", "AADSTS650057: Invalid resource"), "refused");
    assert.equal(entraAccessReason("interaction_required", "AADSTS500011: The resource principal was not found"), "refused");
    assert.equal(entraAccessReason("invalid_resource", "anything"), "refused");
  });

  it("reads anything else as a failure to try again", () => {
    assert.equal(entraAccessReason("network_error", "Network request failed"), "failed");
  });
});

describe("entraAccessMessage", () => {
  it("names the code a refusal came with, and who must act", () => {
    const said = entraAccessMessage("refused", "invalid_grant", "AADSTS650057: Invalid resource");
    assert.match(said, /invalid_grant: AADSTS650057/);
    assert.match(said, /administrator/);
  });

  it("passes an unavailable reason's own words on", () => {
    assert.equal(entraAccessMessage("unavailable", null, "This page is hosted."), "This page is hosted.");
  });
});
