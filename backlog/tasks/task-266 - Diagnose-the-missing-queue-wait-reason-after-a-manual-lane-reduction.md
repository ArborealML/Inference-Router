---
id: TASK-266
title: Diagnose the missing queue wait reason after a manual lane reduction
status: To Do
assignee:
  - '@gpt-6.2-sol-scheduling'
created_date: '2026-12-02T09:49:00Z'
labels: []
dependencies: []
priority: high
ordinal: 265000
---

## Description

<!-- SECTION:DESCRIPTION:BEGIN -->
ManualConcurrencyCountsAReservedRequestAndWakesOnIncreaseWithoutACompletion repeatedly timed out at the queue wait reason assertion in an isolated Release run at 62d5673b. It also failed on the subsequent scheduling candidate. Determine whether the queue observation or fixture assumptions cause the timeout.
<!-- SECTION:DESCRIPTION:END -->

## Acceptance Criteria
<!-- AC:BEGIN -->
- [ ] #1 Reproduce the first missed transition on a clean baseline, then verify that the blocked request reports the applicable constraint and resumes when the limit increases.
<!-- AC:END -->
