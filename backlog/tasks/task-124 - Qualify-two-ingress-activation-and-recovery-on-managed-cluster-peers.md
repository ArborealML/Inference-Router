---
id: TASK-124
title: Qualify two-ingress activation and recovery on managed cluster peers
status: Preparing
assignee:
  - '@gpt-6.2-astra'
created_date: '2026-11-18T20:32:00Z'
updated_date: '2026-11-28T20:44:00Z'
labels: []
milestone: m-6
dependencies:
  - TASK-122
  - TASK-114
  - TASK-118
  - TASK-51
  - TASK-227
  - TASK-228
  - TASK-229
ordinal: 122000
---

## Description

<!-- SECTION:DESCRIPTION:BEGIN -->
Both peer models have completed physical fit checks. The coordinator is preparing the manager enrollment for those measured recipes. Qualify the first fixed-placement pair of managed hosts. Both protected ingresses feed one queue and each manager retains exclusive execution on its physical host.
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
The configured source checkpoints and runtime inputs were staged and verified against their hashes. The peer needed a text-only Q8 export for the 27B model; sampled weights covered both source precision groups. The Vulkan worker streamed a visible answer and normal terminal. The exact Flash Next IQ3_S worker reached readiness on rotational storage, then timed out before its first token. The same n-gram shard on SSD produced a visible answer and normal terminal. Both original requests were observed at the backend and both GPU processes showed resident allocations.

This qualifies direct text serving at one 8,192-token lane per recipe. Cold latency remains high. Private receipts hold the measured inventory and fingerprints. The candidate native CLI accepts the complete two-engine catalog in TOML and JSON. Offline generic enrollment accepts both frozen launches. The existing initial pair rejects their device coverage. TASK-229 owns first-resident commissioning. Before exclusive activation, drain the existing peer GPU service and preserve its rollback. Simultaneous routing, fallback and rollback remain open.
<!-- SECTION:NOTES:END -->
