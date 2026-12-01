---
id: TASK-260
title: Stabilize the managed concurrency read after an unverified idle restart
status: To Do
assignee:
  - '@gpt-6.2-sol-lifecycle'
created_date: '2026-12-01T18:23:00Z'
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
- [ ] #1 The named test verifies that the unverified incumbent serves without a resize across concurrent status updates and passes in hosted CI.
<!-- AC:END -->
