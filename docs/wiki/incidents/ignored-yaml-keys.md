---
id: wiki-ignored-yaml-keys
title: "A misspelled or misplaced YAML key does nothing, and said nothing until it was made a warning"
type: incident
summary: "A wrong or misplaced key binds to nothing, so the flow runs without it; a live flow set a knob that does not exist. Validate and every run now warn."
keywords:
  - ignoreUnmatchedProperties
  - silent
  - yaml
  - validation
  - backoffSeconds
  - truncateBeforeLoad
  - misconfiguration
sourceRefs:
  - src/SqlFlow.Yaml/UnreadKeys.cs
  - src/SqlFlow.Yaml/YamlAcquireFlowLoader.cs
  - src/SqlFlow.Core/Acquire/AcquireFlow.cs
referenceRefs:
  - flow-overview
  - guide-canonical-authoring
related:
  - wiki-api-resilience
  - wiki-upsert-and-history
  - wiki-census-drift
updated: 2026-12-20
---

# A misspelled or misplaced YAML key does nothing, and said nothing until it was made a warning

**The mechanism.** Every flow loader builds its deserializer with `IgnoreUnmatchedProperties`. A key
that does not bind to a property is dropped. Until 2026-12-20 there was no error, no log line, and no
difference in the run summary between a flow that applied your setting and one that never saw it. Since
then `sqlflow validate` and every run of the flow name the key in a warning
([loading and error contract](../../reference/flow/overview.md#loading-and-error-contract)).

That is a reasonable choice for forward compatibility, and it has a sharp edge: **YAML that looks
configured and is not.**

## The live case

`questback/questback_00_api.yaml` declares:

```yaml
reliability:
  retry:
    maxAttempts: 4
    backoffSeconds: 5
```

`AcquireRetry` has four properties: `MaxAttempts`, `BaseDelayMs`, `MaxDelayMs`, `HonorRetryAfter`.
There is no `backoffSeconds` anywhere in the source tree. The flow runs with `maxAttempts: 4` and the
**default** backoff, and has done since it shipped. Nothing is broken, which is precisely why nobody
noticed: the retry works, just not with the delay someone intended to set.

## The other shape: right key, wrong section

The same trap catches a key that exists but is nested one level off. `truncateBeforeLoad` belongs
under `target:`. Placed under `load:`, it binds to nothing and the table is never truncated, so an
append-mode load that was meant to replace its contents instead accumulates a copy per run. The
symptom is a row count that is an exact multiple of what it should be.

Both shapes fail the same way: silently, and in the direction of "the default happened".

## Why it is a warning and not an error

Making unmatched keys fatal would reject every flow written against a newer schema than the engine
running it, which is a real constraint in an estate where the pipeline repository and the deployed
control plane are separately versioned. Authoring-time checks (the key census behind the editor and
`validate_flow`) were the first answer, and they reach only whoever edits with them: a flow already
deployed kept running without its setting. So the loader compares the document with the model it binds
to and hands the difference on with the document. The flow runs as it did, and the run that did not do
what the file asks says so, in its trace and its warning count.

**A file source's `source.options` took a second step.** They bind as free text, so the model has no
property to compare them with, and a list of names kept beside each reader would have gone stale the way
a duplicated definition does. Each file reader's own binding is run instead, over a set of options that
remembers what it was asked for, so an option a reader starts to read is known with no second change. The
DuckDB reader asks for an option only where the query it builds needs it, so its names are a list, and a
test holds that list to the reader's source. The same run tells a value that does not read as its type
(`maxRows: ten`, `header: yes`), which left the default in place just as quietly.

**Treat "I set it and nothing changed" as evidence.** A warning on the run is the first place to look.
