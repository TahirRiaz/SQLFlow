---
id: concept-access-audit
title: "Access audit: who signed in, from where, and who changed whose access"
type: concept
summary: "Sign-ins and refusals, tokens, device approvals, user changes and configured credentials, each kept as one event admins read, removed after 400 days by default."
keywords:
  - access audit
  - audit trail
  - audit log
  - sign-in history
  - failed sign-in
  - lockout
  - token created
  - token revoked
  - device approved
  - role changed
  - user deleted
  - AccessAuditEvent
  - AccessAuditStore
  - ControlPlane:AccessAudit:RetentionDays
related:
  - concept-authentication-and-identity
  - concept-maintenance
  - concept-control-plane
  - concept-external-triggers
sourceRefs:
  - src/SqlFlow.Catalog/CatalogEntities.cs
  - src/SqlFlow.Catalog/CatalogDbContext.cs
  - src/SqlFlow.Catalog/AccessAuditStore.cs
  - src/SqlFlow.Catalog/Migrations/20261211112616_AccessAudit.cs
  - src/SqlFlow.ControlPlane/Security/AccessAudit.cs
  - src/SqlFlow.ControlPlane/Api/AccessAuditEndpoints.cs
  - src/SqlFlow.ControlPlane/Api/AuthEndpoints.cs
  - src/SqlFlow.ControlPlane/Api/MeEndpoints.cs
  - src/SqlFlow.ControlPlane/Api/UserEndpoints.cs
  - src/SqlFlow.ControlPlane/Api/ExternalTriggerEndpoints.cs
  - src/SqlFlow.ControlPlane/Background/BootstrapProvisioningService.cs
  - src/SqlFlow.ControlPlane/Maintenance/MaintenanceRunner.cs
  - src/SqlFlow.ControlPlane/Maintenance/CatalogStorageContributor.cs
  - src/SqlFlow.ControlPlane/Configuration/ControlPlaneOptions.cs
  - gui/src/features/access-audit/AccessAuditPage.tsx
  - gui/src/features/access-audit/accessAudit.ts
  - gui/src/layout/nav.ts
---

# Access audit

The access audit answers the questions a security review asks of the control plane: who signed in, when, from which
address and how; which sign-ins were refused and why; who minted or revoked a token; and who changed whose role, password
or account. Each of those is one event in `catalog.AccessAuditEvent`, written as the action ends. It is kept apart from
the activity traces (`catalog.ActivityEvent`), which hold only a subject's last few attempts: an event stays until the
audit's own retention removes it (below).

Before it, the catalog held only the latest of each: a user's last sign-in time, and a token's created, last-used and
revoked times.

## What is recorded

