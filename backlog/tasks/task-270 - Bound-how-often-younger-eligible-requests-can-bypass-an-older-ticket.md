---
id: TASK-270
title: Bound how often younger eligible requests can bypass an older ticket
status: Done
assignee:
  - '@gpt-6.2-astra'
created_date: '2026-12-02T22:14:00Z'
updated_date: '2026-12-02T22:51:00Z'
labels: []
dependencies: []
modified_files:
  - README.md
  - SPEC.md
  - src/Arboreal.InferenceRouter/Config/ConfigDto.cs
  - src/Arboreal.InferenceRouter/Config/RouterConfig.cs
  - src/Arboreal.InferenceRouter/Config/RouterConfigLoader.cs
  - src/Arboreal.InferenceRouter/Queue/ModelQueue.cs
  - src/Arboreal.InferenceRouter/RouterCore.Fairness.cs
  - src/Arboreal.InferenceRouter/RouterCore.ToolContinuations.cs
  - src/Arboreal.InferenceRouter/RouterCore.cs
  - src/Arboreal.InferenceRouter/Scheduling/ExactTicketAdmission.cs
  - src/Arboreal.InferenceRouter/Scheduling/InProcessHostManager.cs
  - tests/Arboreal.InferenceRouter.Tests/ConfigLoaderTests.cs
  - tests/Arboreal.InferenceRouter.Tests/ExactTicketAdmissionTests.cs
  - >-
    tests/Arboreal.InferenceRouter.Tests/HostClosedRouteStagingTests.DispatchRecovery.cs
  - tests/Arboreal.InferenceRouter.Tests/IndependentProgressTests.Fairness.cs
  - tests/Arboreal.InferenceRouter.Tests/IndependentProgressTests.cs
priority: high
ordinal: 269000
---

## Description

<!-- SECTION:DESCRIPTION:BEGIN -->
Protect eligible requests that compete for the same resource across priority classes and model queues.
<!-- SECTION:DESCRIPTION:END -->

## Acceptance Criteria
<!-- AC:BEGIN -->
- [x] #1 The oldest eligible overdue ticket wins the next conflicting grant or legal drain, preserving original enqueue order.
- [x] #2 Unrelated eligible work proceeds. Cancellation, policy, existing ownership and queue deadlines still apply.
- [x] #3 An injected clock proves threshold wakes and contention across queues.
<!-- AC:END -->

## Implementation Plan

<!-- SECTION:PLAN:BEGIN -->
Apply one configurable monotonic threshold in the default scheduler. Order overdue candidates globally before ordinary dispatch. Recheck at the competing grant and drain boundaries. Cover races, eligibility and independent lanes with focused tests.
<!-- SECTION:PLAN:END -->

## Implementation Notes

<!-- SECTION:NOTES:BEGIN -->
The integrated Release suite passed 241 tests including cross-model drains, exact admission, cancellation and clock crossings during commitment. The final-cut test failed before the guard and passed after it. The native HTTP backend observed older background work run before younger interactive work. [Implementation and regression tests](https://github.com/ArborealML/Inference-Router/pull/220).
<!-- SECTION:NOTES:END -->
