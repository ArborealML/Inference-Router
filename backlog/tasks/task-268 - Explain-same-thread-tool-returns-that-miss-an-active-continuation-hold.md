---
id: TASK-268
title: Explain same-thread tool returns that miss an active continuation hold
status: In Progress
assignee:
  - '@gpt-6.2-sol-scheduling'
created_date: '2026-12-02T10:35:00Z'
updated_date: '2026-12-02T10:44:00Z'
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
Disposable Pi replays 1.0 and 1e0 as 1 inside tool arguments. With a 25–50 ms return the production matcher rejects the otherwise identical call and dispatches a peer after 500 ms. The unchanged 1 control claims immediately. A changed prior message and a new user turn correctly use ordinary admission. Compare numeric values losslessly in the tool argument fingerprint. Keep distinct values and signed zero distinct. Metadata alone cannot attribute the live cases.
<!-- SECTION:NOTES:END -->
