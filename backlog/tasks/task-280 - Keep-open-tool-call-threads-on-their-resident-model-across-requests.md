---
id: TASK-280
title: Keep open tool-call threads on their resident model across requests
status: In Progress
assignee:
  - '@gpt-6.2-sol-scheduling'
created_date: '2026-12-10T11:06:00Z'
updated_date: '2026-12-10T22:43:00Z'
labels: []
dependencies: []
priority: high
ordinal: 279000
---

## Description

<!-- SECTION:DESCRIPTION:BEGIN -->
Correct the final-release race on the deployed residency scheduler. If the last resident return ends after the exact cold veto, both later fresh tickets can be selected before the waiting replacement. Preserve the original cutoff through handoff and qualify the correction using both controlled release timings.
<!-- SECTION:DESCRIPTION:END -->

## Acceptance Criteria
<!-- AC:BEGIN -->
- [ ] #1 A resident continuation proceeds before replacement while protected, with bounded expiry and terminal release.
- [ ] #2 The eleven scheduling regressions pass without new four-filter failures and both variant counts are recorded.
- [ ] #3 The documented change passes hosted CI and review, lands and runs on the host with rollout evidence.
<!-- AC:END -->

## Implementation Plan

<!-- SECTION:PLAN:BEGIN -->
Measure baseline and membership. Review the reservation design, implement and qualify the winner, update SPEC and README, obtain hosted CI and commit review, merge and restart gracefully.
<!-- SECTION:PLAN:END -->

## Implementation Notes

<!-- SECTION:NOTES:BEGIN -->
On the same 227 original checks, baseline and membership failed 14 and 24. D3 passed 213/227 after the first correction and recovered all eleven switch-cost checks. Updated fixtures retain protected return and unprotected drain guarantees. Four unknown-finish controls release at settlement. On the same four-request replay, D3 served the return first and finished in 391 simulated ms with one switch; membership finished in 351 ms with two switches and served cold first. Review of 98cc2073 reproduced three stalls behind same-model wider-profile requests. Commit 3d3670dc fixes predecessor arbitration and custom queue scanning. The [first hosted run](https://github.com/ArborealML/Inference-Router/actions/runs/48544015516) failed the fairness wait check; 18c57e29 verified matching advice after both forwards entered. The [replacement run](https://github.com/ArborealML/Inference-Router/actions/runs/48548376265) passed all jobs. Further review found same-alias engine displacement and missing buffered finish evidence on declared runs; 4e4d409c and a0e1b76e retain the existing Pi hold and its drain owner. Two measured cold-first cases reproduced a stalled protected return. Commit e38f8151 corrects deferral and preserves contested expiry. Both final focused configurations passed 308/308 with zero skips. [Pull request](https://github.com/ArborealML/Inference-Router/pull/225).
<!-- SECTION:NOTES:END -->
