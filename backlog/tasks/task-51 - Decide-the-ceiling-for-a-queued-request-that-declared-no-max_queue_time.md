---
id: TASK-51
title: Bound queue admission when a caller supplies no deadline
status: Done
assignee:
  - '@gpt-6.2-astra'
created_date: '2026-11-17T19:15:00Z'
updated_date: '2026-11-28T17:07:00Z'
labels:
  - scheduling
  - wire
milestone: m-3
dependencies: []
priority: high
ordinal: 51000
---

## Description

<!-- SECTION:DESCRIPTION:BEGIN -->
Every accepted request needs a finite queue wait, including requests through the ordinary HTTP endpoint with no deadline option. The fixed-placement rollout depends on this guarantee. Decision 25 applies equally when a configured engine stays unhealthy and when a healthy forwarding engine never loads a declared model.
<!-- SECTION:DESCRIPTION:END -->

## Acceptance Criteria
<!-- AC:BEGIN -->
- [x] #1 SPEC 7 and 14.1 state the chosen posture for a queued request with no declared ceiling, with its reason
- [x] #2 the worst case is a number in SPEC, not a promise: what a caller waits when nothing serves it
- [x] #3 a test pins whichever posture is chosen, including the case with no option set
- [x] #4 The chosen posture names the `auto_switch = false` case: a request for a declared model no loaded engine reports has no switch to wait for, and its bound is the same number
<!-- AC:END -->

## Implementation Plan

<!-- SECTION:PLAN:BEGIN -->
Resolve an omitted queue budget to five minutes at admission and anchor it to the original monotonic enqueue timestamp. An explicit finite SDK budget keeps its current meaning. The HTTP adapter already omits the option. Keep the narrower protected ingress lifetime and running inference, switch and response timeouts independent. Preserve fast refusal of an impossible model.

Use the same effective duration in the ordinary timer, queue scan, exact dispatch and settlement. Compare elapsed time at or beyond the boundary consistently. Use the injected clock for timer scheduling as well as elapsed time. At elapsed equality refuse dispatch. Explicit nonpositive windows expire immediately. Replace the test that required one extra tick for zero with a positive-window wall-clock control. Never grant a fresh queue window on a scan, priority change or forwarded retry.

Exercise the HTTP no-option path with a controlled clock and both unavailable-engine conditions. Pin queued just before expiry, one 408 deadline_exceeded at the boundary, one terminal event, zero upstream POSTs and returned capacity. Race expiry with exact dispatch and cancellation, verify that an already streaming request survives the queue deadline, and preserve a longer explicit SDK window.
<!-- SECTION:PLAN:END -->

## Implementation Notes

<!-- SECTION:NOTES:BEGIN -->
[Finite queue admission](https://github.com/ArborealML/Inference-Router/pull/111) passed 428 source and 203 integrated Release tests. With the stock server at dbed2e4, the HTTP client still had its original request queued at 299 seconds and received HTTP 408 deadline_exceeded at 300.056 seconds. Its queue was empty and the healthy forwarding backend received zero inference POSTs. The earlier Native AOT process still held the same no-option request at 301 seconds. [Hosted CI](https://github.com/ArborealML/Inference-Router/actions/runs/46168289005) passed 2,668 regular checks and all four isolated process checks before merge. The stock buffered CLI inherited its own 100-second HTTP timeout. TASK-222 owns that client fix.
<!-- SECTION:NOTES:END -->
