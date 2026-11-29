---
id: TASK-245
title: Route a shared model across eligible private and commercial variants
status: In Progress
assignee:
  - '@gpt-6.2-sol-scheduling'
created_date: '2026-11-29T03:47:00Z'
updated_date: '2026-11-29T16:32:00Z'
labels: []
dependencies:
  - TASK-240
  - TASK-247
priority: high
ordinal: 244000
---

## Description

<!-- SECTION:DESCRIPTION:BEGIN -->
The shared selector retains all configured candidates through placement. The implementer is correcting picker invalidation, resident fit and queued placement reporting identified during review.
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
A declared logical selector formerly returned 400 with local-first order and 503 with reversed and renamed routes after both exact controls passed. The [shared-model candidate](https://github.com/ArborealML/Inference-Router/pull/192) passed 26 focused Release cases, including protected refusal, funded routing, recovery identity, reload and numeric context checks. Native AOT published without warnings. The Node catalog suite and two isolated Pi cases passed. The real configured private and hosted model spellings passed an offline declaration check. Live provider traffic was outside this qualification.

Four conflict-focused checks passed on the combined candidate. Independent review accepted the reload merge and identified corrections for a revoked picker scope, warm concrete-model fit, legacy scheduler selection and queued status. The implementer is correcting these before integration.
<!-- SECTION:NOTES:END -->
