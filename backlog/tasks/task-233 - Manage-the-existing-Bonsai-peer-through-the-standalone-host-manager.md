---
id: TASK-233
title: Manage the existing Bonsai peer through the standalone host manager
status: In Progress
assignee:
  - '@gpt-6.2-sol-lifecycle'
created_date: '2026-11-28T23:31:00Z'
updated_date: '2026-11-29T15:26:00Z'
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
The [adapter](https://github.com/ArborealML/Inference-Router/pull/140) passed full CPU buffered, streamed, cancellation and terminal-order checks. The HIP image linked on the peer, passed non-root loader checks and is present in the private daemon. The installed observer prepared the reservation and projected one exact 8192-token, single-slot launch after the profile declared its Docker settings. The image, argv, two device mappings and read-only mounts match the candidate. Next establish independently protected host authority and verify a real request and retirement through the installed manager.

The peer now serves the configured 65,536-token single-slot model. The router and the backend independently report this capacity. The installed stock projector reproduces the staged 64k launch exactly. Both 8k and staged 64k catalogs claim the initial revision; only the 8k record and floor match the active authority files. Authenticated startup against the installed readers accepted 8k and refused the staged 64k launch. A separate offline 64k successor preserved the old bytes and exact worker plan. The production catalog reader accepted the complete successor and refused each mixed records/floor pair. The installed stock reader also accepted the complete successor on isolated peer sockets using two disposable certificates and refused swapped role pins. Independent live commissioning and physical custody still precede installation. Retain the existing resident.
<!-- SECTION:NOTES:END -->
