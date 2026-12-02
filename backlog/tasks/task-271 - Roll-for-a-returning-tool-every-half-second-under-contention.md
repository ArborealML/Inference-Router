---
id: TASK-271
title: Roll for a returning tool every half second under contention
status: Done
assignee:
  - '@gpt-6.2-astra'
created_date: '2026-12-02T22:14:00Z'
updated_date: '2026-12-02T22:51:00Z'
labels: []
dependencies: []
modified_files:
  - README.md
  - SPEC.md
  - src/Arboreal.InferenceRouter/Config/RouterConfig.cs
  - src/Arboreal.InferenceRouter/RouterCore.ToolContinuations.cs
  - src/Arboreal.InferenceRouter/RouterCore.cs
  - >-
    tests/Arboreal.InferenceRouter.Tests/LocalLifecycleGroupTests.ToolContinuations.cs
priority: high
ordinal: 270000
---

## Description

<!-- SECTION:DESCRIPTION:BEGIN -->
Give tool results a chance to resume their thread while other eligible work waits for the lane.
<!-- SECTION:DESCRIPTION:END -->

## Acceptance Criteria
<!-- AC:BEGIN -->
- [x] #1 The first contended tick retains the lane with probability 0.8. By tick five, retention reflects the relative priority and age of eligible competitors.
- [x] #2 Duplicate wakes cannot redraw. Matching returns can claim immediately. Spare lanes stay available and overdue peers win outright.
- [x] #3 A long parent inference still qualifies. Controlled time and draws cover both retention and handoff.
<!-- AC:END -->

## Implementation Plan

<!-- SECTION:PLAN:BEGIN -->
Reuse the existing continuation offer and dispatch clock. Replace the one-shot grace timer and parent inference cutoff with one roll per contended tick. Keep exact match, existing safety checks and the one-turn fence. Verify in the built-in dispatcher.
<!-- SECTION:PLAN:END -->

## Implementation Notes

<!-- SECTION:NOTES:BEGIN -->
The integrated Release suite passed 241 tests, including all 73 tool-continuation cases. The native HTTP backend observed an exact tool return run before a waiting peer after 480 ms on a 400 ms interval. The same fixture handed off on the original binary. A cancelled attempted return preserves the waiting peer’s accrued time. [Implementation and regression tests](https://github.com/ArborealML/Inference-Router/pull/220).
<!-- SECTION:NOTES:END -->
