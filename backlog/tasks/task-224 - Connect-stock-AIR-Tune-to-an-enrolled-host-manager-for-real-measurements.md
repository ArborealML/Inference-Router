---
id: TASK-224
title: Connect stock AIR Tune to an enrolled host manager for real measurements
status: In Progress
assignee:
  - '@gpt-6.2-sol-config'
created_date: '2026-11-28T17:47:00Z'
updated_date: '2026-11-28T20:16:00Z'
labels: []
milestone: m-14
dependencies:
  - TASK-170
priority: high
ordinal: 223000
---

## Description

<!-- SECTION:DESCRIPTION:BEGIN -->
Connect the released Tune command to an exclusively reserved, observed engine on one physical host. The implementer is wiring the singleton CLI, protected manager lease and cancellation path for an enrolled single-lane Maya recipe. TASK-154 owns measurements on installed hardware.
<!-- SECTION:DESCRIPTION:END -->

## Acceptance Criteria
<!-- AC:BEGIN -->
- [ ] #1 A released CLI can acquire an enrolled idle domain through its router and host manager. A busy, untrusted or unenrolled domain receives zero benchmark requests and preserves ongoing work.
- [ ] #2 The host manager verifies host, model, recipe and generation, enforces exclusive physical use and binds each count, inference and observation to the original request and lease.
- [ ] #3 Return measured model output, prefill, decode and overlap where supported. Missing or uncorrelated observations remain unavailable and cannot produce a recommendation.
- [ ] #4 Cancellation, disconnect and restart fence unresolved use. Ordinary serving resumes after authoritative settlement and release. The router can continue serving an independent domain.
- [ ] #5 Exercise the released CLI, router and host manager with a disposable backend. Count actual requests, verify the resource exclusion and resume serving afterward.
<!-- AC:END -->

## Implementation Plan

<!-- SECTION:PLAN:BEGIN -->
Authorize a domain and exact recipe on the direct protected writer. Record the original acquisition before its first RPC. Fence preparations and first writes locally and reserve exclusion at the broker before checking idle inventory. Issue bounded counts and leased observations with tracked uses. Drain both during release. Ambiguous replies retain the original claim across restart.

Bind each count to final native prompt preparation. Verify token parity, actual output allowance and every native begin, retry, completion and cleanup against the original generation request. Keep service output, SSE usage and native decode work separate. A passing run sends one warmup and three measured originals. A retry, clamp, missing native evidence or unaccounted instrumentation loss invalidates that sample. Persist physical cleanup independently of metrics. Require exact descriptor retirement or both original processes exiting with no inheritor.

Qualify the shipped singleton CLI, writer and manager with an instrumented disposable backend. Interrupt the actual CLI and verify release. Cover count/release races, lost replies, budget exhaustion, worker replacement, withheld evidence and independent domain progress. Retain existing request limits. Verify stock backend instrumentation and actual machine fit before hardware measurement.
<!-- SECTION:PLAN:END -->

## Implementation Notes

<!-- SECTION:NOTES:BEGIN -->
The [stock Tune candidate](https://github.com/ArborealML/Inference-Router/pull/124) at 779ed8a passed 182 runnable Release and 50 native checks. The [first isolated run](https://github.com/ArborealML/Inference-Router/actions/runs/46180926441) refused admission after challenge exhaustion. The recovery correction at eea02b2 passed 90 runnable focused and 40 published-client checks.

The [isolated run](https://github.com/ArborealML/Inference-Router/actions/runs/46182893075) recorded zero manager counts. The exact native CLI sent 174,239 bytes to a writer with a 131,072-byte ceiling and received HTTP 413 before count work. Count fitting now respects the enrolled byte ceiling. The correction at ef95f01 passed 138 focused cases and 40 published-client checks. The [stock run](https://github.com/ArborealML/Inference-Router/actions/runs/46185137064) passed reserve drift. Its successful singleton control instead terminated inconclusive after four count receipts, zero generation starts and three drain observations. An isolated peer reproduced ef95f01 after nine count receipts. The diagnostic build confirmed eight counts; its ninth returned writer_refused with zero generation starts. A controlled withdrawal of the writer’s cached resident independently reproduced count refusal under a live lease. The corrected case passed on the isolated peer at 8054a4a and b60dbbc. The [integrated run](https://github.com/ArborealML/Inference-Router/actions/runs/46189726816) passed nine of ten cases. The original waiting successor got HTTP 502 after the Tune lease drained (StockTuning line 171). The mixed case independently reproduced HTTP 502 on the peer. Qualify both and retain known generation drift across inventory loss. Hardware measurements remain open.
<!-- SECTION:NOTES:END -->
