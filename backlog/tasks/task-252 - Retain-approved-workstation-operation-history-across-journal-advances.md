---
id: TASK-252
title: Retain approved workstation operation history across journal advances
status: To Do
assignee:
  - '@gpt-6.2-astra'
created_date: '2026-11-29T14:29:00Z'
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
