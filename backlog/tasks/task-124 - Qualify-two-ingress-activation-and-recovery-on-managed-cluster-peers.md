---
id: TASK-124
title: Qualify two-ingress activation and recovery on managed cluster peers
status: Preparing
assignee:
  - '@gpt-6.2-astra'
created_date: '2026-11-18T20:32:00Z'
updated_date: '2026-11-28T23:45:00Z'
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
  - TASK-233
  - TASK-232
ordinal: 122000
---

## Description

<!-- SECTION:DESCRIPTION:BEGIN -->
Use the existing Ternary Bonsai resident for the first private peer. Favor smaller models on the weaker host. Additional models and performance tuning follow basic clustered service. Qualify the first fixed-placement pair of managed hosts. Both protected ingresses feed one queue and each manager retains exclusive execution on its physical host.
<!-- SECTION:DESCRIPTION:END -->

## Acceptance Criteria
<!-- AC:BEGIN -->
- [ ] #1 Through either ingress, request a model initially absent from the selected peer. Record host identity, exclusive residency change, verified target readiness and completed inference.
- [ ] #2 Fail one target activation while another request waits. Through the other ingress, observe successful alternate inference under a distinct fleet claim. A host reporting unknown occupancy rejects activation and receives zero launches.
- [ ] #3 Hold a primary or peer stream, switch/drain or refusal and prove other eligible private/remote inference reaches its capture endpoint before release; repeat reverse direction.
- [ ] #4 Partition, stale readiness and restart retain unresolved physical claims. No replay, cross-domain stall or unsafe actuation.
- [ ] #5 Pin installed binaries/configuration and actual host evidence; fixtures alone do not qualify a two-host deployment.
- [ ] #6 Keep the primary model resident and streaming while a known working smaller peer model serves through either ingress. Verify independent progress, configured fallback and preservation of the primary resident.
- [ ] #7 Record actual host/model fit, manager access boundary, protected ingress, external singleton writer and authorized cutover/rollback; failed prerequisites leave deployment unqualified.
<!-- AC:END -->

## Implementation Plan

<!-- SECTION:PLAN:BEGIN -->
Pin both managers, router, authorized scope and applied recipes. Record initial inventories and the primary worker identity. Start with the existing Bonsai resident. Submit ordinary requests through opposite ingresses while the primary is serving. Use a qualified peer recipe for the subsequent activation and recovery checks. Correlate original ticket, manager operation, physical worker, first delta and terminal. Observe primary deltas before and after the peer switch, then reverse the held domain.

Within the authorized maintenance window, exercise partition, failed activation, unknown occupancy and restart with an outstanding use. Count actual backend requests and compare physical uses, fallback and terminal records. Recheck both managers and restore recorded placement before releasing the hosts. Keep host results separate from controlled-process qualification.

Use synthetic prompts with separate credentials. Capture X-Inference-Ticket at each ingress, including readback through the opposite ingress. Match the original ticket to its manager operation, backend POST, SSE deltas and terminal. Share only redacted identifiers, timing and counts.

During re-enrollment, supply the previously valid retained partition observation across the new authority and issuer boundary. Verify that it cannot unlock a new use and that the current authority can read its own observation.
<!-- SECTION:PLAN:END -->

## Implementation Notes

<!-- SECTION:NOTES:BEGIN -->
The primary AIR endpoint routed ordinary streaming requests concurrently to DeepSeek on the primary and Ternary Bonsai on the peer. Each completed its own ticket, emitted 64 visible chunks and ended normally. Their content overlapped for 1.26 seconds. Both worker PIDs and start times matched across this run. DeepSeek reported 262144 tokens and one slot. Bonsai reported 8192 tokens and one slot, and a previous read measured 7.14 GiB in Radeon memory. The peer uses a private tunnel to its existing worker. Managed activation, dual protected ingress and fault recovery remain open.

An earlier tiny request without the intended floor selected the 32k DeepSeek profile and replaced the prior worker. An ordinary explicit 256k request restored the previous capacity before the successful overlap measurement. Larger peer models remain separate tuning work.
<!-- SECTION:NOTES:END -->
