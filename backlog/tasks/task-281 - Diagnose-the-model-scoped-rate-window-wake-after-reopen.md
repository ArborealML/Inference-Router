---
id: TASK-281
title: Diagnose the model-scoped rate window wake after reopen
status: Waiting
assignee:
  - '@gpt-6.2-astra'
created_date: '2026-12-10T13:07:00Z'
updated_date: '2026-12-12T00:06:00Z'
labels: []
dependencies: []
references:
  - src/Arboreal.InferenceRouter/Scheduling/CommercialCapacity.cs
  - >-
    tests/Arboreal.InferenceRouter.Tests/DirectChatTransportTests.DurableSpend.cs
priority: high
ordinal: 280000
---

## Description

<!-- SECTION:DESCRIPTION:BEGIN -->
Awaiting hosted Release qualification and independent review of the commercial deadline correction. The [original hosted run](https://github.com/ArborealML/Inference-Router/actions/runs/48551456095/attempts/1) at c5ed6480 timed out in the model-scoped unproved-commit case at line 550. The other 3390 executed cases passed.
<!-- SECTION:DESCRIPTION:END -->

## Acceptance Criteria
<!-- AC:BEGIN -->
- [ ] #1 Force clock advancement between delay calculation and timer registration and verify actual wake time and request selection.
- [ ] #2 Verify the parameterized controls and retain the original failing receipt alongside the hosted rerun.
<!-- AC:END -->

## Implementation Plan

<!-- SECTION:PLAN:BEGIN -->
After verified reconciliation and its wake signals settle, let the one-second debit timer fire and gate the dispatcher's subsequent long timer registration. Use barriers and a clock advance without synchronous callbacks under the gate. Force on-time registration, partial skew to 60 seconds and expiry crossing at 120 seconds. Verify actual due time, no selection or send at 119999 ms after a completed opportunity, exactly one selection and send upon expiry without another advance or signal, and no orphan timer. Correct registration against the original absolute deadline, with bounded rearming and overdue reevaluation outside locks. Exercise callback rearming including long steps, stale callbacks, earlier replacement deadlines and disposal. Preserve recovery and charging. Keep all seven controls and distinguish this reproduction from the original untraced failure. Qualify focused Release and hosted CI.
<!-- SECTION:PLAN:END -->

## Implementation Notes

<!-- SECTION:NOTES:BEGIN -->
The [same-head hosted retry](https://github.com/ArborealML/Inference-Router/actions/runs/48551456095/attempts/2) passed. The original timeout has no timer trace. Plan review isolated reconciliation signals, partial skew and stale callbacks. In the Release reproduction the on-time case passed, but delayed registration scheduled the 120-second wake at 179 and 239 seconds. Independent review dispatched for 5b435e60. All 22 targeted cases passed, including all seven original controls. The combined c4288341 Release run passed 358/358.
<!-- SECTION:NOTES:END -->
