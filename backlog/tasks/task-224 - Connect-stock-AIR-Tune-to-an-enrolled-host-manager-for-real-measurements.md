---
id: TASK-224
title: Connect stock AIR Tune to an enrolled host manager for real measurements
status: In Progress
assignee:
  - '@gpt-6.2-sol-config'
created_date: '2026-11-28T17:47:00Z'
updated_date: '2026-11-28T19:15:40Z'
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
The [enrolled adapter](https://github.com/ArborealML/Inference-Router/commit/850329b947d0b44832f8479c193afdda54a6a23d) passed 197 runnable source tests and one published client check with four captured requests and interruption. The privileged process test remains pending. Source review found possible orphaned auxiliary connections and a reused release challenge. The implementer is correcting those defects, missing or inconsistent count evidence and composing both authorization checks with the mixed writer. Physical hardware measurements remain open.
<!-- SECTION:NOTES:END -->
