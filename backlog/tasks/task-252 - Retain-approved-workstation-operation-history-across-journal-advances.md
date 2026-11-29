---
id: TASK-252
title: Retain approved workstation operation history across journal advances
status: Testing
assignee:
  - '@gpt-6.2-astra'
created_date: '2026-11-29T14:29:00Z'
updated_date: '2026-11-29T17:06:00Z'
labels: []
milestone: m-19
dependencies: []
priority: high
ordinal: 251000
---

## Description

<!-- SECTION:DESCRIPTION:BEGIN -->
The independently confirmed history and offline anchoring candidate is under qualification. Verify exact replay and previous enrollment recovery.
<!-- SECTION:DESCRIPTION:END -->

## Acceptance Criteria
<!-- AC:BEGIN -->
- [ ] #1 An unchanged policy rejects inserted lowering records, removal of approved history and an altered prefix on an otherwise valid advance. An approved transition and exact replay continue to work.
<!-- AC:END -->

## Implementation Plan

<!-- SECTION:PLAN:BEGIN -->
Persist a versioned bounded count and fingerprint with the independently confirmed group head. Check the full previous ordered prefix on every advance. Preserve bookkeeping updates, exact replay and permitted same-state escalation. Require an exact approved intent for each new lowering. Anchor an old enrollment only from bytes matching its already confirmed head, under exclusive maintenance. Test restart, competing updates, history pressure and both journal file locations.
<!-- SECTION:PLAN:END -->

## Implementation Notes

<!-- SECTION:NOTES:BEGIN -->
Independent review confirmed the evidence reader returns only the tail. A new group requires zero operations, while unchanged policy may legitimately append a same-state escalation. A legacy anchor can use the exact confirmed predecessor digest even if its bytes still occupy the proposed file. Reconstructed or missing history cannot establish that anchor.

The [implementation](https://github.com/ArborealML/Inference-Router/pull/195) passed ten focused Release cases, including an actual lost commit reply, exact predecessor recovery, stale history, capacity and approved lowering. Native release integration and independent commit review are pending.
<!-- SECTION:NOTES:END -->
