---
id: TASK-224
title: Connect stock AIR Tune to an enrolled host manager for real measurements
status: Preparing
assignee:
  - '@gpt-6.2-sol-config'
created_date: '2026-11-28T17:47:00Z'
labels: []
milestone: m-14
dependencies:
  - TASK-170
priority: high
ordinal: 223000
---

## Description

<!-- SECTION:DESCRIPTION:BEGIN -->
Identify the production path from the released Tune command to an exclusively reserved, observed engine on one physical host. The existing runner and progressive search accept controlled adapters. This task supplies the production adapter. TASK-154 owns the real measurements.
<!-- SECTION:DESCRIPTION:END -->

## Acceptance Criteria
<!-- AC:BEGIN -->
- [ ] #1 A released CLI can acquire an enrolled idle domain through its router and host manager. A busy, untrusted or unenrolled domain receives zero benchmark requests and preserves ongoing work.
- [ ] #2 The host manager verifies host, model, recipe and generation, enforces exclusive physical use and binds each count, inference and observation to the original request and lease.
- [ ] #3 Return measured model output, prefill, decode and overlap where supported. Missing or uncorrelated observations remain unavailable and cannot produce a recommendation.
- [ ] #4 Cancellation, disconnect and restart fence unresolved use. Ordinary serving resumes after authoritative settlement and release. The router can continue serving an independent domain.
- [ ] #5 Exercise the released CLI, router and host manager with a disposable backend. Count actual requests, verify the resource exclusion and resume serving afterward.
<!-- AC:END -->