| Action | Written when | Actor | Subject | Method |
| --- | --- | --- | --- | --- |
| `signin.succeeded` | A session or token is issued: a password sign-in (`POST /auth/login`), an Entra ID exchange (`/auth/exchange`), the bootstrap secret (`/auth/token`), or a device's token once its sign-in was approved (`/auth/device/token`) | The account signed in (the bootstrap token's subject) | The same account | `password`, `entra`, `bootstrap`, `device` |
| `signin.failed` | A sign-in is refused: a wrong password, an unknown, deactivated or single sign-on account, an Entra token that did not validate, a deactivated or conflicting Entra account, a role that is not provisioned, a wrong bootstrap secret | The username attempted (none for an Entra token that did not validate) | The same | as above |
| `signin.locked` | A password sign-in is refused unheard because the account and address failed too often ([Local login](authentication-and-identity.md#local-login)) | The username attempted | The same | `password` |
| `token.created` | A personal access token is minted (`POST /me/tokens`) | The owner | The token's id | how the owner signed in |
| `token.revoked` | A personal access token is revoked (`DELETE /me/tokens/{id}`), or refused because no active token of the caller has the id; or the configuration stops setting a node credential and the control plane revokes it | The owner, or `configuration` | The token's id, or `node credential` | how the owner signed in, or `configuration` |
| `device.approved` | A device's sign-in is approved from a browser session, or the approval is refused (an unknown or expired code, no scope in common) | The approver | The approver, whose identity the device takes | how the approver signed in |
| `device.denied` | A device's sign-in is denied, or the denial is refused (an unknown or expired code) | The person denying | The same | as above |
| `user.created` | An admin creates a local user, or a first Entra ID sign-in provisions one | The admin, or the new user | The new username | as above, or `entra` |
| `user.role-changed` | An admin changes a user's role | The admin | The username | how the admin signed in |
| `user.activated`, `user.deactivated` | An admin activates or deactivates a user | The admin | The username | as above |
| `user.password-set` | An admin sets a local user's password | The admin | The username | as above |
| `user.profile-changed` | An admin changes a user's sign-in name, display name or email | The admin | The username before the change | as above |
| `user.deleted` | An admin deletes a user | The admin | The username | as above |
| `node-credential.provisioned` | A start of the control plane issues the node credential its configuration names, takes it back into service, or rotates it | `configuration` | The token's display prefix | `configuration` |
| `trigger.exchanged` | An external trigger exchanges its proof for its credential (`/auth/trigger/github`, `/auth/trigger/key`), or the exchange is refused (a token or key that is not valid, a job no trigger trusts) | `trigger:<name>`, or the GitHub job refused | The trigger's name; when refused, the name asked for, or none | `trigger` |

A user change the store refuses (the only active admin, an unknown role, a name in use, an SSO account's password) is
written with the outcome `failed` and the reason as its detail, as is a change to a user id that does not exist. A request
refused before it reaches the store (a missing field, a password too short) and every read are not written, and neither is
a session renewal (`POST /auth/renew`): one event per sign-in is enough.

The method of a signed-in caller is read from the credential it presented: `pat` for a personal access token, `trigger`
for an external trigger's credential, `session` for a token a sign-in issued (password, Entra ID or a device), and
`bootstrap` for the bootstrap secret's token, which names no user account.

## What an event holds

| Column | Holds |
| --- | --- |
| `Id` | The append-only identity, the clustered key |
| `OccurredUtc` | When the action ended (UTC) |
| `Action` | The code above (`nvarchar(64)`) |
| `Outcome` | `succeeded` or `failed` |
| `Actor` | Who did it (`nvarchar(256)`); null when nobody can be named |
| `Subject` | What it acted on (`nvarchar(256)`) |
| `Method` | How the actor proved who they are (`nvarchar(32)`) |
| `ClientIp` | The address the request came from; behind an ingress, the forwarded address when `ControlPlane:Proxy` trusts it ([Authentication](authentication-and-identity.md#configuration-touchpoints)); null for an event no request made |
| `UserAgent` | The request's user agent, cut to 512 characters |
| `Detail` | A short description (at most 1,000 characters): the role and scopes a sign-in got, why one was refused, the role before and after, a token's name, display prefix, scopes and expiry |

No event holds a secret. A token is named by its id or its display prefix, never its value. Every text is trimmed and its
line breaks made spaces, and the actor, the subject and the detail pass through the same redaction as a stored error (a
connection string's password, a GitHub token) before they are written. A refused password sign-in records why it was
refused (no such account, the account is deactivated, wrong password) for the admin reading the audit, while the caller is
told only that the username or password is invalid.

## Writing never fails the request

An event is written on a catalog context of its own, after the action it records, and is given 10 seconds. A write that
fails or takes longer is logged at error level with everything the row would have held (action, outcome, actor, subject,
method, address and detail, redacted) and the request goes on: a sign-in that succeeded stays signed in while the catalog
is unreachable. The request's own cancellation is not followed, so a caller that hangs up after signing in is still
recorded.

## Reading it

**Admin > Access audit** (`/access-audit`, admin only) lists the events newest first, a page at a time like every list:
when, the action with how it ended (a green check or a red cross), who did it, on what, how they proved who they are, the
address (the user agent on hover) and the detail. The search finds its text anywhere in an event but its time; the action,
the outcome and the time window (the last 24 hours, 7, 30 or 90 days, or everything kept; the last 7 days at first) narrow
it further, and the pager counts what they leave. The page remembers its filters, and the search waits for a pause in
typing.

The page reads `GET /api/v1/access-audit` (policy `admin`), which answers a page of events, newest first:

| Parameter | Narrows to |
| --- | --- |
| `from`, `to` | Events at or after `from` and before `to` (an instant without an offset is UTC); 400 when `to` is not after `from` |
| `actor` | Events this actor did, matched exactly without regard to case |
| `subject` | Events on this subject (an account's history, or a token's) |
| `action` | Events of one action code |
| `outcome` | `succeeded` or `failed` |
| `q` | Events whose action, actor, subject, method, address, user agent or detail holds the text |
| `page`, `pageSize` | The page, from 1, and its size (50 by default, at most 200) |

The answer is the paged envelope every list route uses (`items`, `page`, `pageSize`, `total`), each item an event with the
columns above (`occurredUtc`, `action`, `outcome`, `actor`, `subject`, `method`, `clientIp`, `userAgent`, `detail`).

```bash
# Every refused sign-in of one account in December.
curl -s "https://sqlflow.example.com/api/v1/access-audit?subject=ops.lead&outcome=failed&from=2026-12-01T00:00:00Z&to=2027-01-01T00:00:00Z" \
  -H "Authorization: Bearer $TOKEN"
```

## Retention

`ControlPlane:AccessAudit:RetentionDays` (400 by default, 0 to 36,500) is how long an event stays: the Maintenance page's
automatic cleanup removes the events older than that on each pass, 5,000 to a statement, and logs a pass that removed
something or failed in the cleanup log under the area `sqlflow.access-audit`, naming the setting as the one that asked
([Maintenance](maintenance.md#the-automatic-cleanup)). 0 keeps every event. With `ControlPlane:Maintenance:Enabled` off,
nothing removes them.

The retention is configuration rather than a limit an admin sets on the Maintenance page, where the area is listed as kept:
the people the audit watches cannot shorten it from the GUI.

## In the database

`catalog.AccessAuditEvent` is clustered on its identity, so every write appends. Four indexes serve the reads: one on
`OccurredUtc` (the time window, and the retention's deletes), and one each on `Actor`, `Subject` and `Action` followed by
`OccurredUtc`, so one person's, one account's or one action's events are read newest first. The migration `AccessAudit`
creates the table.
