---
id: TASK-258
title: Remember an operator concurrency target for each resident model and context
status: Preparing
assignee:
  - '@gpt-6.2-sol-scheduling'
created_date: '2026-11-30T20:03:00Z'
updated_date: '2026-11-30T20:04:00Z'
labels: []
milestone: m-22
dependencies: []
references:
  - src/Arboreal.InferenceRouter/RouterCore.cs
  - src/Arboreal.InferenceRouter/RouterCore.HostInventory.cs
priority: high
ordinal: 257000
---

## Description

<!-- SECTION:DESCRIPTION:BEGIN -->
Set, read and clear a persistent admission target for the current host, engine, concrete model and observed per-request context. It is independent of profile selection.
<!-- SECTION:DESCRIPTION:END -->

## Acceptance Criteria
<!-- AC:BEGIN -->
- [ ] #1 Resolve a unique current verified tuple. Refuse ambiguity and stale or unknown identity without changing another tuple.
- [ ] #2 CLI accepts a positive target and reports desired, effective and observed physical lanes, with human or JSON output.
- [ ] #3 Preserve settings across server restart, reload, recipe changes at equal context and return to the tuple. Failed writes preserve the previous setting.
- [ ] #4 Cap new dispatch at ordinary capacity or the target, whichever is lower. Reductions drain naturally; increases wake the queue. A write never triggers profile selection or lifecycle.
- [ ] #5 Cover concurrent admission, independent tuples, targets above capacity, failed or repeated writes, restart and reset.
<!-- AC:END -->

## Implementation Plan

<!-- SECTION:PLAN:BEGIN -->
Resolve and persist tuple preferences server-side with atomic replacement. Expose authenticated read, set and clear plus air concurrency. Recheck under serialized admission including reservations and retain existing cold-owner progress. Exercise actual CLI, wire, scheduling and restart paths. Update SPEC and README. Independent plan review dispatched.
<!-- SECTION:PLAN:END -->
