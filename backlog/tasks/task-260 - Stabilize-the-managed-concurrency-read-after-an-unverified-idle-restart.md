---
id: TASK-260
title: Stabilize the managed concurrency read after an unverified idle restart
status: Done
assignee:
  - '@gpt-6.2-astra'
created_date: '2026-12-01T18:23:00Z'
updated_date: '2026-12-02T10:38:00Z'
labels: []
dependencies: []
priority: high
ordinal: 259000
---

## Description

<!-- SECTION:DESCRIPTION:BEGIN -->
Main [CI run](https://github.com/ArborealML/Inference-Router/actions/runs/46523080636) at 1acf70b9 failed the Ubuntu Test step. ManagedVllmProfileTests.ManualConcurrencyWithoutAnIdleReceiptCanServeWithoutResizingTheReusedIncumbent expected IdleUnverified and observed Stale.
<!-- SECTION:DESCRIPTION:END -->

## Acceptance Criteria
<!-- AC:BEGIN -->
- [x] #1 The named test verifies that the unverified incumbent serves without a resize across concurrent status updates and passes in hosted CI.
<!-- AC:END -->

## Implementation Plan

<!-- SECTION:PLAN:BEGIN -->
Reproduce a change of observed concurrency state across startup and a current-selection read. Compare the stale verdict with the documented snapshot contract. Make the distinction deterministic, preserve unverified service at the incumbent lane count, then run the focused test and hosted CI.
<!-- SECTION:PLAN:END -->

## Implementation Notes

<!-- SECTION:NOTES:BEGIN -->
The scoped observation confirms unverified service on one lane with no resize. Hosted build and tests passed in the [merged scheduling change](https://github.com/ArborealML/Inference-Router/pull/211).
<!-- SECTION:NOTES:END -->
