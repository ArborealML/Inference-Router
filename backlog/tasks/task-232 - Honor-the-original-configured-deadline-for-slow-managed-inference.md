---
id: TASK-232
title: Configure managed operation timeouts per host
status: Waiting
assignee:
  - '@gpt-6.2-astra'
created_date: '2026-11-28T22:21:00Z'
updated_date: '2026-11-29T01:27:00Z'
labels: []
milestone: m-18
dependencies: []
priority: high
ordinal: 231000
---

## Description

<!-- SECTION:DESCRIPTION:BEGIN -->
Wake when TASK-124 records the installed peer’s slow original requests through physical completion. Configurable operation budgets for each managed host have landed.
<!-- SECTION:DESCRIPTION:END -->

## Acceptance Criteria
<!-- AC:BEGIN -->
- [ ] #1 A valid slow activation or dispatch can finish within its approved configuration and original writer deadline, including through forwarded ingress. The short transport setup timeouts remain separately bounded.
- [ ] #2 The selected host’s configured operation timeout and any earlier caller or ticket deadline apply. Recovery and retries cannot extend the original deadline, repeat physical work or free an unresolved use.
- [ ] #3 Test activation and dispatch around the former two-minute limit. For each original peer request, record the offer, original cutoff, readiness, first output and conclusive physical retirement.
- [x] #4 Load two distinct host budgets from operator configuration. Changing one host changes only its activation, inference and Tune limits. Support values above five minutes without a hidden global cap. Document units, default and an example.
<!-- AC:END -->

## Implementation Plan

<!-- SECTION:PLAN:BEGIN -->
Read managed_operation_timeout_ms from the host section of its operator configuration. Default to 300000 milliseconds. Advertise the value in the manager’s authenticated inventory and enforce the local setting when accepting a new offer. Document compatibility with existing wire readers. Do not require editing generated bootstrap files separately. Validate positive representable durations and keep existing configurations readable with a documented default. Remove the hard two-minute writer budget and the global five-minute manager rejection. Bound each new offer by its selected host budget and original ingress deadline. Recover accepted offers unchanged after policy edits. Refuse a new over-budget offer after a policy reduction without creating another operation.

Preserve the original ingress cutoff in Tune and bind the selected host policy in its digest. Keep queue expiry, startup, first stream body byte or completed nonstream response, and idle limits distinct. Control and upload stay bounded. Test two simultaneous hosts, independently varied budgets below and above five minutes, a shorter caller deadline, recovery and zero duplicate operations or samples. Document a copyable two-host configuration; verify slow original requests through TASK-124.
<!-- SECTION:PLAN:END -->

## Implementation Notes

<!-- SECTION:NOTES:BEGIN -->
The [per-host configuration](https://github.com/ArborealML/Inference-Router/pull/135) merged at 167e970 after [hosted CI](https://github.com/ArborealML/Inference-Router/actions/runs/46206726340). The prior [main failure](https://github.com/ArborealML/Inference-Router/actions/runs/46206574804) at 71bec40 observed an extra readiness poll at expiry. The merged correction bounds upload and delivery by the lease and releases each byte once. The independent review and 118 focused Release cases covered the held-publication cutoff. Record original peer operation timing and terminal evidence through TASK-124.

The [stacked failure](https://github.com/ArborealML/Inference-Router/actions/runs/46208586040) reproduced the same extra poll. The [corrected stacked build](https://github.com/ArborealML/Inference-Router/actions/runs/46209868739) passed.
<!-- SECTION:NOTES:END -->
