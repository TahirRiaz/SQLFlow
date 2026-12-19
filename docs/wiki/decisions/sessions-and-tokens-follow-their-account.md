---
id: wiki-sessions-and-tokens-follow-their-account
title: "A session acts with its account as it stands at every request, and a personal access token lives at most a year"
type: decision
summary: "Why a session token is held to its account at every request as a personal access token is, and why a token's life is bounded by a setting."
keywords:
  - session token
  - personal access token
  - deactivation
  - demotion
  - revocation window
  - MaxTokenDays
  - token expiry
  - no expiry
  - SessionAccountValidation
sourceRefs:
  - src/SqlFlow.ControlPlane/Security/SessionAccountValidation.cs
  - src/SqlFlow.ControlPlane/Security/PersonalAccessTokenHandler.cs
  - src/SqlFlow.ControlPlane/Hosting/ControlPlaneHost.cs
  - src/SqlFlow.Catalog/UserStore.cs
  - src/SqlFlow.ControlPlane/Api/MeEndpoints.cs
  - src/SqlFlow.ControlPlane/Configuration/ControlPlaneOptions.cs
  - gui/src/features/tokens/tokenExpiry.ts
referenceRefs:
  - concept-authentication-and-identity
  - concept-control-plane
  - cli-control-plane
related:
  - wiki-roles-from-entra-app-roles
updated: 2026-12-11
---

# A session acts with its account as it stands at every request, and a personal access token lives at most a year

## Two windows

Two credentials outlived the authority behind them.

- **A session token** (a sign-in, a device grant, an assistant run's delegation) was checked against its account only
  when it rolled. A local account an admin deactivated or demoted kept everything its token was issued with for up to
  `AccessTokenMinutes`, twelve hours by default.
- **A personal access token** could be made to never expire, and the GUI's token form offered exactly that by default.
  A token copied from a person's machine could work for ever.

What was built is documented in `concept-authentication-and-identity`; this page records why it is shaped this way.

## One rule for both kinds of token

A personal access token was already held to its owner at every request: the effective scopes are the token's cap
intersected with the owner's current role, and an inactive owner disables every token they hold. A session token now
follows the same rule (`SessionAccountValidation`, the JWT bearer scheme's `OnTokenValidated`):

- A token carrying a user id is read against that account (`UserStore.FindActiveAccountAsync`): active, with a role that
  exists, and that role's scopes. Removed, deactivated or left without a role, the request is refused with 401, with
  the same words whatever the reason, as for a personal access token.
- Otherwise the token keeps only the scopes the account's role grants now, and names that role. A demotion applies at the
  account's next request.
- A promotion waits for the next roll, as it always has: a token never gains a scope it was not issued with.
- A token with no user (the bootstrap token, a worker's credential, an external trigger's) is taken as issued; there is
  no account to follow.

The cost is one read by the account's key for each request a session makes, the read a personal access token already
paid. A shorter `AccessTokenMinutes` narrows the window without closing it: a deactivated account acts until its token
lapses.

## A bound on a token's life

`ControlPlane:Auth:MaxTokenDays`, 365 by default, bounds every personal access token made from then on:

- **Longer is refused.** A request for more days answers 400, naming the setting.
- **None given means the longest allowed.** A token asked for with no expiry gets the limit rather than a refusal, so a
  client that sends none (`sqlflow login --no-expiry`, an older GUI) keeps working, bounded.
- **0 restores tokens that never expire**, for a deployment that needs them; an expiry is then still at most a decade.
- **Tokens made before keep their expiry.** A limit that expired existing tokens at an upgrade would stop the
  automation using them without warning. A token the control plane's configuration sets, a node's, is set there.

`GET /auth/providers` says the limit, so the Access tokens page offers only expiries the control plane accepts, and
starts at 90 days instead of offering no expiry first.

## What stayed

The token a person's command line, MCP server and VS Code extension share stays in one file on their machine
(`~/.sqlflow/credentials.json`), protected by file permissions: mode 600 on Unix, the user profile's access list on
Windows. A token copied from it works until it expires or is
revoked: the bound and revocation limit that risk, and this decision does not remove it.
