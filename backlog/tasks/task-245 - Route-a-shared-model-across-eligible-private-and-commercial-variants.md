---
id: TASK-245
title: Route a shared model across eligible private and commercial variants
status: Preparing
assignee:
  - '@gpt-6.2-sol-config'
created_date: '2026-11-29T03:47:00Z'
updated_date: '2026-11-29T03:52:00Z'
labels: []
dependencies: []
priority: high
ordinal: 244000
---

## Description

<!-- SECTION:DESCRIPTION:BEGIN -->
A shared model request can match a private quant-qualified model and a commercial upstream ID. Preserve both identities. Apply the existing sensitivity, capacity, model-equivalence and budget rules to eligible destinations. Reordering engines must preserve the outcome. The live catalog exposed an absent context window for the commercial row although the provider reported one.
<!-- SECTION:DESCRIPTION:END -->

## Acceptance Criteria
<!-- AC:BEGIN -->
- [ ] #1 A quant-qualified request preserves that variant. A shared request considers configured equivalent placements and delivers the original request once, with the correct model ID on the selected backend.
- [ ] #2 Sensitive requests stay private. Enrolled nonsensitive requests use eligible capacity within the authorized budget. Missing permission, equivalence or budget prevents paid egress.
- [ ] #3 Both engine orders produce the same candidates. Discovery preserves each variant and its observed window without attributing a different placement’s capacity to it.
<!-- AC:END -->

## Implementation Plan

<!-- SECTION:PLAN:BEGIN -->
Trace shared and exact names through discovery, placement, protected admission and payload construction. Reproduce the live catalog shape with synthetic private and commercial endpoints in both orders. Exercise sensitive, capacity-limited, budget-exhausted and authorized funded requests. Reuse the existing authorities for policy, capacity and spend.
<!-- SECTION:PLAN:END -->
