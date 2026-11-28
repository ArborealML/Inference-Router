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
The peer’s previous model directory held incomplete Flash Next shards and a different 27B. The two target Flash shards and model pack now match source digests. All 20 files of the configured 27B checkpoint match; the primary CUDA recipe requires two NVIDIA GPUs. The peer has 30 GiB system RAM and one 16 GiB AMD card plus an 8 GiB NVIDIA card.

The 27B Vulkan text-only Q8 export passed 1,024 sample comparisons covering both source bit widths. At 8,192 tokens and one lane, the native Vulkan worker streamed 16 reasoning deltas. A separate nonthinking request returned the visible word “ready” with a normal stop. Per-process GPU telemetry recorded 6.06 GiB resident. The first run measured prefill at 1.30 tokens/s and decode at 0.65. The HIP worker loaded exact Flash Next IQ3_S with an 8,192-token lane. Its first request returned zero tokens. Strata measured 370 random n-gram rows per second on the rotational archive and stopped after 601 seconds of silence. The identical n-gram shard on the system SSD measured 7,064 rows/s. Flash then returned “ready” with normal stop; first visible output arrived 351 seconds after cold launch, with 7.84 GiB of worker VRAM. Both results cover direct backends at one 8,192-token lane. Manager enrollment, simultaneous routing, fallback and rollback remain open.
<!-- SECTION:NOTES:END -->
