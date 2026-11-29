---
id: TASK-242
title: Publish queue advice after the scoped tuning request loses eligibility
status: Preparing
assignee:
  - '@gpt-6.2-sol-config'
created_date: '2026-11-29T03:24:00Z'
labels: []
dependencies: []
priority: high
ordinal: 241000
---

## Description

<!-- SECTION:DESCRIPTION:BEGIN -->
A protected queue test saw no explanation after a stale tuning request lost eligibility. Establish whether the owner retirement or diagnostic publication still had work outstanding.
<!-- SECTION:DESCRIPTION:END -->

## Acceptance Criteria
<!-- AC:BEGIN -->
- [ ] #1 Both shared and independent thread scenarios report tuning_original_ineligible on the original scoped ticket and preserve independent progress.
<!-- AC:END -->

## Implementation Plan

<!-- SECTION:PLAN:BEGIN -->
Reproduce the null observation. Tie the check to the relevant scheduler and owner transition. Run the affected remote admission fixture and qualify in hosted CI.
<!-- SECTION:PLAN:END -->

## Implementation Notes

<!-- SECTION:NOTES:BEGIN -->
On c4d3acc the [build and test job](https://github.com/ArborealML/Inference-Router/actions/runs/46219182383) failed in ScopedQueueAdviceTracksATuneFenceWithoutBlockingAnIndependentRoute(false) at the QueueDispatchObservation assertion.
<!-- SECTION:NOTES:END -->
