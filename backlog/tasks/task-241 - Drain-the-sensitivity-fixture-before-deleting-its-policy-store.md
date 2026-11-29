---
id: TASK-241
title: Drain the sensitivity fixture before deleting its policy store
status: Done
assignee:
  - '@gpt-6.2-sol-lifecycle'
created_date: '2026-11-29T03:20:00Z'
updated_date: '2026-11-29T03:43:00Z'
labels: []
dependencies: []
priority: high
ordinal: 240000
---

## Description

<!-- SECTION:DESCRIPTION:BEGIN -->
CI failed during recursive cleanup of the sensitivity test store. Identify the outstanding writer and drain it before directory removal.
<!-- SECTION:DESCRIPTION:END -->

## Acceptance Criteria
<!-- AC:BEGIN -->
- [x] #1 The sensitivity fence matrix and the affected hosted suite complete with every test store cleanly retired.
<!-- AC:END -->

## Implementation Plan

<!-- SECTION:PLAN:BEGIN -->
Determine which policy write can outlive the losing permission test. Await the actual owner, exercise the affected ordering, and verify the hosted suite.
<!-- SECTION:PLAN:END -->

## Implementation Notes

<!-- SECTION:NOTES:BEGIN -->
All four targeted policy cases passed. The [hosted Release suite](https://github.com/ArborealML/Inference-Router/actions/runs/46221483070) passed, and [PR 162](https://github.com/ArborealML/Inference-Router/pull/162) merged the repair.
<!-- SECTION:NOTES:END -->
