---
id: TASK-245
title: Route a shared model across eligible private and commercial variants
status: Testing
assignee:
  - '@gpt-6.2-astra'
created_date: '2026-11-29T03:47:00Z'
updated_date: '2026-11-29T16:44:00Z'
labels: []
dependencies:
  - TASK-240
  - TASK-247
priority: high
ordinal: 244000
---

## Description

<!-- SECTION:DESCRIPTION:BEGIN -->
The combined shared placement and Hosts candidate is under hosted qualification and independent review.
<!-- SECTION:DESCRIPTION:END -->

## Acceptance Criteria
<!-- AC:BEGIN -->
- [ ] #1 A quant-qualified request preserves that variant. A shared request considers configured equivalent placements and delivers the original request once, with the correct model ID on the selected backend.
- [ ] #2 Sensitive requests stay private. Enrolled nonsensitive requests use eligible capacity within the authorized budget. Missing permission, equivalence or budget prevents paid egress.
- [ ] #3 Both engine orders produce the same candidates. Discovery preserves each variant and its observed window without attributing a different placement’s capacity to it.
<!-- AC:END -->

## Implementation Plan

<!-- SECTION:PLAN:BEGIN -->
Carry one admitted generation and its concrete route/model candidates through the existing ticket. Explicitly configure shared selectors and reject ambiguous exact spellings. Preserve unavailable exact models as exact. Fit context on the concrete model and distinguish unknown capacity from a terminal mismatch. Use the selected provider and model for quotas, spend, credential fences, dispatch and recovery. Match discovery surfaces at the same scope without importing another variant’s window. Exercise reordered and renamed placements, two models on one provider, decline and cancellation races, and recovery on synthetic transports.
<!-- SECTION:PLAN:END -->

## Implementation Notes

<!-- SECTION:NOTES:BEGIN -->
The [shared-model candidate](https://github.com/ArborealML/Inference-Router/pull/192) passed 26 focused Release cases for placement, refusal before paid egress, recovery and reload. The initial ordinary model list regression reproduced locally in all 12 failing [hosted cases](https://github.com/ArborealML/Inference-Router/actions/runs/46284024544/job/141412444881) at cfea73a. The correction at 2be7085 restores per-row model windows and addresses scoped picker revocation, nonverified warm fit, unique scheduler choice and queued placement status. All 28 focused Release cases and five stock Pi cases passed on the correction. The independent merge review accepted inventory and logical reload behavior. Replacement full CI, stock process checks and review of the correction are pending. Local qualification used synthetic transports.
<!-- SECTION:NOTES:END -->
