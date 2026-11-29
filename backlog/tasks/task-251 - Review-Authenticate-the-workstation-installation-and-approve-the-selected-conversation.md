---
id: TASK-251
title: >-
  Review: Authenticate the workstation installation and approve the selected
  conversation
status: To Do
assignee:
  - '@claire'
created_date: '2026-11-29T14:27:00Z'
labels: []
milestone: m-19
dependencies: []
priority: high
ordinal: 250000
---

## Description

<!-- SECTION:DESCRIPTION:BEGIN -->
The workstation requires interactive operating-system authentication to install the two listeners and approve the selected conversation. Return to the host shell in that conversation’s terminal and run the exact command supplied in the private handoff. Type the requested operation at the approval prompt. Allow approximately two minutes. The launcher reads the effective policy twice, tests the previously blocked peer in Pi and reopens the same conversation. The coordinator receives the result automatically.
<!-- SECTION:DESCRIPTION:END -->

## Acceptance Criteria
<!-- AC:BEGIN -->
- [ ] #1 The owner runs the pinned installer from the approved terminal and independently confirms the operation for the selected conversation. The coordinator receives the live verification or an actionable installation error.
<!-- AC:END -->
