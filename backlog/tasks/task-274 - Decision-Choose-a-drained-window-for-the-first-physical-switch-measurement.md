---
id: TASK-274
title: 'Decision: Choose a drained window for the first physical switch measurement'
status: To Do
assignee:
  - '@claire'
created_date: '2026-12-04T03:51:00Z'
labels: []
milestone: m-5
dependencies: []
priority: high
ordinal: 273000
---

## Description

<!-- SECTION:DESCRIPTION:BEGIN -->
The owner decides when the shared inference host can drain for a baseline run through two standard configured models. The existing admission policy stays active. Changing the resident model can evict warm prefixes.
<!-- SECTION:DESCRIPTION:END -->

## Acceptance Criteria
<!-- AC:BEGIN -->
- [ ] #1 The owner approves a window or defers the run. Record its scope before any host interaction.
<!-- AC:END -->

## Implementation Notes

<!-- SECTION:NOTES:BEGIN -->
Read the [merged measurement change](https://github.com/ArborealML/Inference-Router/pull/222). Reply “approve baseline after drain” with a start time, or “hold”. Reply time is under one minute. Approval covers one switch out and back through ordinary requests, a drain-first binary/configuration change and restoration on failure. It excludes activating measured ordering.
<!-- SECTION:NOTES:END -->
