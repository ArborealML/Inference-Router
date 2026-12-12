---
id: TASK-280
title: Keep open tool-call threads on their resident model across requests
status: Done
assignee:
  - '@gpt-6.2-astra'
created_date: '2026-12-10T11:06:00Z'
updated_date: '2026-12-11T23:53:00Z'
labels: []
dependencies: []
priority: high
ordinal: 279000
---

## Description

<!-- SECTION:DESCRIPTION:BEGIN -->
AIR preserves bounded priority for open local tool threads. The reviewed changes landed in PRs 225 and 226. The deployed build completed a 24-hour observation.
<!-- SECTION:DESCRIPTION:END -->

## Acceptance Criteria
<!-- AC:BEGIN -->
- [x] #1 A resident continuation proceeds before replacement while protected, with bounded expiry and terminal release.
- [x] #2 The eleven scheduling regressions pass without new four-filter failures and both variant counts are recorded.
- [x] #3 The documented change passes hosted CI and review, lands and runs on the host with rollout evidence.
<!-- AC:END -->

## Implementation Plan

<!-- SECTION:PLAN:BEGIN -->
Measure baseline and membership. Review the reservation design, implement and qualify the winner, update SPEC and README, obtain hosted CI and commit review, merge and restart gracefully.
<!-- SECTION:PLAN:END -->

## Implementation Notes

<!-- SECTION:NOTES:BEGIN -->
On the original 227 Debug cases, baseline failed 14 and membership failed 24. D3 passed 213/227 with the original assertions and recovered all eleven switch-cost checks. Approved fixture changes separated protected thread returns from threadless drain ownership. Both formats and field orders cover projected and oversized returns. Missing-finish controls release at settlement. The incident captured transport completion alone, so its exact outcome remains unproven.

All four replay requests completed. D3 served parent, warm request, return and cold in 391 simulated ms with one switch. Membership served cold before the return in 351 ms with two switches.

[PR 225](https://github.com/ArborealML/Inference-Router/pull/225) introduced residency. [PR 226](https://github.com/ArborealML/Inference-Router/pull/226) retained the cutoff through final release and corrected accepted-owner traversal across sibling placements. Independent review cleared 3ce803a6. All 12 handoff cases and all 322 affected cases passed in Debug and Release. [Hosted CI](https://github.com/ArborealML/Inference-Router/actions/runs/48673592039) passed. The qualified tree matches merge 0be729c8. Graceful restart returned ready and the running executable matched the installed and published checksums.

The 24-hour window covered 13,286 consecutive events and 2,882 requests. There were 55 completed switches, 2.29 per hour, using 210 seconds per hour. The three predeployment windows measured 3.96, 15.93 and 5.39 switches per hour using 404, 1291 and 167 seconds per hour respectively. Traffic differed. Three cancellations preceded selection and 601 followed it. None of the three had an observed residency claim at enqueue or cancellation. Only one generic claim was seen. These aggregates cannot identify every declared Pi continuation.
<!-- SECTION:NOTES:END -->
