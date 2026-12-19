---
id: wiki-password-sign-in-is-break-glass-with-entra
title: "While Entra signs people in, password sign-in is the break-glass account's alone"
type: decision
summary: "Why a password signs in only the initial admin while Entra single sign-on is on, why that is the default, and why a refusal comes after the password check."
keywords:
  - break-glass
  - password sign-in
  - local accounts
  - Auth:LocalSignIn
  - entra single sign-on
  - initial admin
  - why default on
  - rejected alternatives
sourceRefs:
  - src/SqlFlow.ControlPlane/Configuration/ControlPlaneOptions.cs
  - src/SqlFlow.ControlPlane/Api/AuthEndpoints.cs
  - src/SqlFlow.ControlPlane/Api/UserEndpoints.cs
  - gui/src/auth/LoginPage.tsx
referenceRefs:
  - concept-authentication-and-identity
  - concept-control-plane
related:
  - wiki-roles-from-entra-app-roles
updated: 2026-12-11
---

# While Entra signs people in, password sign-in is the break-glass account's alone

## The gap

With Microsoft Entra ID single sign-on on, every local account still signed in with a password, and an admin could
create more. Such a sign-in is outside whatever the organization requires of a Microsoft sign-in (its multi-factor
authentication, its Conditional Access, the removal of a person who leaves), so each local account was a second way in
that those controls never see.

What was built is documented in `concept-authentication-and-identity`; this page records why it is shaped this way.

## What was chosen, and what was rejected

Two answers were put to the human:

- **Break-glass only (chosen).** While Entra is on, only the initial admin, the account `Bootstrap:AdminUsername` names,
  signs in with a password, and no other account is created with one or given one (409). One account stays for when
  Microsoft's sign-in cannot be used, with the password `Bootstrap:AdminPasswordReference` seeds, a vault secret in a
  deployment. A setting reopens password sign-in for a deployment that needs local accounts
  (`ControlPlane:Auth:LocalSignIn: all`).
- **The same setting, off by default (rejected).** Today's behaviour unless a deployment turns it on. Every deployment
  would have to remember the setting, and one that did not would keep the second way in.

So the setting has no default value of its own: unset, it is `breakGlass` while Entra single sign-on is on and `all`
otherwise. A deployment that signs people in with Microsoft needs no setting for it, and one without Entra keeps its
local accounts as before.

## How a refusal reads

- **After the password, never before.** Every sign-in verifies exactly one hash, a real one or a decoy, so whether a
  name exists is not readable from the timing. Only once the password is proved is another local account refused, with
  403 "Sign in with Microsoft"; a wrong password gets the usual 401. A guess learns nothing about which accounts exist.
- **The same words for every refusal.** While password sign-in is break-glass only, every refused attempt, a wrong
  password included, carries one detail that names no account, so a refusal never says which name is the break-glass
  account's.
- **Where everyone else goes.** The login page leads with "Sign in with Microsoft" and keeps the password form behind
  an "Administrator: break-glass sign-in" expander; the Users page shows Create user disabled; the command line's
  password sign-in and the device approval page say where everyone else signs in.

## Upgrading

A deployment with Entra on loses password sign-in for every local account but the initial admin's. One that relies on
local accounts sets `ControlPlane:Auth:LocalSignIn: all`. The initial admin keeps its admin role, which is a local
account's and not decided by Entra ([wiki-roles-from-entra-app-roles](roles-from-entra-app-roles.md)).
