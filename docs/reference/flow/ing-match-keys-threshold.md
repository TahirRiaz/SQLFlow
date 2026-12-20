---
id: flow-ing-match-keys-threshold
title: "The key match's threshold: a withheld action, the note it leaves on the target, a run's own threshold, and approving what it held"
type: flow-reference
summary: "A key match withheld above matchKeys.thresholdPercent: the share it weighs, the run warning, run.json's matchKeys, the note on the target, a run's own threshold and bound on rows, and approving what it held."
keywords:
  - thresholdPercent
  - allowEmptySource
  - matchKeysThresholdPercent
  - matchKeysThresholdRows
  - match-keys-threshold
  - match-keys-threshold-rows
  - approve key match
  - approve withheld rows
  - key-match-approval
  - bulk removal
  - key match threshold
  - action skipped
  - withheld
  - mass delete
  - mass key disappearance
  - deleted marks incomplete
  - SqlFlow_MatchKeysWithheld
  - extended property
  - warningCount
  - run settings
yamlPath: "matchKeys.thresholdPercent (flowType: ing)"
related:
  - flow-ing-load
  - concept-upsert-and-change-detection
  - concept-run-inputs
  - concept-control-plane
sourceRefs:
  - src/SqlFlow.SqlServer/Ingestion/IngestionFlowRunner.cs
  - src/SqlFlow.SqlServer/Schema/MatchKeyGenerator.cs
  - src/SqlFlow.Core/Ingestion/MatchKeyOutcome.cs
  - src/SqlFlow.Core/Runs/RunParameters.cs
  - src/SqlFlow.Core/Runs/RunParameterApplicability.cs
  - src/SqlFlow.Catalog/FlowLoadProfiles.cs
  - src/SqlFlow.ControlPlane/Api/RunTriggerEndpoints.cs
  - src/SqlFlow.ControlPlane/Api/KeyMatchApprovalEndpoints.cs
  - src/SqlFlow.Cli/Program.cs
  - gui/src/features/runs/TriggerRunDialog.tsx
  - gui/src/features/runs/KeyMatchApprovalDialog.tsx
  - gui/src/features/runs/keyMatch.ts
---

# The key match's threshold

