---
id: TASK-271
title: Roll for a returning tool every half second under contention
status: In Progress
assignee:
  - '@gpt-6.2-sol-release'
created_date: '2026-12-02T22:14:00Z'
updated_date: '2026-12-02T22:20:00Z'
labels: []
dependencies: []
modified_files:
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
- [ ] #1 The first contended tick retains the lane with probability 0.8. By tick five, retention reflects the relative priority and age of eligible competitors.
- [ ] #2 Duplicate wakes cannot redraw. Matching returns can claim immediately. Spare lanes stay available and overdue peers win outright.
- [ ] #3 A long parent inference still qualifies. Controlled time and draws cover both retention and handoff.
<!-- AC:END -->

## Implementation Plan

<!-- SECTION:PLAN:BEGIN -->
Reuse the existing continuation offer and dispatch clock. Replace the one-shot grace timer and parent inference cutoff with one roll per contended tick. Keep exact match, existing safety checks and the one-turn fence. Verify in the built-in dispatcher.
<!-- SECTION:PLAN:END -->

## Implementation Notes

<!-- SECTION:NOTES:BEGIN -->
Independent plan review dispatched. Check installed behavior with isolated requests and deterministic clock tests.
<!-- SECTION:NOTES:END -->
