---
id: TASK-253
title: Retry workstation approval delivery until durable acknowledgement
status: To Do
assignee:
  - '@gpt-6.2-astra'
created_date: '2026-11-29T14:30:00Z'
labels: []
milestone: m-19
dependencies: []
priority: high
ordinal: 252000
---

## Description

<!-- SECTION:DESCRIPTION:BEGIN -->
The authority sends a pending approval once per writer lease. A transient apply or acknowledgement error can leave the change pending until the writer reconnects. Recover within a bounded interval while preserving the exact request identity and application receipt.
<!-- SECTION:DESCRIPTION:END -->

## Acceptance Criteria
<!-- AC:BEGIN -->
- [ ] #1 Inject transient application and acknowledgement failures with a live lease. The approved change settles and acknowledges once without a manual service restart or a second policy revision.
<!-- AC:END -->