An ingestion flow that runs the key match (`load.matchKeysInSourceAndTarget: true`) marks deleted (`action: tag`) or
deletes (`action: delete`) the target rows whose key left the source ([matchKeys](ing-load.md#matchkeys-details)). A source
that suddenly holds far fewer keys is more often a broken read (a folder emptied by mistake, an export cut short) than a
real mass removal, so the key match withholds its action when more than `matchKeys.thresholdPercent` of the rows it weighs
(20 by default, 0 to 100) would be marked or deleted. Marks whose key is back are taken off whatever the threshold.

The rows it weighs are the target's rows within `matchKeys.targetFilter`; when it marks (`action: tag`), only those not
marked yet and within `ignoreDeletedRowsAfterMonths`. Rows marked by earlier runs never dilute the share: after 80 of 100
rows are marked, a read that loses the other 20 loses all of the live rows (100%), not 20% of the table.

```yaml
load:
  keyColumns: [key]
  matchKeysInSourceAndTarget: true
matchKeys:
  action: tag
  thresholdPercent: 20   # withhold the action when more than 20% of the target would be marked
```

## An empty source

A key read that lands **no key at all** withholds the action whatever the threshold allows, 100 included
(`withheld: empty-source`), on every run and through every approval: a threshold says how large a share may go, not that an
empty read is to be trusted. Set `matchKeys.allowEmptySource: true` when the source may really be empty; its read is then
held to the threshold like any other, so emptying the target also needs `thresholdPercent: 100` or an approval.

## Rows another writer adds

The rows are counted, then marked or deleted. When another writer adds rows to the target in between and the action meets
more than were counted, the larger count is held to the same bounds: above them the action is rolled back and withheld,
with the larger count in the warning.

## A withheld action

The run goes on and ends `succeeded`: the threshold did its job. It says so as a **warning**, so the run's
`warningCount` counts it, and the run list, the flow's page, `sqlflow runs show` and the MCP server's `list_runs` show it:

```text
action SKIPPED - 21 of 24 target row(s) (87.5%) would be tagged deleted, above the 20% threshold, 0 resurrected. A mass key
disappearance is usually a broken source read; nothing was tagged deleted and the deleted marks of [ods].[arc].[Template]
stay incomplete until a key match acts: if the source did lose them, approve them on this run's page (Approve), which runs
the flow again letting through exactly these rows; or raise matchKeys.thresholdPercent.
```

The run's page says it above its details, with **Approve** beside it ([Approving what it held](#approving-what-it-held)).

The run's result (`run.json`, `result.matchKeys`) keeps what the key match came to, on every run, whether it acted or not.
The catalog keeps the same object on the run's row (`MatchKeysJson`, `matchKeysJson` on `GET /api/v1/runs/{runId}`), on
whichever path the run is recorded by (a queued run's completion, a repository sync), though it keeps no ingestion run's
whole result; `sqlflow runs show` says it in a line (`key match:   248 of 277 row(s) (89.5%) gone from the source, held
for approval, above its 20% threshold: ...`). A run recorded before the catalog kept it has none.

| Field | What it holds |
| --- | --- |
| `action` | `tag` or `delete` |
| `thresholdPercent` | The threshold the run was held to |
| `flowThresholdPercent` | The document's `matchKeys.thresholdPercent` |
| `thresholdFromRun` | `true` when the run gave itself the threshold or a bound on rows |
| `thresholdRows` | The most rows the run allowed it to mark or delete (`matchKeysThresholdRows`); absent when it gave none |
| `sourceKeys` | Distinct keys the source's key read landed |
| `totalRows`, `candidateRows` | Rows the key match weighed, and those of them whose key left the source |
| `affectedRows`, `resurrectedRows` | Rows marked or deleted, and marks taken off |
| `withheld` | `threshold` or `empty-source` when the action was withheld; absent when it acted |

## The note on the target

A key match that withholds its action leaves a note on its target table, the extended property
`SqlFlow_MatchKeysWithheld`, and the next key match that acts takes it off. While it is there the table's deleted marks are
incomplete, and anything that reads them (a downstream flow, a person in a query window) can tell by asking the table:

```sql
SELECT CAST(value AS nvarchar(4000)) AS note
FROM sys.extended_properties
WHERE class = 1 AND minor_id = 0 AND name = N'SqlFlow_MatchKeysWithheld'
  AND major_id = OBJECT_ID(N'[arc].[Template]', N'U');
```

```json
{"flow":"templates-02-ing","runId":"01a2628c-326a-7f17-8f66-d50cd05ec44a","atUtc":"2026-12-11T00:25:13Z",
 "action":"tag","reason":"threshold","candidateRows":21,"totalRows":24,"thresholdPercent":20,"thresholdFromRun":false}
```

Writing or dropping the note needs `ALTER` on the table. When the target login lacks it, the run warns, naming the table,
and the load and key match stand as they were. A run whose key match acts and finds no note writes nothing, so a flow
whose key match never withholds anything touches no extended property. A flow that stops running the key match leaves a
note an earlier run wrote until it is dropped by hand.

## A run's own threshold

A run may give the key match a threshold of its own, for that run alone, in place of the document's, and a bound on the
rows it may mark or delete, whatever their share:

| Run setting | Request property | CLI flag | Takes |
| --- | --- | --- | --- |
| **Key match threshold, %** (shows the flow's value) | `matchKeysThresholdPercent` | `--match-keys-threshold <0-100>` | a whole number from 0 to 100, in place of `matchKeys.thresholdPercent` |
| **Key match, rows at most** | `matchKeysThresholdRows` | `--match-keys-threshold-rows <n>` | a whole number of 0 or more: the action is withheld when more rows would be marked or deleted |

The settings are under the **Trigger run** dialog's **Run settings**; the request properties go in the body of
`POST /api/v1/runs`, and the flags on `sqlflow run` and `sqlflow trigger`. A field left empty gives the run nothing, and a
run being repeated opens with what it was given.

```bash
sqlflow trigger --repo estate --flow templates-02-ing --match-keys-threshold 100 --match-keys-threshold-rows 21
```

Each:

- applies to one flow's run: a node scope refuses it, and a schedule's runs keep the document's threshold;
- applies only to an ingestion flow that runs the key match; another kind, or an ingestion flow without the key match, is
  refused before anything is queued (and before any data work, for a run started on a node or with `sqlflow run`);
- is refused with an assistant run or an MCP client (403): it lets the key match mark or delete more of the target than
  the flow allows, which the person decides, in the GUI or with the CLI;
- is kept on the run (`Run.MatchKeysThresholdPercent`, `Run.MatchKeysThresholdRows`, beside `RequestedBy`, who gave it),
  shown on its page and by `sqlflow runs show`, and in `run.json` (`thresholdFromRun`, `thresholdRows`);
- withholds the action when the source's key read landed no key at all, as every run does ([An empty source](#an-empty-source)).

The bound on rows is what an approval gives: 100% and exactly the rows the person was shown, so the run marks those and no
more. When the source has lost more since, it marks none, says `above the 21 row(s) this run allowed`, and leaves a note
with the new count to approve.

## Approving what it held

A withheld key match is approved where it is seen: its run's page, under the run's details, says
`The key match held 21 of 24 rows (87.5%): their keys left the source.`, why, and offers **Approve** to a person with the
operate scope. A host module may offer the same approval where its own pages meet the held rows (the page of a flow that
reads the target's marks, say). **Approve** opens a dialog that reads `GET /api/v1/runs/{runId}/key-match-approval` and says, before
anything is queued:

- the flow, the table and the rows held of the rows weighed, and why; the key match is the flow's latest, so a dialog
  opened on an earlier run (from a note that named it before the flow ran again) shows the later run's count, says which
  run it is (`laterRunId`), and approves that count;
- what approving runs, in order: the flow again, its key match letting through at most the rows shown; then each flow a
  host module runs after it, with what it does and the most it lets through;
- a word to type when a flow that follows asks one (where that flow acts, say).

When the latest key match already marked the rows (it acted, a run given its own bound, say), the plan is `marked`: nothing of
the flow runs again, and it is approvable only while a host module still follows the marks (a flow that reads them and has not
read them since): approving runs that flow alone, letting exactly the rows marked through. With nothing that follows waiting,
the plan says the key match acted and nothing waits.

`POST /api/v1/runs/{runId}/key-match-approval` with `{ "expected": 21, "followers": { "<flow>": <bound> }, "confirm": "..." }`
queues one run group (mode `approval`, anchored on the flow): the flow first, with `matchKeysThresholdPercent` 100 and
`matchKeysThresholdRows` the rows shown, then the followers, in the next wave, each run only once the flow's run has
succeeded; a `marked` plan queues the followers alone, in the first wave. Every run keeps who approved (`RequestedBy`). The group page says **Approval of a key match** and offers no
Re-run: a later withheld key match is approved as the one that stands.

Nothing other than what was shown is approved. The plan says why it cannot be approved, and the approval is refused with 409:

| The plan says | Why |
| --- | --- |
| `A later run of '<flow>', <id>, ran the key match and marked <n> row(s), so nothing waits for an approval.` | The flow's latest key match acted. |
| `Run <id> of '<flow>' kept no key match, and no later run of it did: ... Run '<flow>' again: ...` (409, with no plan) | The run ran none, ended before it, or was recorded before the catalog kept a run's key match. |
| `Run <id> of '<flow>' is queued or running; approve once it ends, ...` | The flow (or a flow that follows) is busy. |
| `The source's key read landed no key at all, ... and no approval lets it through.` | `withheld: empty-source`. |
| `What follows '<flow>' could not be settled: ...` | A host module could not say what follows; nothing is approved without it. |

The approval is also refused with 409 when `expected` or a follower's bound differs from the plan (`Count changed`,
`What follows changed`), with 400 without `expected` or without the word asked for, and with 403 to an AI client.

A host module adds the flows that follow by registering an `IKeyMatchApprovalFollowers` in the control plane: it is asked,
with the flow, its target table, its action, the rows approved, the run whose key match stands and, for marks it already
wrote, when (`MarkedUtc`), for the flows to run after it, each with its run
parameters, a sentence of what it does, the most it lets through, and an optional word to confirm.

## Validation errors

| Message | Cause |
| --- | --- |
| `'matchKeys.thresholdPercent' must be 0 to 100, got <n>.` | The document's threshold outside 0 to 100. |
| `matchKeysThresholdPercent is <n>; it is the share of the target the key match may mark or delete on this run before it withholds its action, a whole number from 0 to 100.` | A run's threshold outside 0 to 100. |
| `matchKeysThresholdRows is <n>; it is the most rows the key match may mark or delete on this run before it withholds its action, a whole number of 0 or more.` | A run's bound on rows below 0. |
| `--match-keys-threshold-rows '<value>' is not a whole number of 0 or more.` | The CLI flag's value. |
| `--match-keys-threshold '<value>' is not a whole number from 0 to 100.` | The CLI flag's value. |
| `matchKeysThresholdPercent cannot be combined with assertionsOnly: ...` | An assertions-only run runs no key match. |
| `matchKeysThresholdPercent applies only to an ingestion flow that runs the key match (load.matchKeysInSourceAndTarget); '<flow>' is a '<kind>' flow that runs none.` | The trigger, for another kind or a flow without the key match. |
| `The run was given a key match threshold of <n>% (matchKeysThresholdPercent), but flow '<flow>' runs no key match ...` | The engine, for a run that reached it without the trigger's check. |
| `matchKeysThresholdPercent, ... apply to a single flow; a node scope takes only a backfill window ...` | A node scope given one. |
