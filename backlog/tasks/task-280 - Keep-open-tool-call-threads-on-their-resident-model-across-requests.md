---
id: TASK-280
title: Keep open tool-call threads on their resident model across requests
status: Waiting
assignee:
  - '@gpt-6.2-astra'
created_date: '2026-12-10T11:06:00Z'
updated_date: '2026-12-10T12:42:00Z'
labels: []
dependencies: []
priority: high
ordinal: 279000
---

## Description

<!-- SECTION:DESCRIPTION:BEGIN -->
Wake: hosted CI completes on PR 225 or the independent reviewer returns findings on the model-change corrections.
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
Baseline and membership failed 14 and 24 of the same 227 cases. D3 passed 213/227 on original assertions after correcting admission advice, with all eleven targeted checks green. Revised fixtures preserve both protected return and unprotected drain behavior. D3 finished the fixed replay in 391 simulated ms with one switch, membership in 351 ms with two; only D3 served the return before cold. Four unknown-finish controls release at settlement. The [first hosted Release run](https://github.com/ArborealML/Inference-Router/actions/runs/48544015516) at 89e3266d failed the fairness wait observation. The corrected fixture at 18c57e29 holds both forwards before checking the wait event, actual ownership and selection order. Review of 98cc2073 found a wider-profile predecessor could stall a protected same-model return. Three of four added checks reproduced the stall. Commit 3d3670dc corrects predecessor eligibility and custom scanning. The [pull request](https://github.com/ArborealML/Inference-Router/pull/225) at 18c57e29 passed 299/299 locally in Debug and Release with zero skips.
<!-- SECTION:NOTES:END -->
