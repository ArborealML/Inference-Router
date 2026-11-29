---
id: TASK-253
title: Retry workstation approval delivery until durable acknowledgement
status: In Progress
assignee:
  - '@gpt-6.2-sol-lifecycle'
created_date: '2026-11-29T14:30:00Z'
updated_date: '2026-11-29T16:32:00Z'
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
The authority retains an approved sensitivity change until acknowledgement, but sends each intent only once per writer lease. A recoverable apply or acknowledgement error leaves it pending. The implementer is repairing redelivery on the existing lease and qualifying recovery from lost acknowledgements.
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
Independent review confirmed that an update acknowledgement covers delivery to the writer, while only a durable completion removes an approval. The assigned implementer is adding fair same-lease redelivery, bounded workstation admission across distinct groups and exact replay after a lost reply. Tests will cover pre-apply failure, failed and committed acknowledgements, restart, and pressure from other groups. The qualified workstation changeover retains its pinned version.
<!-- SECTION:NOTES:END -->
