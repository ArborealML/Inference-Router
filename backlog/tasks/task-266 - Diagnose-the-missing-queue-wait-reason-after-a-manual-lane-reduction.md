---
id: TASK-266
title: Diagnose the missing queue wait reason after a manual lane reduction
status: Waiting
assignee:
  - '@gpt-6.2-astra'
created_date: '2026-12-02T09:49:00Z'
updated_date: '2026-12-12T00:06:00Z'
labels: []
dependencies: []
references:
  - tests/Arboreal.InferenceRouter.Tests/ConfigReloadWireTests.Concurrency.cs
priority: high
ordinal: 265000
---

## Description

<!-- SECTION:DESCRIPTION:BEGIN -->
Awaiting hosted Release qualification and independent review of the dispatch wake. A manual lane reduction could leave the queued peer without current wait advice for the lifetime of the active forward.
<!-- SECTION:DESCRIPTION:END -->

## Acceptance Criteria
<!-- AC:BEGIN -->
- [ ] #1 Reproduce the first missed transition on a clean baseline, then verify that the blocked request reports the applicable constraint and resumes when the limit increases.
<!-- AC:END -->

## Implementation Plan

<!-- SECTION:PLAN:BEGIN -->
On the current Release baseline hold a reservation at one lane, enqueue the peer under the reduced limit, then force physical use to start between observation and wait publication. Check selection, current queue state and wait evidence independently. Compare with the inverse ordering. Identify whether a relevant change invalidates advice without waking dispatch or only the test has an incorrect assumption. If the scheduler misses a wake, arrange one reevaluation on the relevant change, respecting lock order and avoiding polling or stale advice. Keep the original test, require the applicable wait reason and prove that increasing the limit admits the peer before either finishes. Use fake handlers only, check focused regressions and hosted CI.
<!-- SECTION:PLAN:END -->

## Implementation Notes

<!-- SECTION:NOTES:BEGIN -->
Plan review required both publication orderings. On af5eed8a the original case timed out after 20 seconds. In the isolated 79e2800c Release run an early forward left the reason empty and a later one left dispatch asleep. The same two tests with 257841a1 now verify engine_concurrency_limit, queue and event agreement, and real admission after raising the limit before either completion. Independent review dispatched for 79e2800c and 257841a1. The combined c4288341 Release run passed 358/358 including all 14 manual concurrency cases.
<!-- SECTION:NOTES:END -->
