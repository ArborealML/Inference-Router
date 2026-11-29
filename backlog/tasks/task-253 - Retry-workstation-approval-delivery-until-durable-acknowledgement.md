---
id: TASK-253
title: Retry workstation approval delivery until durable acknowledgement
status: Testing
assignee:
  - '@gpt-6.2-astra'
created_date: '2026-11-29T14:30:00Z'
updated_date: '2026-11-29T16:44:00Z'
labels: []
milestone: m-19
dependencies: []
references:
  - src/Arboreal.InferenceRouter.Server/WorkstationPolicyService.cs
  - src/Arboreal.InferenceRouter.Server/WorkstationPolicyWriter.cs
priority: high
ordinal: 252000
---

## Description

<!-- SECTION:DESCRIPTION:BEGIN -->
The bounded redelivery fix is under qualification. Verify a previously approved change recovers from application failure or a lost acknowledgement while the same writer lease remains active.
<!-- SECTION:DESCRIPTION:END -->

## Acceptance Criteria
<!-- AC:BEGIN -->
- [ ] #1 Inject transient application and acknowledgement failures with a live lease. The approved change settles and acknowledges once without a manual service restart or a second policy revision.
<!-- AC:END -->

## Implementation Plan

<!-- SECTION:PLAN:BEGIN -->
Preserve the independent human approval and exact store, group, operation and expected revision. Resume an approved change after transient application or acknowledgement failure on the same lease. Bound retries and memory, preserve fairness across groups and fence retired writers. Verify lost acknowledgement after durable application advances the policy only once. Exercise the active lease and a stale or wrong-group operation.
<!-- SECTION:PLAN:END -->

## Implementation Notes

<!-- SECTION:NOTES:BEGIN -->
The [candidate](https://github.com/ArborealML/Inference-Router/pull/194) retries by group and coalesces queued and running operations. Six focused checks passed on the Release build, including failed application, lost acknowledgement before and after deletion, exact reopen and pressure across 4,096 groups. All six passed again after a clean-source Release build at 29e9bea with Hosts integrated. Independent commit review and hosted checks are underway. The authorized workstation changeover retains its pinned version.
<!-- SECTION:NOTES:END -->
