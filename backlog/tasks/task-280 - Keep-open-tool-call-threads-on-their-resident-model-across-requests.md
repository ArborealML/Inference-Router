---
id: TASK-280
title: Keep open tool-call threads on their resident model across requests
status: Ready for Review
assignee:
  - '@gpt-6.2-astra'
created_date: '2026-12-10T11:06:00Z'
updated_date: '2026-12-10T12:16:00Z'
labels: []
dependencies: []
ordinal: 279000
---

## Description

<!-- SECTION:DESCRIPTION:BEGIN -->
Qualify bounded residency for undeclared local threads and rank a waiting replacement before drain ownership.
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
Baseline and membership had 14 and 24 failures among the same 227 checks. D3 recovered all eleven switch-cost checks. On original assertions it passed 209/227 initially and 213/227 after correction. Separate protected and threadless fixtures now verify both return ordering and real drain ownership. Commit 98cc2073 passed 295/295 in Debug and Release with zero skips. The controlled four-request replay finished in 391 simulated ms with one switch on earlier D3 and 351 ms with two switches on membership. Unknown semantic finish releases at settlement. Hosted CI, commit review and rollout remain open.
<!-- SECTION:NOTES:END -->
