---
id: TASK-223
title: Make the elapsed queue deadline regression deterministic in CI
status: Done
assignee:
  - '@gpt-6.2-astra'
created_date: '2026-11-28T17:16:00Z'
labels: []
milestone: m-3
dependencies: []
priority: high
ordinal: 222000
---

## Description

<!-- SECTION:DESCRIPTION:BEGIN -->
The [post-merge CI run](https://github.com/ArborealML/Inference-Router/actions/runs/46169044629) at c0067f5 failed the Release Test step in build + test (ubuntu-24.04). DispatchDeadlineUsesElapsedTimeWhenTheWallClockMoves read a null error where it expected deadline_exceeded.
<!-- SECTION:DESCRIPTION:END -->

## Acceptance Criteria
<!-- AC:BEGIN -->
- [x] #1 The isolated scan proves that moving UTC cannot expire a queued ticket and elapsed equality produces deadline_exceeded without dispatch.
- [x] #2 The formerly failing test passes in hosted CI on the corrected revision.
<!-- AC:END -->

## Implementation Plan

<!-- SECTION:PLAN:BEGIN -->
Control both timer callbacks and the monotonic clock. Check terminal publication ordering and preserve the separate timer expiry and exactly-once tests. Run the named Release test and focused QueueDispatchTests. Verify the full hosted CI run.
<!-- SECTION:PLAN:END -->

## Implementation Notes

<!-- SECTION:NOTES:BEGIN -->
The manual clock inherited a real timer. It could remove a ticket while the scan still observed an unpublished error. At 5a6f255 a controlled timer holds that boundary. The two affected Release test classes passed 37/37. [Main after ingress](https://github.com/ArborealML/Inference-Router/actions/runs/46170039702) reproduced the same failure before the repair. The [merged fix](https://github.com/ArborealML/Inference-Router/pull/112) passed [2,672 regular checks and six isolated executable cases](https://github.com/ArborealML/Inference-Router/actions/runs/46169822791).
<!-- SECTION:NOTES:END -->
