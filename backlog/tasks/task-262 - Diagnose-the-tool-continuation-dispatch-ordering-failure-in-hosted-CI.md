---
id: TASK-262
title: Diagnose the tool continuation dispatch ordering failure in hosted CI
status: Done
assignee:
  - '@gpt-6.2-astra'
created_date: '2026-12-01T19:48:00Z'
updated_date: '2026-12-02T10:38:00Z'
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
- [x] #1 The buffered continuation ordering regression has deterministic coverage and passes in hosted CI.
<!-- AC:END -->

## Implementation Plan

<!-- SECTION:PLAN:BEGIN -->
Control the buffered parent completion, waiter release, and successor admission in both orders. Determine whether eligibility, the one-use claim, or the fixture ordering caused the peer to overtake the continuation. Keep fairness and stream controls and qualify with focused tests and hosted CI.
<!-- SECTION:PLAN:END -->

## Implementation Notes

<!-- SECTION:NOTES:BEGIN -->
The scheduler now preserves the first same-priority matching continuation. Buffered and streaming regressions passed along with hosted CI in the [merged scheduling change](https://github.com/ArborealML/Inference-Router/pull/211).
<!-- SECTION:NOTES:END -->
