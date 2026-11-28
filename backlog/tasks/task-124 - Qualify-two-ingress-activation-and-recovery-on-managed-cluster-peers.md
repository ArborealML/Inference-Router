---
id: TASK-124
title: Qualify two-ingress activation and recovery on managed cluster peers
status: Blocked
assignee:
  - '@gpt-6.2-astra'
created_date: '2026-11-18T20:32:00Z'
updated_date: '2026-11-28T19:24:00Z'
labels: []
milestone: m-6
dependencies:
  - TASK-122
  - TASK-114
  - TASK-118
  - TASK-51
  - TASK-227
ordinal: 122000
---

## Description

<!-- SECTION:DESCRIPTION:BEGIN -->
The physical run waits for Claire’s disposition on the protected peer weight listing and optional idle GPU window in TASK-227. Qualify the first fixed-placement pair of managed hosts. Either ingress reaches one queue and each manager retains exclusive execution on its host.
<!-- SECTION:DESCRIPTION:END -->

## Acceptance Criteria
<!-- AC:BEGIN -->
- [ ] #1 Through either ingress, request a model initially absent from the selected peer. Record host identity, exclusive residency change, verified target readiness and completed inference.
- [ ] #2 Fail one target activation while another request waits. Through the other ingress, observe successful alternate inference under a distinct fleet claim. A host reporting unknown occupancy rejects activation and receives zero launches.
- [ ] #3 Hold a primary or peer stream, switch/drain or refusal and prove other eligible private/remote inference reaches its capture endpoint before release; repeat reverse direction.
- [ ] #4 Partition, stale readiness and restart retain unresolved physical claims. No replay, cross-domain stall or unsafe actuation.
- [ ] #5 Pin installed binaries/configuration and actual host evidence; fixtures alone do not qualify a two-host deployment.
- [ ] #6 Keep primary DeepSeek resident and streaming while the peer serves both qualified Qwen models in turn through either ingress; verify simultaneous progress, configured fallback and no silent primary eviction.
- [ ] #7 Record actual host/model fit, manager access boundary, protected ingress, external singleton writer and authorized cutover/rollback; failed prerequisites leave deployment unqualified.
<!-- AC:END -->

## Implementation Plan

<!-- SECTION:PLAN:BEGIN -->
Pin both managers, router, authorized scope and applied recipes. Record initial inventories and the primary worker identity. Keep DeepSeek streaming. Submit the two peer Qwen models in succession through opposite ingresses. Correlate original ticket, manager operation, physical worker, first delta and terminal. Observe primary deltas before and after the peer switch, then reverse the held domain.

Within the authorized maintenance window, exercise partition, failed activation, unknown occupancy and restart with an outstanding use. Count actual backend requests and compare physical uses, fallback and terminal records. Recheck both managers and restore recorded placement before releasing the hosts. Keep host results separate from controlled-process qualification.

Use synthetic prompts with separate credentials. Capture X-Inference-Ticket at each ingress, including readback through the opposite ingress. Match the original ticket to its manager operation, backend POST, SSE deltas and terminal. Share only redacted identifiers, timing and counts.
<!-- SECTION:PLAN:END -->

## Implementation Notes

<!-- SECTION:NOTES:BEGIN -->
The primary answered its health and catalog endpoints. Its installed generation listed all three targets on primary engines. The saved configuration projects thirteen tiers. One tier labeled 256k declares 256000 tokens. Others declare 262144.

Read-only inspection on the peer found Linux, about 30 GiB system memory, an 8 GiB NVIDIA device and a 16 GiB AMD device with a local HIP image. The primary 27B recipe requests two NVIDIA devices. Copying it unchanged cannot qualify that allocation. The peer’s older HIP and Flash measurements concern different weights or settings. The two exact payloads, peer recipe, manager enrollment and simultaneous residency remain unverified. Standard manager service and executable locations checked on the peer held no installation. The AMD render node and KFD device were identified. The current primary model, pack and MTP directories for Flash Next total 86.9 GB; the 27B model directory contains 15.8 GB. These are staged source sizes. Peer runtime overhead and measured fit remain unknown.

TASK-219 completed the independent installed-router control. Physical acceptance still requires scoped cutover, rollback, two protected ingresses, verified host inventory and an external singleton writer.
<!-- SECTION:NOTES:END -->
