---
id: TASK-245
title: Route a shared model across eligible private and commercial variants
status: In Progress
assignee:
  - '@gpt-6.2-sol-config'
created_date: '2026-11-29T03:47:00Z'
updated_date: '2026-11-29T16:05:00Z'
labels: []
dependencies:
  - TASK-240
  - TASK-247
priority: high
ordinal: 244000
---

## Description

<!-- SECTION:DESCRIPTION:BEGIN -->
Implement shared selectors across configured private and commercial variants. Preserve exact variant requests, then apply sensitivity, capacity, model equivalence and budget before choosing a shared placement.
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
A local-first fixture with an 8,192-token quant rejected a 16,384-token request although the hosted route advertised 1,048,576. Reversing engine declaration order returned success. A protected request with enrolled equivalence returned policy_route_denied before placement. An exact-quant control reached only the intended private engine.

On the shipped protected writer a paying caller saw three direct commercial IDs and a private ID in /v1/models. Its /admin/catalog returned only the private ID. Pi registers its picker models from that catalog. Verify both discovery surfaces with eligible and restricted callers.

Independent review confirmed the placement-order defect and the danger of a shared spelling shadowing an exact model. The plan now requires explicit shared declarations, provider plus concrete model identity throughout metering, and recovery from the recorded attempt.

Both ordinary 16,384-token requests now complete through the larger placement after the exact-variant controls. Reversing and renaming the declarations previously produced 400 and 503. Protected cases remain under qualification.
<!-- SECTION:NOTES:END -->
