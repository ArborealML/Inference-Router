---
id: TASK-233
title: Manage the existing Bonsai peer through the standalone host manager
status: Preparing
assignee:
  - '@gpt-6.2-astra'
created_date: '2026-11-28T23:31:00Z'
updated_date: '2026-11-29T00:24:00Z'
labels: []
milestone: m-6
dependencies: []
priority: high
ordinal: 232000
---

## Description

<!-- SECTION:DESCRIPTION:BEGIN -->
The primary router can already stream from the peer’s running Bonsai through a private transport. Qualify the same measured HIP llama-server with the standalone manager, keeping the operator’s current resident available until a replacement and rollback are ready.
<!-- SECTION:DESCRIPTION:END -->

## Acceptance Criteria
<!-- AC:BEGIN -->
- [ ] #1 A normal request through the authoritative writer reaches Bonsai through its authenticated peer manager, produces visible output and a terminal, and resolves to the single verified 8,192-token slot.
- [ ] #2 The host retains the original use across disconnect and cancellation until physical work ends. An ambiguous or stale result leaves the host occupied, and recovery cannot duplicate generation.
- [ ] #3 The installed process and device evidence identify the actual worker and exact serving recipe. Preserve the original working installation and qualify rollback.
<!-- AC:END -->

## Implementation Plan

<!-- SECTION:PLAN:BEGIN -->
Start with the exact running HIP llama-server and its source. Compare accepted-connection, queue, cancellation, slot release and HIP completion points against existing AIR broker support. Use the smallest supported integration that binds these events to an original request. Qualify the change off-host before a bounded cutover, then exercise the two ingresses in the cluster qualification.
<!-- SECTION:PLAN:END -->

## Implementation Notes

<!-- SECTION:NOTES:BEGIN -->
Source readback of the running HIP llama-server shows that the response reader posts cancellation to the task queue. The server handles cancellation by releasing the matching slot. Slot release marks it idle and resets it before its release callback. A normal response also sends the final output before releasing the slot. None of those events alone establishes device completion. Bind the original task before reset, distinguish never-started queued cancellations, and verify device completion in the server execution path before the host manager frees the use. Check the llama context synchronization fast path against the measured backend.
<!-- SECTION:NOTES:END -->
