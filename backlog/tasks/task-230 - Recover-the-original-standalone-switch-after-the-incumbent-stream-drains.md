---
id: TASK-230
title: Recover the original standalone switch after the incumbent stream drains
status: Testing
assignee:
  - '@gpt-6.2-astra'
created_date: '2026-11-28T21:46:00Z'
updated_date: '2026-11-28T21:56:00Z'
labels: []
milestone: m-18
dependencies: []
priority: high
ordinal: 229000
---

## Description

<!-- SECTION:DESCRIPTION:BEGIN -->
The coordinator is testing the original two-manager switch after the incumbent finishes. In the [isolated stock executable job](https://github.com/ArborealML/Inference-Router/actions/runs/46191989246) at d8a5c53, StockProcessRoutesThroughTwoIndependentManagerLeaves failed in StockManagerRoles line 274. The original stream returned HTTP 200 then switch_failed. The resident checkpoint stayed at epoch one, the broker was closed without conclusive retirement, and the daemon received inspections but no mutation.
<!-- SECTION:DESCRIPTION:END -->

## Acceptance Criteria
<!-- AC:BEGIN -->
- [ ] #1 Correlate the original held and successor tickets to physical retirement, the manager operation and any witnessed transition. Identify the first missing observation on the failing path.
- [ ] #2 After conclusive retirement, the same queued request completes on its configured target with one permitted switch. An unresolved use stays fenced and the independent host can serve.
- [x] #3 Pass the exact stock two-manager qualification with the shipped manager and observer in hosted CI; retain the no-replay and no-premature-effect checks.
<!-- AC:END -->

## Implementation Plan

<!-- SECTION:PLAN:BEGIN -->
Check the independently reproduced read-only broker race against this exact second scenario. If the refusal recurs, capture the two remaining uses, their retirements and current manager scope before changing any behavior. Preserve physical ownership and the original wait deadline.
<!-- SECTION:PLAN:END -->

## Implementation Notes

<!-- SECTION:NOTES:BEGIN -->
The [corrected stock run](https://github.com/ArborealML/Inference-Router/actions/runs/46193102876) at c9c0537 passed all ten isolated cases, including the two-manager original. The same named two-manager case also passed on the peer with the matching CLI and observer. The earlier failure records two broker uses without recording which release observation failed. Its cause remains open.
<!-- SECTION:NOTES:END -->
