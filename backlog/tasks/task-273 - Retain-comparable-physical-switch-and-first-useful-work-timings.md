---
id: TASK-273
title: Retain comparable physical switch and first useful work timings
status: In Progress
assignee:
  - '@gpt-6.2-sol-lifecycle'
created_date: '2026-12-04T02:45:00Z'
updated_date: '2026-12-04T02:51:00Z'
labels: []
milestone: m-5
dependencies: []
priority: high
ordinal: 272000
---

## Description

<!-- SECTION:DESCRIPTION:BEGIN -->
Correlate the physical group drain and target startup with observed useful work, and measure how long a tool takes to return.
<!-- SECTION:DESCRIPTION:END -->

## Acceptance Criteria
<!-- AC:BEGIN -->
- [ ] #1 An outgoing sibling stop and incoming verified startup appear exactly once in one correlated transition.
- [ ] #2 First forward, observed prefill, first semantic output and completion preserve unknown or failed outcomes.
- [ ] #3 Bounded numeric history survives restart with compatible configuration and discards incompatible samples. Tool return and observed reused tokens are attributable.
<!-- AC:END -->

## Implementation Plan

<!-- SECTION:PLAN:BEGIN -->
Extend existing measurement hooks, retain bounded off-path summaries and exercise cold, warm, aborted and restarted fixtures.
<!-- SECTION:PLAN:END -->

## Implementation Notes

<!-- SECTION:NOTES:BEGIN -->
Design review requires correlation to the first invocation, detection of semantic output and numerical durations across restarts. Store censored tool intervals separately from observed returns.
<!-- SECTION:NOTES:END -->
