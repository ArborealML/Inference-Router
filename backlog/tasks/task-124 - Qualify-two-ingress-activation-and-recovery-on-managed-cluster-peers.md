---
id: TASK-124
title: Qualify two-ingress activation and recovery on managed cluster peers
status: Preparing
assignee:
  - '@gpt-6.2-astra'
created_date: '2026-11-18T20:32:00Z'
updated_date: '2026-11-28T19:04:45Z'
labels: []
milestone: m-6
dependencies:
  - TASK-122
  - TASK-114
  - TASK-118
  - TASK-51
ordinal: 122000
---

## Description

<!-- SECTION:DESCRIPTION:BEGIN -->
Qualify the first fixed-placement pair of managed hosts. The coordinator is checking the installed catalog, peer runtime and model fit against the deployment requirements. Either ingress must reach one queue while each manager retains exclusive execution on its host.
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
Pin the installed router and manager binaries, applied catalog, writer grant and both physical domains. Select each peer recipe from measured context and slots. Capture the initial manager inventories and the primary DeepSeek worker identity. Use ordinary streaming POST /v1/chat/completions, recording ingress, X-Inference-Ticket, stream deltas and terminal for each original. Keep prompts and credentials out of the shared evidence.

Keep the DeepSeek stream open. Submit Qwen 27B through one ingress and Flash Next through the other after the first has started. Correlate each original with the authoritative queue, manager operation, broker use and responding peer worker. Observe DeepSeek deltas on both sides of the peer switch and the same primary worker throughout. Reverse which domain has a held request. Read the original ticket from either ingress. Count backend requests to distinguish independent progress from replay.

During the authorized maintenance window exercise unavailable peer, unknown occupancy, failed activation and restart with an outstanding use. Record the configured fallback result and whether any launch occurred. Compare original ticket and terminal counts against physical uses and backend receipts. Verify other eligible work finishes before lifting the fault. Restore the recorded placement and recheck both managers before releasing the hosts. Retain controlled-process results separately from measurements on the installed pair.
<!-- SECTION:PLAN:END -->

## Implementation Notes

<!-- SECTION:NOTES:BEGIN -->
The primary answered its health and catalog endpoints. Its installed generation listed all three targets on primary engines. The saved configuration projects thirteen tiers. One tier labeled 256k declares 256000 tokens. Others declare 262144.

Read-only inspection on the peer found Linux, about 30 GiB system memory, an 8 GiB NVIDIA device and a 16 GiB AMD device with a local HIP image. The primary 27B recipe requests two NVIDIA devices. Copying it unchanged cannot qualify that allocation. The peer’s older HIP and Flash measurements concern different weights or settings. The two exact payloads, peer recipe, manager enrollment and simultaneous residency remain unverified. Standard manager service and executable locations checked on the peer held no installation. No host changes were made.

TASK-219 completed the independent installed-router control. Physical acceptance still requires scoped cutover, rollback, two protected ingresses, verified host inventory and an external singleton writer.
<!-- SECTION:NOTES:END -->
