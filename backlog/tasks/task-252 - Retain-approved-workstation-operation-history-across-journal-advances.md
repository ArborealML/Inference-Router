---
id: TASK-252
title: Retain approved workstation operation history across journal advances
status: Done
assignee:
  - '@gpt-6.2-astra'
created_date: '2026-11-29T14:29:00Z'
updated_date: '2026-11-29T17:33:00Z'
labels: []
milestone: m-19
dependencies: []
priority: high
ordinal: 251000
---

## Description

<!-- SECTION:DESCRIPTION:BEGIN -->
Validated ordered approval history now survives restart and recovery of the previous enrollment. The authority verifies the already approved operation prefix before it accepts the next journal head.
<!-- SECTION:DESCRIPTION:END -->

## Acceptance Criteria
<!-- AC:BEGIN -->
- [x] #1 An unchanged policy rejects inserted lowering records, removal of approved history and an altered prefix on an otherwise valid advance. An approved transition and exact replay continue to work.
<!-- AC:END -->

## Implementation Plan

<!-- SECTION:PLAN:BEGIN -->
Persist a versioned bounded count and fingerprint with the independently confirmed group head. Check the full previous ordered prefix on every advance. Preserve bookkeeping updates, exact replay and permitted same-state escalation. Require an exact approved intent for each new lowering. Anchor an old enrollment only from bytes matching its already confirmed head, under exclusive maintenance. Test restart, competing updates, history pressure and both journal file locations.
<!-- SECTION:PLAN:END -->

## Implementation Notes

<!-- SECTION:NOTES:BEGIN -->
The [integrated history fix](https://github.com/ArborealML/Inference-Router/pull/195) passed 12 focused Release checks and the [complete hosted suite, native build and stock executable checks](https://github.com/ArborealML/Inference-Router/actions/runs/46289055460). The independent review of 8159226 confirmed legacy preimage checks and the resumable, nonzero exit after cancellation between two groups. That cancellation was injected through the CLI and state path. Installed-process signal delivery was outside this measurement.
<!-- SECTION:NOTES:END -->
