---
id: TASK-268
title: Explain same-thread tool returns that miss an active continuation hold
status: Waiting
assignee:
  - '@gpt-6.2-astra'
created_date: '2026-12-02T10:35:00Z'
updated_date: '2026-12-02T11:06:00Z'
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
- [ ] #1 A controlled trace distinguishes a timely matching tool return, a timely nonmatching request and an expired offer without inspecting a live transcript.
- [ ] #2 Any confirmed false rejection has a focused regression test and an ordinary peer still gets its bounded turn.
<!-- AC:END -->

## Implementation Plan

<!-- SECTION:PLAN:BEGIN -->
Use a disposable Pi and a local fixture with an already queued peer. Compare exact matching, rewritten prior history and contention priority. Identify the specific cause where evidence permits and preserve the existing fairness rules.
<!-- SECTION:PLAN:END -->

## Implementation Notes

<!-- SECTION:NOTES:BEGIN -->
Wake: hosted build and merge of the [standalone fix](https://github.com/ArborealML/Inference-Router/pull/214). Pi's decimal-to-integer replay previously let a peer bypass a tool return at 25 ms. The repaired one-slot fixture inverts this order and gives the peer the next turn. An independent replay, 7000 numeric checks and 158 focused standalone Release cases passed. The installed standalone native binary was verified by process hash and HTTP 200 after draining accepted work. Earlier live misses cannot be attributed from timestamps alone.
<!-- SECTION:NOTES:END -->
