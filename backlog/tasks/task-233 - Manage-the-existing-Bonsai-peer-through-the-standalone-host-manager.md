---
id: TASK-233
title: Manage the existing Bonsai peer through the standalone host manager
status: Waiting
assignee:
  - '@gpt-6.2-astra'
created_date: '2026-11-28T23:31:00Z'
updated_date: '2026-11-29T17:06:00Z'
labels: []
milestone: m-6
dependencies:
  - TASK-254
priority: high
ordinal: 232000
---

## Description

<!-- SECTION:DESCRIPTION:BEGIN -->
Wait for TASK-254 to qualify an independently authorized worker at the Docker create-to-start boundary. The primary router can already stream from the peer’s current private service. Physical acceptance requires the standalone manager to own the same measured worker and preserve safe rollback.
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
The [Bonsai adapter](https://github.com/ArborealML/Inference-Router/pull/140) passed CPU buffered, streaming, cancellation and terminal-order checks. The peer’s non-root HIP image and projected recipe match; the running service reports 65,536 tokens in one slot. The installed initial authorization instead requires 8,192. A separate 64k successor passed isolated authenticated reader tests, but its digest was correctly refused by the live pristine reader. The original authorization was rechecked and the manager remained idle.

The incumbent’s executable and three mapped libraries matched their expected inodes and digests. Its PID, launch stamp, image, entrypoint and mounted weights remained intact. Physical rollback and a manager-owned ordinary request remain open.

On the peer, stock Docker with the systemd driver changed the governing slice’s program IDs and attached additional child filters. A disposable signed Linux guest isolated the next trial. With the same Docker version, cgroupfs and a delegated service, the parent and keeper had identical device and network filter IDs before launch, while the test container ran and after stop. The nonprivileged worker inherited them and added one device filter. The existing guard correctly refuses it. Independent review is evaluating exact member-specific enrollment and custody across launch. The guest used no GPU and did not change the peer daemon.
<!-- SECTION:NOTES:END -->
