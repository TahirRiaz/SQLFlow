---
id: wiki-ai-clients-start-nothing-destructive
title: "An AI client starts nothing that destroys what earlier runs wrote, and a schedule still fires for it"
type: decision
summary: "Why the MCP server marks every call, why a marked call is refused a destructive run or route, and why a schedule's fire is never refused."
keywords:
  - ai client
  - prompt injection
  - surface marker
  - X-SqlFlow-Surface
  - destructive operation
  - FlowKindOperation.Destructive
  - run_schedule
  - why schedules are not fenced
  - rejected alternatives
sourceRefs:
  - src/SqlFlow.Core/Runs/FlowKindOperation.cs
  - src/SqlFlow.ControlPlane/Security/DestructiveOperations.cs
  - src/SqlFlow.ControlPlane/Security/AssistantDelegation.cs
  - src/SqlFlow.ControlPlane/Api/AssistantScope.cs
  - src/SqlFlow.ControlPlane/Api/RunTriggerEndpoints.cs
  - src/SqlFlow.ControlPlane/Api/ScheduleEndpoints.cs
  - src/SqlFlow.ControlPlane/Background/ScheduleFire.cs
  - tools/sqlflow-mcp/src/control_plane.rs
  - tools/sqlflow-mcp/src/server.rs
referenceRefs:
  - concept-authentication-and-identity
  - flow-schedule
related:
  - wiki-the-mcp-server-is-the-assistants-one-definition
  - wiki-roles-from-entra-app-roles
updated: 2026-12-11
---

# An AI client starts nothing that destroys what earlier runs wrote, and a schedule still fires for it

## The gap

An AI client acts with a person's credential. A coding assistant connected to the MCP server holds the person's own
token, and a model can be steered by text it reads: a file, a record, a page it fetched. The assistant fence of
[wiki-the-mcp-server-is-the-assistants-one-definition](the-mcp-server-is-the-assistants-one-definition.md) bounded an
assistant run, but a person's own assistant had nothing between it and an operation that removes or reverses what
earlier runs wrote. A role cannot tell the two apart: the call carries the person's role either way.

What was built is documented in `concept-authentication-and-identity`; this page records why it is shaped this way.

## The surface, not the credential

The MCP server marks every call it makes to the control plane with `X-SqlFlow-Surface`: `assistant` on the assistant
surface, as before, and `mcp` on every other call, over stdio and over HTTP. The value comes from how the session was
opened and never from a tool's argument, so the model can neither drop it nor change it. A call carrying either value,
or made with an assistant run's delegated token, is an AI client (`AssistantScope.IsAiClient`).

The credential could not carry this. The person's own token is the credential whether the person or their assistant
makes the call; only the surface tells a model's call from a person's. The `mcp` marker is not held to the assistant's
routes: a person's own assistant keeps everything the person's token allows except destructive work.

## What counts as destructive

What destroys is decided where the operation is defined, not from a tool's name. A tool such as `trigger_run` starts
any registered kind's operations, so a tool name says nothing about whether a run removes. Instead:

- **A kind marks an operation** (`FlowKindOperation.Destructive`, default false), and `GET /kinds` lists the mark. The
  run trigger resolves the operation a run performs, its kind's default included, through the same rule the run
  explanation uses, and refuses an AI client a destructive one, for a single flow and for every member of a node scope.
- **A module marks a route** (`StartsDestructiveOperation()`), refused before the endpoint runs.

A refusal answers 403 "Not available to an AI client" and says that a person starts the work in the GUI or with the
`sqlflow` command line. SQLFlow's own flow kinds declare no operations, so none of them is marked; the marks belong to
the modules whose operations remove or reverse.

## A schedule is not fenced

The first version also refused a schedule's run-now when one of its members would destroy. The human reversed that:
removing on a schedule is a general operation, available to every developer. So a schedule's fire is never refused,
whoever asks for it (`ScheduleFire.EnqueueAsync`), and `run_schedule` fires one as a person's Run now does.

This keeps the fence's purpose. What a schedule's members run, and with which operation and values, is the schedule's
definition, reviewed where the repository is. A run-now chooses only when it runs, which batches, an optional backfill
window and whether chained schedules follow; it cannot give a member an operation or a value of its own. A steered model
can fire what a schedule already does, and nothing else. A module's own safeguards on what a run may remove still hold
the run, whoever started it.

## What the fence does not cover

A model that can run the `sqlflow` command line reaches the same routes with the person's token and no marker. The MCP
server's instructions tell the model not to go round a refusal that way. That is an instruction to the model, not a
fence the control plane holds, and it is the limit of this decision.
