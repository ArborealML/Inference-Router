---
id: TASK-237
title: Route hosted requests using each model’s advertised context window
status: Waiting
assignee:
  - '@gpt-6.2-sol-scheduling'
created_date: '2026-11-29T01:53:00Z'
updated_date: '2026-11-29T05:20:00Z'
labels: []
milestone: m-20
dependencies: []
priority: high
ordinal: 236000
---

## Description

<!-- SECTION:DESCRIPTION:BEGIN -->
The shared-name routing correction in TASK-245 wakes final qualification. A hosted endpoint publishes an effective window for each model. Fitting requests must reach the eligible model even when another placement advertises the same spelling.
<!-- SECTION:DESCRIPTION:END -->

## Acceptance Criteria
<!-- AC:BEGIN -->
- [x] #1 A request with a 262144-token minimum streams once on a hosted model advertising 1048576, including when another model shares that endpoint.
- [ ] #2 Different windows on the same provider are evaluated independently. Missing, stale, conflicting or insufficient evidence cannot authorize a send. A permanently impossible fit has an actionable outcome.
- [x] #3 The ordinary context minimum confers no physical profile or slot entitlement. Existing private lifecycle proofs and commercial policy, budget and concurrency limits remain enforced.
- [x] #4 An unusable hosted profile missing a context window, maximum parallelism, or both returns a typed actionable error naming the affected model and missing fields, without waiting for the queue timeout or sending upstream.
- [ ] #5 A validated hosted route that is full still queues and wakes. A broken alternative cannot prevent another eligible route from serving; transient provider unavailability remains distinct from permanent configuration errors.
<!-- AC:END -->

## Implementation Plan

<!-- SECTION:PLAN:BEGIN -->
Reproduce through the HTTP entry with a two-model external provider. Follow the selected canonical model’s existing observed context through queue choice, reservation and send. Cover distinct limits, withdrawn evidence and capacity contention. Verify the deployment configuration reads the provider field and compare the provider and router catalog. Keep production traffic untouched during qualification.

Validate incomplete explicit declarations at config load and reload. At request admission distinguish permanently unusable authorized routes from temporary health or occupied capacity. Recheck on queued configuration changes and surface the same actionable error to the caller. Use model-bound discovery and configured provider concurrency without asserting physical lanes.
<!-- SECTION:PLAN:END -->

## Implementation Notes

<!-- SECTION:NOTES:BEGIN -->
The [hosted route correction](https://github.com/ArborealML/Inference-Router/pull/148) returned one 200 and one upstream POST for a fitting request and 409 with zero sends for incomplete capacity. Three discovery-only and legacy-gauge cases failed at 0f07b88 and passed after 3254865. All 50 focused checks and [replacement CI](https://github.com/ArborealML/Inference-Router/actions/runs/46216445619) passed. A newly launched Pi selected a hosted model and streamed over the original request. The integrated native release still rejects a shared name at a larger floor when its local quant is declared first. The explicit hosted alias reaches the commercial canonical ID. Recheck both engine orders after TASK-245 before closing variant-specific discovery and alternate placement.
<!-- SECTION:NOTES:END -->
