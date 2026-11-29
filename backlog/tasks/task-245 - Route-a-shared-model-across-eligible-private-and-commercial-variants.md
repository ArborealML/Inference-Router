---
id: TASK-245
title: Route a shared model across eligible private and commercial variants
status: Done
assignee:
  - '@gpt-6.2-astra'
created_date: '2026-11-29T03:47:00Z'
updated_date: '2026-11-29T17:07:00Z'
labels: []
dependencies:
  - TASK-240
  - TASK-247
priority: high
ordinal: 244000
---

## Description

<!-- SECTION:DESCRIPTION:BEGIN -->
A shared selector considers its configured exact model placements within one admitted generation. Exact model requests retain their own identity. Authorized capacity, privacy and budget govern commercial routing.
<!-- SECTION:DESCRIPTION:END -->

## Acceptance Criteria
<!-- AC:BEGIN -->
- [x] #1 A quant-qualified request preserves that variant. A shared request considers configured equivalent placements and delivers the original request once, with the correct model ID on the selected backend.
- [x] #2 Sensitive requests stay private. Enrolled nonsensitive requests use eligible capacity within the authorized budget. Missing permission, equivalence or budget prevents paid egress.
- [x] #3 Both engine orders produce the same candidates. Discovery preserves each variant and its observed window without attributing a different placement’s capacity to it.
<!-- AC:END -->

## Implementation Plan

<!-- SECTION:PLAN:BEGIN -->
Carry one admitted generation and its concrete route/model candidates through the existing ticket. Explicitly configure shared selectors and reject ambiguous exact spellings. Preserve unavailable exact models as exact. Fit context on the concrete model and distinguish unknown capacity from a terminal mismatch. Use the selected provider and model for quotas, spend, credential fences, dispatch and recovery. Match discovery surfaces at the same scope without importing another variant’s window. Exercise reordered and renamed placements, two models on one provider, decline and cancellation races, and recovery on synthetic transports.
<!-- SECTION:PLAN:END -->

## Implementation Notes

<!-- SECTION:NOTES:BEGIN -->
The [merged implementation and acceptance tests](https://github.com/ArborealML/Inference-Router/pull/192) passed 26 placement and recovery cases and, after review corrections, 28 focused Release cases and stock Pi picker checks. The initial hosted run exposed 12 ordinary catalog regressions; the replacement full Linux suite, Native AOT and stock process qualification passed. Review corrections cover warm concrete fit, unique scheduler choice, queued status and withdrawn scoped catalog metadata, including malformed successful responses. Ordinary discovery preserves the documented conservative alias collision projection. Controlled private and commercial fixtures verify refusal before paid egress and one original request on an eligible placement. The site configuration was validated offline.
<!-- SECTION:NOTES:END -->
