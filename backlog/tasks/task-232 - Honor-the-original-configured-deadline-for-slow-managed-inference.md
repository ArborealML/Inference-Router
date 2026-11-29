---
id: TASK-232
title: Configure managed operation timeouts per host
status: Ready for Review
assignee:
  - '@gpt-6.2-astra'
created_date: '2026-11-28T22:21:00Z'
updated_date: '2026-11-29T00:30:00Z'
labels: []
milestone: m-18
dependencies: []
priority: high
ordinal: 231000
---

## Description

<!-- SECTION:DESCRIPTION:BEGIN -->
The owner requires an operator setting on each managed host for activation and inference. The writer currently imposes a fixed two-minute operation deadline on both model activation and inference. The standalone manager cancels in-flight work when that deadline expires. On the measured peer the 27B backend took about 268 seconds from input preparation to a ready roster. The Flash backend took 272.5 seconds from a ready roster to its original completed response. The same requests can exceed the manager cap even when their configured budgets and original ticket permit them.
<!-- SECTION:DESCRIPTION:END -->

## Acceptance Criteria
<!-- AC:BEGIN -->
- [ ] #1 A valid slow activation or dispatch can finish within its approved configuration and original writer deadline, including through forwarded ingress. The short transport setup timeouts remain separately bounded.
- [ ] #2 The selected host’s configured operation timeout and any earlier caller or ticket deadline apply. Recovery and retries cannot extend the original deadline, repeat physical work or free an unresolved use.
- [ ] #3 Test activation and dispatch around the former two-minute limit. For each original peer request, record the offer, original cutoff, readiness, first output and conclusive physical retirement.
- [ ] #4 Load two distinct host budgets from operator configuration. Changing one host changes only its activation, inference and Tune limits. Support values above five minutes without a hidden global cap. Document units, default and an example.
<!-- AC:END -->

## Implementation Plan

<!-- SECTION:PLAN:BEGIN -->
Read managed_operation_timeout_ms from the host section of its operator configuration. Default to 300000 milliseconds. Advertise the value in the manager’s authenticated inventory and enforce the local setting when accepting a new offer. Document compatibility with existing wire readers. Do not require editing generated bootstrap files separately. Validate positive representable durations and keep existing configurations readable with a documented default. Remove the hard two-minute writer budget and the global five-minute manager rejection. Bound each new offer by its selected host budget and original ingress deadline. Recover accepted offers unchanged after policy edits. Refuse a new over-budget offer after a policy reduction without creating another operation.

Preserve the original ingress cutoff in Tune and bind the selected host policy in its digest. Keep queue expiry, startup, first stream body byte or completed nonstream response, and idle limits distinct. Control and upload stay bounded. Test two simultaneous hosts, independently varied budgets below and above five minutes, a shorter caller deadline, recovery and zero duplicate operations or samples. Document a copyable two-host configuration; verify slow original requests through TASK-124.
<!-- SECTION:PLAN:END -->

## Implementation Notes

<!-- SECTION:NOTES:BEGIN -->
The [previous hosted failure](https://github.com/ArborealML/Inference-Router/actions/runs/46201638922/job/141154950694) and [board run](https://github.com/ArborealML/Inference-Router/actions/runs/46203419122/job/141160600246) observed a second readiness poll at expiry. The correction passed 49 focused cases and [hosted CI](https://github.com/ArborealML/Inference-Router/actions/runs/46202752461/job/141158448011). The [per-host timeout fix](https://github.com/ArborealML/Inference-Router/pull/135) now bounds upload and delivery by the original lease, cleans up abandoned durable admission and releases every dequeued byte exactly once. Independent review cleared a5061fc, which passed 118 focused Release tests. With publication held, the client received the complete 408 without a ticket header; releasing publication settled the flush false and returned all credits. Integrate the newer main documentation and qualify hosted CI.
<!-- SECTION:NOTES:END -->
