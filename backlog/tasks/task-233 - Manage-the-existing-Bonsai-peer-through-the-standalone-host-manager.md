---
id: TASK-233
title: Manage the existing Bonsai peer through the standalone host manager
status: In Progress
assignee:
  - '@gpt-6.2-sol-lifecycle'
created_date: '2026-11-28T23:31:00Z'
updated_date: '2026-11-29T16:27:00Z'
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
The [Bonsai adapter](https://github.com/ArborealML/Inference-Router/pull/140) passed CPU buffered, streaming, cancellation and terminal-order checks. Its HIP image passed non-root loader checks on the peer. The stock projector reproduced both reviewed launch plans, including image, arguments, devices and mounts. The ordinary router and incumbent backend reported 65,536 tokens in one slot.

Only the 8,192-token catalog matches the installed initial floor. A separate 64k successor preserved predecessor bytes. The stock reader accepted it on isolated authenticated sockets and refused mixed records/floors or swapped certificates. The live held-reader accepted the original pristine digest before and after refusing the exact successor digest. The manager reported no operation.

The stock kernel guard refused the real slice because the keeper has additional effective filters. A disposable CPU-only Docker test reproduced different filter sets for the governing slice, keeper and container. Even after three seconds of stable parent IDs, they changed across launch. Systemd cleanup also replaced the original slice’s IDs. All disposable resources were removed. The reviewed next layout requires an isolated control plane.

The live incumbent retained the same PID and launch stamp. Verified its executable and three mapped libraries by inode and digest, its retained container and image, and the candidate’s exact entrypoint, non-root identity and shared weights inode. A physical stop/restore and manager-owned request remain open.

Independent review confirmed the current refusal. The next layout trial needs an isolated control plane, a supervisor-owned delegated subtree and explicit verification of worker chains throughout a real launch. Preserve the already commissioned initial plan. The peer’s current daemon uses the systemd driver. A disposable unprivileged emulator confirmed KVM availability without a host package install. Guest launch, the isolated daemon and physical acceptance are outstanding.
<!-- SECTION:NOTES:END -->
