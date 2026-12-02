---
id: TASK-268
title: Explain same-thread tool returns that miss an active continuation hold
status: Done
assignee:
  - '@gpt-6.2-astra'
created_date: '2026-12-02T10:35:00Z'
updated_date: '2026-12-02T11:21:00Z'
labels: []
dependencies: []
priority: high
ordinal: 267000
---

## Description

<!-- SECTION:DESCRIPTION:BEGIN -->
On a single occupied local lane four requests from the finishing thread arrived 25–50 ms after completion. Each received tool_continuation_grace, then another thread dispatched at 504–509 ms. Other same-thread requests did claim the lane. The existing event cannot explain the individual decision.
<!-- SECTION:DESCRIPTION:END -->

## Acceptance Criteria
<!-- AC:BEGIN -->
- [x] #1 A controlled trace distinguishes a timely matching tool return, a timely nonmatching request and an expired offer without inspecting a live transcript.
- [x] #2 Any confirmed false rejection has a focused regression test and an ordinary peer still gets its bounded turn.
<!-- AC:END -->

## Implementation Plan

<!-- SECTION:PLAN:BEGIN -->
Use a disposable Pi and a local fixture with an already queued peer. Compare exact matching, rewritten prior history and contention priority. Identify the specific cause where evidence permits and preserve the existing fairness rules.
<!-- SECTION:PLAN:END -->

## Implementation Notes

<!-- SECTION:NOTES:BEGIN -->
The [standalone scheduling fix](https://github.com/ArborealML/Inference-Router/pull/214) passed hosted CI and merged. Pi's decimal-to-integer replay previously let a peer bypass a tool return at 25 ms. The repaired one-slot fixture dispatches that return first and the peer next. An independent replay, 7000 decimal comparisons and 158 focused Release cases passed. The installed native binary matched the qualified executable by process hash and returned HTTP 200 after a drain. Earlier live misses cannot be individually attributed from the event timestamps.
<!-- SECTION:NOTES:END -->
