---
id: TASK-222
title: Let buffered CLI inference receive AIR's queue or execution result
status: Testing
assignee:
  - '@gpt-6.2-astra'
created_date: '2026-11-28T17:11:00Z'
labels: []
milestone: m-3
dependencies: []
priority: high
ordinal: 221000
---

## Description

<!-- SECTION:DESCRIPTION:BEGIN -->
The buffered inference client aborts after 100 seconds before a queued request can receive the router's five-minute admission result. Only inference commands share this lifetime.
<!-- SECTION:DESCRIPTION:END -->

## Acceptance Criteria
<!-- AC:BEGIN -->
- [ ] #1 The stock buffered CLI receives the server's structured 408 for an unavailable model and relinquishes its queue place.
- [ ] #2 An already dispatched inference can finish after the queue window, and cancelling the CLI closes the active request.
<!-- AC:END -->

## Implementation Plan

<!-- SECTION:PLAN:BEGIN -->
Remove the implicit response timeout for inference and preserve caller cancellation. Exercise the actual CLI against a loopback server. Compare the old and corrected client on the same five-minute queued request.
<!-- SECTION:PLAN:END -->

## Implementation Notes

<!-- SECTION:NOTES:BEGIN -->
[Buffered CLI correction](https://github.com/ArborealML/Inference-Router/pull/112) passed 82 focused Release tests at source and on its integrated candidate. Against the released router, the prior stock client aborted after 101.254 seconds. At 70a096e the chat client received the server’s HTTP 408 after 300.094 seconds. The original was queued at 299 seconds and left no queue occupancy or upstream POSTs. A SIGINT check on the corrected client closed a held loopback connection.
<!-- SECTION:NOTES:END -->
