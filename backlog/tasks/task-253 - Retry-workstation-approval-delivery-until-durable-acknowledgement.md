---
id: TASK-253
title: Retry workstation approval delivery until durable acknowledgement
status: Done
assignee:
  - '@gpt-6.2-astra'
created_date: '2026-11-29T14:30:00Z'
updated_date: '2026-11-29T17:17:00Z'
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
The workstation authority retries an independently approved sensitivity change on the active writer connection until durable acknowledgement.
<!-- SECTION:DESCRIPTION:END -->

## Acceptance Criteria
<!-- AC:BEGIN -->
- [x] #1 Inject transient application and acknowledgement failures with a live lease. The approved change settles and acknowledges once without a manual service restart or a second policy revision.
<!-- AC:END -->

## Implementation Plan

<!-- SECTION:PLAN:BEGIN -->
Preserve the independent human approval and exact store, group, operation and expected revision. Resume an approved change after transient application or acknowledgement failure on the same lease. Bound retries and memory, preserve fairness across groups and fence retired writers. Verify lost acknowledgement after durable application advances the policy only once. Exercise the active lease and a stale or wrong-group operation.
<!-- SECTION:PLAN:END -->

## Implementation Notes

<!-- SECTION:NOTES:BEGIN -->
The [merged recovery implementation](https://github.com/ArborealML/Inference-Router/pull/194) passed seven focused Release cases, including transient application failure, failed acknowledgement, committed acknowledgement with lost reply, reopen and scope mismatch. The transport test applies policies to two groups. Mailbox pressure covered 4,096 queued or running groups. Independent review accepted the final retry and fencing semantics and the hand-merged specification. Full regression, Native AOT and stock executable qualification passed. Actual conversation enrollment and live readback remain tracked separately.
<!-- SECTION:NOTES:END -->
