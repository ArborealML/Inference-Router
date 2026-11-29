---
id: TASK-233
title: Manage the existing Bonsai peer through the standalone host manager
status: In Progress
assignee:
  - '@gpt-6.2-sol-lifecycle'
created_date: '2026-11-28T23:31:00Z'
updated_date: '2026-11-29T15:43:00Z'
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
Use the existing socket identity, task registration and terminal receipt from the threaded adapter. In the measured single-slot HIP fork, bind the original task before posting and claim it before slot selection changes prompt cache. Retain a cancellation tombstone across the popped, yielded and reposted task. Record every batch contribution by original ID, including prefill without output. Join the owning HIP scheduler with synchronization trimming disabled before slot reset or a deferred successor wake. Explicitly stop the HTTP reader before seal. Refuse ambiguous completion. Build against the pinned source and qualify normal delivery, pre-slot cancellation and both orders of descriptor closure and physical retirement. Keep the existing peer resident available through preparation.
<!-- SECTION:PLAN:END -->

## Implementation Notes

<!-- SECTION:NOTES:BEGIN -->
The [Bonsai adapter](https://github.com/ArborealML/Inference-Router/pull/140) passed CPU buffered, streamed, cancellation and terminal-order checks. Its HIP image linked on the peer, passed the non-root loader check and is available to the private daemon. The installed projector reproduced the exact single-slot launches, including image, arguments, device mappings and read-only mounts.

The ordinary router and backend independently reported 65,536 tokens on the existing worker. Only the 8,192-token catalog matches the installed initial floor. The independent 64k successor preserved the predecessor bytes. The production reader on the peer accepted the complete successor over isolated authenticated sockets and refused mixed floor/records or swapped role certificates.

The stock kernel guard refused the enclosing partition. The namespace keeper has additional effective device and network filters. A control bound to its subgroup passed, including rejection of an incorrect program ID. The render and compute devices have one incumbent holder. The installed held-reader accepted the original pristine digest before and after refusing the exact successor digest. The manager independently reported no operation. Align the partition and commission the approved worker through the supported lifecycle before displacing the existing resident.
<!-- SECTION:NOTES:END -->
