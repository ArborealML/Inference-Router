---
id: TASK-237
title: Route hosted requests using each model’s advertised context window
status: Done
assignee:
  - '@gpt-6.2-astra'
created_date: '2026-11-29T01:53:00Z'
updated_date: '2026-12-02T10:44:00Z'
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
- [x] #2 Different windows on the same provider are evaluated independently. Missing, stale, conflicting or insufficient evidence cannot authorize a send. A permanently impossible fit has an actionable outcome.
- [x] #3 The ordinary context minimum confers no physical profile or slot entitlement. Existing private lifecycle proofs and commercial policy, budget and concurrency limits remain enforced.
- [x] #4 An unusable hosted profile missing a context window, maximum parallelism, or both returns a typed actionable error naming the affected model and missing fields, without waiting for the queue timeout or sending upstream.
- [x] #5 A validated hosted route that is full still queues and wakes. A broken alternative cannot prevent another eligible route from serving; transient provider unavailability remains distinct from permanent configuration errors.
<!-- AC:END -->

## Implementation Plan

<!-- SECTION:PLAN:BEGIN -->
Reproduce through the HTTP entry with a two-model external provider. Follow the selected canonical model’s existing observed context through queue choice, reservation and send. Cover distinct limits, withdrawn evidence and capacity contention. Verify the deployment configuration reads the provider field and compare the provider and router catalog. Keep production traffic untouched during qualification.

Validate incomplete explicit declarations at config load and reload. At request admission distinguish permanently unusable authorized routes from temporary health or occupied capacity. Recheck on queued configuration changes and surface the same actionable error to the caller. Use model-bound discovery and configured provider concurrency without asserting physical lanes.
<!-- SECTION:PLAN:END -->

## Implementation Notes

<!-- SECTION:NOTES:BEGIN -->
The [hosted route correction](https://github.com/ArborealML/Inference-Router/pull/148) qualified model-specific discovery and actionable incomplete-capacity errors. The [shared routing fixture](https://github.com/ArborealML/Inference-Router/blob/main/tests/Arboreal.InferenceRouter.Tests/DirectChatTransportTests.SharedModels.cs) confirms one send to the fitting 1048576-token placement in either catalog order, refusal on the 8192-token variant for a 16384-token minimum, and correct model identity. Twenty-four focused Release cases passed including hosted per-row window withdrawal, temporary unavailability, invalid capacity and wake of the original queued request when the occupied slot releases. Qualification used disposable local providers.
<!-- SECTION:NOTES:END -->
