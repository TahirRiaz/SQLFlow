---
id: wiki-roles-from-entra-app-roles
title: "Each role reaches what its scopes allow, and an Entra user's role is the app role Entra assigns them"
type: decision
summary: "Why every policy now checks its scope, why an Entra user's role comes from the roles claim at each sign-in, and why no mapped role means viewer."
keywords:
  - entra app roles
  - roles claim
  - role mapping
  - scopes
  - viewer read-only
  - why not edit roles in the product
  - operator by default
  - least privilege
  - repository sources admin
  - rejected alternatives
sourceRefs:
  - src/SqlFlow.ControlPlane/Configuration/ControlPlaneOptions.cs
  - src/SqlFlow.ControlPlane/Api/AuthEndpoints.cs
  - src/SqlFlow.ControlPlane/Api/UserEndpoints.cs
  - src/SqlFlow.ControlPlane/Security/ScopeAuthorization.cs
  - src/SqlFlow.ControlPlane/Hosting/ControlPlaneHost.cs
  - src/SqlFlow.ControlPlane/Api/RepoSourceEndpoints.cs
  - src/SqlFlow.ControlPlane/Background/BootstrapProvisioningService.cs
  - src/SqlFlow.Catalog/UserStore.cs
  - gui/src/auth/AuthContext.tsx
referenceRefs:
  - concept-authentication-and-identity
  - concept-control-plane
related:
  - wiki-password-sign-in-is-break-glass-with-entra
  - wiki-sessions-and-tokens-follow-their-account
  - wiki-ai-clients-start-nothing-destructive
updated: 2026-12-11
---

# Each role reaches what its scopes allow, and an Entra user's role is the app role Entra assigns them

## The gap

Every policy of the control plane's API was named after a scope, but `read`, `operate` and `author` asked only for a
signed-in principal; `admin` alone checked its scope. Every Entra user was created as a viewer, yet a viewer could run
flows, remove what earlier runs wrote and register repository sources, and the GUI offered every non-admin action to
everyone. The role a person held said nothing about what they could do.

What was built is documented in `concept-authentication-and-identity`; this page records why it is shaped this way.

## Each policy checks its scope

A role grants scopes, seeded at bootstrap: a viewer `read`; an operator `read operate author`; an admin
`read operate author admin node`. Each policy now requires its scope (`ScopeRequirement`), and a refusal answers 403
"Scope required" naming the scope the route needs and the ones the credential carries, so the person refused knows
what to ask for. The GUI's `hasScope` reads the session's own scopes and leaves out an action the role lacks, rather
than offering what the API would refuse.

Two kinds of route moved to the admin group:

- **Registering, editing and removing a repository source, and deleting a repository** (which drops its source):
  which sources are registered decides which code reaches the catalog, and so what the estate runs.
- **Discovering a remote's flows, checking access to a remote, and checking the host's GitHub App:** each reaches an
  address the request names with a credential the request names, and so spends the deployment's git credentials.

Syncing a registered source stays `operate`, so a person and the MCP server's sync tool keep syncing. Trigger requests
got a policy of their own that admits `operate` or an external trigger's credential, which carries no scope.

## Where an Entra user's role comes from

Once roles were enforced, an Entra user's role had to come from somewhere. Three answers were put to the human:

- **Entra app roles (chosen).** The registration carries `SqlFlow.Viewer`, `SqlFlow.Operator` and `SqlFlow.Admin`, and
  each sign-in takes the role from the ID token's `roles` claim, so the organization manages access with its own groups,
  in the directory where it already decides who has what. A person with no app role is a viewer, and a role edited in
  the product applies to local accounts alone.
- **Operator by default (rejected).** New single sign-on users would become operators and existing viewers would be
  migrated to operator, so nothing changed for current users, with viewer a read-only role an admin assigns in the
  product. Every signed-in person would still run and remove, which was the gap.
- **Viewer by default, promoted in the product (rejected).** Least privilege inside the product: every single sign-on
  user read-only until an admin promotes them. Who may operate would then be kept in the product's own table, apart
  from the groups the organization manages access with.

## How the claim becomes a role

- **A mapping, not fixed names.** `ControlPlane:AzureAd:RoleMapping` maps app role values to roles, `SqlFlow.Admin`,
  `SqlFlow.Operator` and `SqlFlow.Viewer` by default. Configured entries add to these or remap them, so a registration
  whose roles already carry other values keeps them; a value mapped to anything but `admin`, `operator` or `viewer`
  stops the start.
- **The highest mapped role wins** (admin, then operator, then viewer). A person in several groups holds every role
  Entra assigns them, and gets what the most trusted one grants.
- **No mapped role is a viewer** (`AzureAd:DefaultRole`). `SqlFlow.User`, the one app role registrations carried
  before, is not mapped, so its existing assignments keep signing people in, with the default role.
- **Applied at every sign-in, and at a roll that brings a fresh ID token.** The exchange sets the role each time, and a
  GUI session's renewal may carry a new ID token of the same account (the GUI asks Microsoft's library for one silently),
  so a change in Entra reaches a rolling session without a new sign-in. A roll without one keeps the role the last
  sign-in gave; so does a device token, which rolls without one.
- **Not edited in the product.** `POST /users/{id}/role` answers 409 "Role comes from Microsoft Entra ID" for an Entra
  user. Every sign-in sets the role again, so an edit made in the product would last only until the next one, while the
  directory would say something else in between. A role change is logged with the app roles behind it.

## Upgrading

At their next sign-in, every Entra user takes the role their app roles map to, and anyone holding none becomes a
viewer, including a person an admin had promoted in the product. A deployment assigns the roles before upgrading; the
break-glass account ([wiki-password-sign-in-is-break-glass-with-entra](password-sign-in-is-break-glass-with-entra.md))
keeps administering in the meantime.
