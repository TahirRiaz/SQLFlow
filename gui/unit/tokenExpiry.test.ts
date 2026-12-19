// The token form's expiry choices: nothing longer than the control plane allows, the longest allowed offered when it is
// not a usual choice, "No expiry" only where there is no limit, and a default of 90 days or the longest allowed.

import assert from "node:assert/strict";
import { describe, it } from "node:test";
import { defaultExpiry, effectiveExpiry, expiryOptions } from "../src/features/tokens/tokenExpiry.ts";

const days = (maxTokenDays: number | undefined) => expiryOptions(maxTokenDays).map((option) => option.days);

describe("expiry choices", () => {
  it("offers up to a year and no never-expiring token under the default limit", () => {
    assert.deepEqual(days(365), [30, 60, 90, 365]);
  });

  it("offers no expiry only where there is no limit, or the control plane predates the setting", () => {
    assert.deepEqual(days(0), [null, 30, 60, 90, 365]);
    assert.deepEqual(days(undefined), [null, 30, 60, 90, 365]);
    assert.equal(expiryOptions(0)[0]?.label, "No expiry");
  });

  it("offers the longest allowed when it is not a usual choice, and nothing past it", () => {
    assert.deepEqual(days(180), [30, 60, 90, 180]);
    assert.equal(expiryOptions(180).at(-1)?.label, "180 days, the longest allowed");
    assert.deepEqual(days(14), [14]);
  });
});

describe("the expiry a new token starts with", () => {
  it("is 90 days when offered", () => {
    assert.equal(defaultExpiry(expiryOptions(365)), 90);
    assert.equal(defaultExpiry(expiryOptions(0)), 90);
  });

  it("is the longest allowed when 90 days is past the limit", () => {
    assert.equal(defaultExpiry(expiryOptions(60)), 60);
    assert.equal(defaultExpiry(expiryOptions(14)), 14);
  });

  it("keeps a pick the choices still offer and drops one they no longer do", () => {
    assert.equal(effectiveExpiry(365, expiryOptions(365)), 365);
    assert.equal(effectiveExpiry(null, expiryOptions(0)), null);
    assert.equal(effectiveExpiry(null, expiryOptions(365)), 90);
    assert.equal(effectiveExpiry(365, expiryOptions(60)), 60);
    assert.equal(effectiveExpiry(undefined, expiryOptions(365)), 90);
  });
});
