---
id: TASK-224
title: Connect stock AIR Tune to an enrolled host manager for real measurements
status: Done
assignee:
  - '@gpt-6.2-astra'
created_date: '2026-11-28T17:47:00Z'
updated_date: '2026-11-28T22:08:00Z'
labels: []
milestone: m-14
dependencies:
  - TASK-170
priority: high
ordinal: 223000
---

## Description

<!-- SECTION:DESCRIPTION:BEGIN -->
Stock Tune reserves an enrolled single-lane Maya recipe through the singleton router and its host manager. TASK-154 owns matched-work measurements on installed hardware.
<!-- SECTION:DESCRIPTION:END -->

## Acceptance Criteria
<!-- AC:BEGIN -->
- [x] #1 A released CLI can acquire an enrolled idle domain through its router and host manager. A busy, untrusted or unenrolled domain receives zero benchmark requests and preserves ongoing work.
- [x] #2 The host manager verifies host, model, recipe and generation, excludes competing use in the shipped-process fixture and binds each count, inference and observation to the original request and lease.
- [x] #3 Return measured model output, prefill, decode and overlap where supported. Missing or uncorrelated observations remain unavailable and cannot produce a recommendation.
- [x] #4 Cancellation, disconnect and restart fence unresolved use. Ordinary serving resumes after authoritative settlement and release. The router can continue serving an independent domain.
- [x] #5 Exercise the released CLI, router and host manager with a disposable backend. Count actual requests, verify the resource exclusion and resume serving afterward.
<!-- AC:END -->

## Implementation Plan

<!-- SECTION:PLAN:BEGIN -->
Authorize a domain and exact recipe on the direct protected writer. Record the original acquisition before its first RPC. Fence preparations and first writes locally and reserve exclusion at the broker before checking idle inventory. Issue bounded counts and leased observations with tracked uses. Drain both during release. Ambiguous replies retain the original claim across restart.

Bind each count to final native prompt preparation. Verify token parity, actual output allowance and every native begin, retry, completion and cleanup against the original generation request. Keep service output, SSE usage and native decode work separate. A passing run sends one warmup and three measured originals. A retry, clamp, missing native evidence or unaccounted instrumentation loss invalidates that sample. Persist physical cleanup independently of metrics. Require exact descriptor retirement or both original processes exiting with no inheritor.

Qualify the shipped singleton CLI, writer and manager with an instrumented disposable backend. Interrupt the actual CLI and verify release. Cover count/release races, lost replies, budget exhaustion, worker replacement, withheld evidence and independent domain progress. Retain existing request limits. Verify stock backend instrumentation and actual machine fit before hardware measurement.
<!-- SECTION:PLAN:END -->

## Implementation Notes

<!-- SECTION:NOTES:BEGIN -->
The [merged adapter](https://github.com/ArborealML/Inference-Router/pull/124) qualified with the released executables and instrumented disposable backends. Busy and untrusted callers issued zero benchmarks. The passing lease measured one warmup and three originals. Interrupting another lease kept its domain closed while the independent manager served. An ordinary original completed after release. Writer restart recovered or fenced the original count. The authenticated partition read follows one newer head and confirms it once. The [final hosted run](https://github.com/ArborealML/Inference-Router/actions/runs/46194071078) passed 2,825 ordinary tests and all ten stock process cases. Source inspection after review at a90119b confirmed the test passes a populated old retirement reader across scopes and crosses populated inventory snapshots. TASK-154 must demonstrate actual GPU exclusion on the installed measurement host. Installed turnover with a retained physical partition observation belongs to TASK-124.
<!-- SECTION:NOTES:END -->
