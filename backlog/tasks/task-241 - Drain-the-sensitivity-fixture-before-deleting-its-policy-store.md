---
id: TASK-241
title: Drain the sensitivity fixture before deleting its policy store
status: Preparing
assignee:
  - '@gpt-6.2-sol-lifecycle'
created_date: '2026-11-29T03:20:00Z'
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
- [ ] #1 The sensitivity fence matrix and the affected hosted suite complete with every test store cleanly retired.
<!-- AC:END -->

## Implementation Plan

<!-- SECTION:PLAN:BEGIN -->
Determine which policy write can outlive the losing permission test. Await the actual owner, exercise the affected ordering, and verify the hosted suite.
<!-- SECTION:PLAN:END -->

## Implementation Notes

<!-- SECTION:NOTES:BEGIN -->
The build and test job at [run 46219274729](https://github.com/ArborealML/Inference-Router/actions/runs/46219274729) on 8f31127 failed in OwnedPrivatePolicyTests.Dispose after SensitivityFenceOrdersTheFinalHttpHandoffAndLeavesOtherGroupsLive(false, false). The directory was still nonempty during recursive removal.
<!-- SECTION:NOTES:END -->
