---
id: TASK-250
title: 'Decision: Choose host access for tools in a protected workstation conversation'
status: Blocked
assignee:
  - '@claire'
created_date: '2026-11-29T11:23:00Z'
labels: []
milestone: m-19
dependencies: []
priority: high
ordinal: 249000
---

## Description

<!-- SECTION:DESCRIPTION:BEGIN -->
The owner must choose whether the conversation’s agent tools may be isolated from the host Docker daemon and operator terminal. The ordinary launcher inherits the workstation account’s host management access. This grants administrator-equivalent control over a local policy authority. In the private decision message, reply “isolate Pi” to resume the same transcript with restricted tools, or “keep Docker” to retain tool capabilities and require another independent trust boundary. The choice takes about one minute and unblocks the live installation. The user’s own shell keeps its existing access.
<!-- SECTION:DESCRIPTION:END -->

## Acceptance Criteria
<!-- AC:BEGIN -->
- [ ] #1 The owner chooses the agent tool scope for the protected session. The coordinator records how that scope affects the human-only approval boundary and proceeds with the applicable deployment.
<!-- AC:END -->
