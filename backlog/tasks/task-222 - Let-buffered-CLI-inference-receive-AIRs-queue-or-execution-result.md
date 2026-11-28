---
id: TASK-222
title: Let buffered CLI inference receive AIR's queue or execution result
status: Done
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
Buffered inference clients wait for the router’s admission or execution result until the caller cancels.
<!-- SECTION:DESCRIPTION:END -->

## Acceptance Criteria
<!-- AC:BEGIN -->
- [x] #1 The stock buffered CLI receives the server's structured 408 for an unavailable model and relinquishes its queue place.
- [x] #2 An already dispatched inference can finish after the queue window, and cancelling the CLI closes the active request.
<!-- AC:END -->

## Implementation Plan

<!-- SECTION:PLAN:BEGIN -->
Remove the implicit response timeout for inference and preserve caller cancellation. Exercise the actual CLI against a loopback server. Compare the old and corrected client on the same five-minute queued request.
<!-- SECTION:PLAN:END -->

## Implementation Notes

<!-- SECTION:NOTES:BEGIN -->
[Buffered CLI correction](https://github.com/ArborealML/Inference-Router/pull/112) passed 82 focused Release tests at source and on its integrated candidate. Against the released router, the prior stock client aborted after 101.254 seconds. The tested CLI entry point matches the merged b71f08c source byte for byte. It received the server’s HTTP 408 after 300.094 seconds. The original was queued at 299 seconds and left no queue occupancy or upstream POSTs. The Native AOT completion client stayed connected to a loopback server for 301.068 seconds, received the buffered result and exited successfully. A second end-to-end check sent an ordinary buffered completion through the stock CLI and router to a loopback backend. The original queued, dispatched after 1.891 seconds, stayed connected for 301.027 seconds after dispatch, printed the captured completion and exited 0. The backend received one POST and the queue emptied. SIGINT closed a separate held connection. The [board CI job](https://github.com/ArborealML/Inference-Router/actions/runs/46170796733/job/141058554002) rejected a local-only evidence reference. The published merge supplies that reference.
<!-- SECTION:NOTES:END -->
