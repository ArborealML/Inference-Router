---
id: TASK-242
title: Publish queue advice after the scoped tuning request loses eligibility
status: Done
assignee:
  - '@gpt-6.2-sol-config'
created_date: '2026-11-29T03:24:00Z'
updated_date: '2026-11-29T03:43:00Z'
labels: []
dependencies: []
priority: high
ordinal: 241000
---

## Description

<!-- SECTION:DESCRIPTION:BEGIN -->
A protected queue test saw no explanation after a stale tuning request lost eligibility. Establish whether the owner retirement or diagnostic publication still had work outstanding.
<!-- SECTION:DESCRIPTION:END -->

## Acceptance Criteria
<!-- AC:BEGIN -->
- [x] #1 Both shared and independent thread scenarios report tuning_original_ineligible on the original scoped ticket and preserve independent progress.
<!-- AC:END -->

## Implementation Plan

<!-- SECTION:PLAN:BEGIN -->
Reproduce the null observation. Tie the check to the relevant scheduler and owner transition. Run the affected remote admission fixture and qualify in hosted CI.
<!-- SECTION:PLAN:END -->

## Implementation Notes

<!-- SECTION:NOTES:BEGIN -->
Both targeted queue-advice cases passed. The [hosted Release suite](https://github.com/ArborealML/Inference-Router/actions/runs/46221483070) passed, and [PR 162](https://github.com/ArborealML/Inference-Router/pull/162) merged the repair.
<!-- SECTION:NOTES:END -->
