---
id: TASK-262
title: Diagnose the tool continuation dispatch ordering failure in hosted CI
status: To Do
assignee:
  - '@gpt-6.2-sol-scheduling'
created_date: '2026-12-01T19:48:00Z'
labels: []
dependencies: []
priority: high
ordinal: 261000
---

## Description

<!-- SECTION:DESCRIPTION:BEGIN -->
The Ubuntu Test step of [main CI](https://github.com/ArborealML/Inference-Router/actions/runs/46727689554) failed at 2d6801c5. LocalLifecycleGroupTests.ToolContinuationClaimsOnceAndAllWaitingPeersKeepTheirTurns(stream: False) expected ticket 7 second but observed ticket 9. Determine whether dispatch or test ordering diverged.
<!-- SECTION:DESCRIPTION:END -->

## Acceptance Criteria
<!-- AC:BEGIN -->
- [ ] #1 The buffered continuation ordering regression has deterministic coverage and passes in hosted CI.
<!-- AC:END -->
