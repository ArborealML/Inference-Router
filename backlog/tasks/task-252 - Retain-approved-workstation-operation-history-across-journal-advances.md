---
id: TASK-252
title: Retain approved workstation operation history across journal advances
status: Preparing
assignee:
  - '@gpt-6.2-astra'
created_date: '2026-11-29T14:29:00Z'
updated_date: '2026-11-29T16:38:00Z'
labels: []
milestone: m-19
dependencies: []
priority: high
ordinal: 251000
---

## Description

<!-- SECTION:DESCRIPTION:BEGIN -->
The independent authority verifies transitions to insensitive policy. Strengthen the operation history check on advances that leave the effective policy unchanged. The retained record supports exact replay after a restart.
<!-- SECTION:DESCRIPTION:END -->

## Acceptance Criteria
<!-- AC:BEGIN -->
- [ ] #1 An unchanged policy rejects inserted lowering records, removal of approved history and an altered prefix on an otherwise valid advance. An approved transition and exact replay continue to work.
<!-- AC:END -->

## Implementation Plan

<!-- SECTION:PLAN:BEGIN -->
Bind the bounded ordered operation history to each confirmed workstation group head. Verify empty initial history, preserve the prior prefix and validate a legitimate append against the effective transition and human approval. Qualify unchanged-policy journal updates, replay after reopening, and migration using authenticated predecessor evidence.
<!-- SECTION:PLAN:END -->

## Implementation Notes

<!-- SECTION:NOTES:BEGIN -->
The evidence reader currently exposes only the last operation to the independent authority. Design review is underway for bounded history comparison and safe handling of prior enrollments. Implementation follows the approval-redelivery work.
<!-- SECTION:NOTES:END -->
