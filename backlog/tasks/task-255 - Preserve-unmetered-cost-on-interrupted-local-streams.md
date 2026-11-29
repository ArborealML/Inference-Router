---
id: TASK-255
title: Preserve unmetered cost on interrupted local streams
status: Done
assignee:
  - '@gpt-6.2-astra'
created_date: '2026-11-29T18:37:00Z'
updated_date: '2026-11-29T18:42:00Z'
labels: []
dependencies: []
priority: high
ordinal: 254000
---

## Description

<!-- SECTION:DESCRIPTION:BEGIN -->
Pi can complete a tool call before AIR records stream cancellation. A confirmed unmetered execution should still have zero incremental cost. Preserve genuine uncertainty for metered and mixed-route attempts.
<!-- SECTION:DESCRIPTION:END -->

## Acceptance Criteria
<!-- AC:BEGIN -->
- [x] #1 An interrupted stream on a confirmed unmetered route reports verified zero and produces no Pi cost warning.
- [x] #2 The same model on a metered route with missing evidence remains unpriced, including after prior possible commercial sends.
- [x] #3 A real Pi tool turn and a server terminal-ticket fixture reproduce both sides of the decision.
<!-- AC:END -->

## Implementation Plan

<!-- SECTION:PLAN:BEGIN -->
Return the existing local receipt for eligible terminal tickets that already selected an unmetered route. In Pi validate this receipt for interrupted streams with the existing request, route and exposure checks. Qualify the deployed behavior with the same model eligible for local and metered serving.
<!-- SECTION:PLAN:END -->

## Implementation Notes

<!-- SECTION:NOTES:BEGIN -->
The [implementation and regression tests](https://github.com/ArborealML/Inference-Router/pull/200) cover completed Pi tool turns that AIR classifies as cancelled or failed. The 27 filtered native cases passed on mainline and on the runtime backport. The stock Pi fixture verified local and metered outcomes for the same model and retained the session total after reopening. Independent review confirmed route assignment and cost snapshot use the same lock and that possible commercial exposure prevents attribution as zero.
<!-- SECTION:NOTES:END -->
