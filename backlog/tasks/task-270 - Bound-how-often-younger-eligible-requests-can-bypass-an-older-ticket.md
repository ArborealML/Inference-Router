---
id: TASK-270
title: Bound how often younger eligible requests can bypass an older ticket
status: In Progress
assignee:
  - '@gpt-6.2-sol-scheduling'
created_date: '2026-12-02T22:14:00Z'
updated_date: '2026-12-02T22:20:00Z'
labels: []
dependencies: []
modified_files:
  - src/Arboreal.InferenceRouter/Config/ConfigDto.cs
  - src/Arboreal.InferenceRouter/Config/RouterConfig.cs
  - src/Arboreal.InferenceRouter/Config/RouterConfigLoader.cs
  - src/Arboreal.InferenceRouter/Queue/ModelQueue.cs
  - src/Arboreal.InferenceRouter/RouterCore.cs
  - src/Arboreal.InferenceRouter/Scheduling/ExactTicketAdmission.cs
  - src/Arboreal.InferenceRouter/Scheduling/InProcessHostManager.cs
  - src/Arboreal.InferenceRouter/RouterCore.Fairness.cs
priority: high
ordinal: 269000
---

## Description

<!-- SECTION:DESCRIPTION:BEGIN -->
Protect eligible requests that compete for the same resource across priority classes and model queues.
<!-- SECTION:DESCRIPTION:END -->

## Acceptance Criteria
<!-- AC:BEGIN -->
- [ ] #1 The oldest eligible overdue ticket wins the next conflicting grant or legal drain, preserving original enqueue order.
- [ ] #2 Unrelated eligible work proceeds. Cancellation, policy, existing ownership and queue deadlines still apply.
- [ ] #3 An injected clock proves threshold wakes and contention across queues.
<!-- AC:END -->

## Implementation Plan

<!-- SECTION:PLAN:BEGIN -->
Apply one configurable monotonic threshold in the default scheduler. Order overdue candidates globally before ordinary dispatch. Recheck at the competing grant and drain boundaries. Cover races, eligibility and independent lanes with focused tests.
<!-- SECTION:PLAN:END -->
