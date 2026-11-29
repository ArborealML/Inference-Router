---
id: TASK-237
title: Route hosted requests using each model’s advertised context window
status: Preparing
assignee:
  - '@gpt-6.2-sol-scheduling'
created_date: '2026-11-29T01:53:00Z'
updated_date: '2026-11-29T01:54:00Z'
labels: []
milestone: m-20
dependencies: []
priority: high
ordinal: 236000
---

## Description

<!-- SECTION:DESCRIPTION:BEGIN -->
A hosted endpoint published an effective window for each model. An ordinary request fitting that window sat queued with zero inflight generations. Investigate and correct discovery, dispatch and first-send checks on multi-model hosted endpoints.
<!-- SECTION:DESCRIPTION:END -->

## Acceptance Criteria
<!-- AC:BEGIN -->
- [ ] #1 A request with a 262144-token minimum streams once on a hosted model advertising 1048576, including when another model shares that endpoint.
- [ ] #2 Different windows on the same provider are evaluated independently. Missing, stale, conflicting or insufficient evidence cannot authorize a send. A permanently impossible fit has an actionable outcome.
- [ ] #3 The ordinary context minimum confers no physical profile or slot entitlement. Existing private lifecycle proofs and commercial policy, budget and concurrency limits remain enforced.
- [ ] #4 An unusable hosted profile missing a context window, maximum parallelism, or both returns a typed actionable error naming the affected model and missing fields, without waiting for the queue timeout or sending upstream.
- [ ] #5 A validated hosted route that is full still queues and wakes. A broken alternative cannot prevent another eligible route from serving; transient provider unavailability remains distinct from permanent configuration errors.
<!-- AC:END -->

## Implementation Plan

<!-- SECTION:PLAN:BEGIN -->
Reproduce through the HTTP entry with a two-model external provider. Follow the selected canonical model’s existing observed context through queue choice, reservation and send. Cover distinct limits, withdrawn evidence and capacity contention. Verify the deployment configuration reads the provider field and compare the provider and router catalog. Keep production traffic untouched during qualification.

Validate incomplete explicit declarations at config load and reload. At request admission distinguish permanently unusable authorized routes from temporary health or occupied capacity. Recheck on queued configuration changes and surface the same actionable error to the caller. Use model-bound discovery and configured provider concurrency without asserting physical lanes.
<!-- SECTION:PLAN:END -->
