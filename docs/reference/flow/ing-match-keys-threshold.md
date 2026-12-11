---
id: flow-ing-match-keys-threshold
title: "The key match's threshold: a withheld action, the note it leaves on the target, and a run's own threshold"
type: flow-reference
summary: "A key match withheld above matchKeys.thresholdPercent: the run warning, run.json's matchKeys, the note on the target, and a run's own threshold."
keywords:
  - thresholdPercent
  - matchKeysThresholdPercent
  - match-keys-threshold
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
  - src/SqlFlow.Cli/Program.cs
  - gui/src/features/runs/TriggerRunDialog.tsx
---

# The key match's threshold

An ingestion flow that runs the key match (`load.matchKeysInSourceAndTarget: true`) marks deleted (`action: tag`) or
deletes (`action: delete`) the target rows whose key left the source ([matchKeys](ing-load.md#matchkeys-details)). A source
that suddenly holds far fewer keys is more often a broken read (a folder emptied by mistake, an export cut short) than a
real mass removal, so the key match withholds its action when more than `matchKeys.thresholdPercent` of the target (20 by
default, 0 to 100) would be marked or deleted. Marks whose key is back are taken off whatever the threshold.

```yaml
load:
  keyColumns: [key]
  matchKeysInSourceAndTarget: true
matchKeys:
  action: tag
  thresholdPercent: 20   # withhold the action when more than 20% of the target would be marked
```

## A withheld action

The run goes on and ends `succeeded`: the threshold did its job. It says so as a **warning**, so the run's
`warningCount` counts it, and the run list, the flow's page, `sqlflow runs show` and the MCP server's `list_runs` show it:

```text
action SKIPPED - 21 of 25 target row(s) (84%) would be tagged deleted, above the 20% threshold, 0 resurrected. A mass key
disappearance is usually a broken source read; nothing was tagged deleted and the deleted marks of [ods].[arc].[Template]
stay incomplete until a key match acts: raise matchKeys.thresholdPercent, or give one run its own threshold
(matchKeysThresholdPercent, the Trigger run dialog's Run settings) to let it through.
```

The run's result (`run.json`, `result.matchKeys`) keeps what the key match came to, on every run, whether it acted or not:

| Field | What it holds |
| --- | --- |
| `action` | `tag` or `delete` |
| `thresholdPercent` | The threshold the run was held to |
| `flowThresholdPercent` | The document's `matchKeys.thresholdPercent` |
| `thresholdFromRun` | `true` when the run gave itself the threshold |
| `sourceKeys` | Distinct keys the source's key read landed |
| `totalRows`, `candidateRows` | Rows the target held, and those whose key left the source |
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
 "action":"tag","reason":"threshold","candidateRows":21,"totalRows":25,"thresholdPercent":20,"thresholdFromRun":false}
```

Writing or dropping the note needs `ALTER` on the table. When the target login lacks it, the run warns, naming the table,
and the load and key match stand as they were. A run whose key match acts and finds no note writes nothing, so a flow
whose key match never withholds anything touches no extended property. A flow that stops running the key match leaves a
note an earlier run wrote until it is dropped by hand.

## A run's own threshold

A run may give the key match a threshold of its own, for that run alone, in place of the document's:

- the **Trigger run** dialog's **Run settings**, **Key match threshold, %**, which shows the flow's own value and where the
  flow writes it; left empty, the run keeps it. A run being repeated opens with the threshold it was given;
- `matchKeysThresholdPercent` in the body of `POST /api/v1/runs`;
- `--match-keys-threshold <0-100>` on `sqlflow run` and `sqlflow trigger`.

```bash
sqlflow trigger --repo estate --flow templates-02-ing --match-keys-threshold 100
```

It takes a whole number from 0 to 100 and:

- applies to one flow's run: a node scope refuses it, and a schedule's runs keep the document's threshold;
- applies only to an ingestion flow that runs the key match; another kind, or an ingestion flow without the key match, is
  refused before anything is queued (and before any data work, for a run started on a node or with `sqlflow run`);
- is refused with an assistant run or an MCP client (403): it lets the key match mark or delete more of the target than
  the flow allows, which the person decides, in the GUI or with the CLI;
- is kept on the run (`Run.MatchKeysThresholdPercent`, beside `RequestedBy`, who gave it), shown on its page and by
  `sqlflow runs show`, and in `run.json` (`thresholdFromRun`);
- still withholds the action when the source's key read landed no key at all, whatever the threshold allows
  (`withheld: empty-source`). A document's own threshold of 100 keeps its meaning and lets a full wipe through.

## Validation errors

| Message | Cause |
| --- | --- |
| `'matchKeys.thresholdPercent' must be 0 to 100, got <n>.` | The document's threshold outside 0 to 100. |
| `matchKeysThresholdPercent is <n>; it is the share of the target the key match may mark or delete on this run before it withholds its action, a whole number from 0 to 100.` | A run's threshold outside 0 to 100. |
| `--match-keys-threshold '<value>' is not a whole number from 0 to 100.` | The CLI flag's value. |
| `matchKeysThresholdPercent cannot be combined with assertionsOnly: ...` | An assertions-only run runs no key match. |
| `matchKeysThresholdPercent applies only to an ingestion flow that runs the key match (load.matchKeysInSourceAndTarget); '<flow>' is a '<kind>' flow that runs none.` | The trigger, for another kind or a flow without the key match. |
| `The run was given a key match threshold of <n>% (matchKeysThresholdPercent), but flow '<flow>' runs no key match ...` | The engine, for a run that reached it without the trigger's check. |
| `matchKeysThresholdPercent, ... apply to a single flow; a node scope takes only a backfill window ...` | A node scope given one. |
