---
id: TASK-203
title: Dispatch independently admissible work across providers
status: To Do
assignee:
  - '@gpt-6.2-astra'
created_date: '2026-11-27'
updated_date: '2026-11-28T19:15:40Z'
labels: []
milestone: m-17
dependencies: []
priority: high
ordinal: 203000
---

## Description

<!-- SECTION:DESCRIPTION:BEGIN -->
Eligible requests must progress while an independent provider is occupied. Preserve original priority and enqueue order among requests competing for capacity. Provider backoff, scoped ownership and remaining diagnostic cases retain their acceptance here.
<!-- SECTION:DESCRIPTION:END -->

## Acceptance Criteria
<!-- AC:BEGIN -->
- [x] #1 With a local slot or lifecycle operation held, a ready remote request of the same model and of a different model reaches its capture backend before release.
- [x] #2 Repeat with remote capacity/backoff held and with two independent private resource groups. A real shared cap still blocks and reports its scope.
- [x] #3 Select available alternatives before unavailable or activatable routes; definitive refusal permits reconsideration without duplicate grants or losing original ticket age.
- [x] #4 A blocked prefix and continuously replenished early queue cannot hide later eligible work. Test complete rounds, cancellation and ordering changes at exact removal.
- [x] #5 Pure eligibility never acquires a drain owner. An accepted preparation is scoped to one domain and ticket; retire it before reassignment.
- [x] #6 Reuse the revision/arm/recheck wake protocol; arrivals, release, readiness, refusal, cancellation and due deadlines wake exactly as needed without busy-spin.
- [x] #7 SPEC §§5.4–5.5 and 14 describe independent progress and priority-only ordering; focused tests preserve exact admission, terminal-before-waiter and existing caps.
- [x] #8 Finite rounds terminate despite arrivals; resource-aware exact take cannot bypass an earlier currently admissible competitor for the same resource or spin on a permanently blocked predecessor.
- [ ] #9 Status/events and CLI/monitor identify exact blocking resource or shared cap, available alternatives and wait/refusal scope using existing bounded read models.
<!-- AC:END -->

## Implementation Plan

<!-- SECTION:PLAN:BEGIN -->
Retain the existing admission and fairness checks. Complete the operator readout using the same per-request model, profile, context and policy decisions as normal routing. Capture results from the current pass. A global cap can block execution even when a specific route otherwise fits. Label skipped candidates as unevaluated. A diagnostic probe must never reserve spend, claim a drain or contact a provider.

Publish one bounded snapshot on the ticket and event. Bind its validity to the queue entry, policy, configuration, candidate set, relevant route and shared-resource revisions. Inspect the current global wake check: unrelated engine changes can suppress a valid report, but new eligible alternatives, including omitted ones, must invalidate stale claims. Preserve exact dispatch wake handling and queue ordering. Suppress unchanged reports.

Through the ordinary chat API exercise equal model names with incompatible contexts or strict profiles, a shared cap and a genuinely eligible alternative. Change an unrelated engine during publication, then change a relevant candidate. Verify ticket, events, CLI and monitor agree on the blocker, alternatives, truncation and expiry, with zero new effects.
<!-- SECTION:PLAN:END -->

## Implementation Notes

<!-- SECTION:NOTES:BEGIN -->
[Finite dispatch rounds](https://github.com/ArborealML/Inference-Router/pull/88) and [two-domain preparation](https://github.com/ArborealML/Inference-Router/pull/94) landed. IndependentDomainSendsWhileOtherDomainIsAtItsPreparationLimit covers both directions with shared and distinct models. SharedThreadCapBlocksAnIndependentDomainUntilExecutionReleasesIt qualifies intentional shared credit. [Provenance map](../milestones/wave1-publication-map.json) records the reviewed publication.

[Provider progress](https://github.com/ArborealML/Inference-Router/pull/101) qualified real HTTP delivery on warm and cold local routes while the remote slot stayed held. DrainProbeIsPureAndTheOnlyAcceptedInterestRetiresBeforeReassignmentOrExpiry checks three pure probes, one accepted intent, and its removal before the same original reaches the alternative or expires. Header429WakesOnlyItsAccountAtTheMonotonicDueTime in the [commercial capacity tests](https://github.com/ArborealML/Inference-Router/blob/cb88217/tests/Arboreal.InferenceRouter.Tests/DirectChatTransportTests.CommercialCapacity.cs) measures both private and separate-account success before releasing the blocked alias. SharedLimitBlocksOnlyItsScopeAcrossAliases checks provider, account, model and key limits. [Integrated CI](https://github.com/ArborealML/Inference-Router/actions/runs/46175299257) exercised these cases.

The remaining diagnostic plan has been dispatched for independent review against 507746d. Operator diagnostics remain open. Existing ticket and event observations report model-scoped candidates. Qualify full profile eligibility and publication under unrelated engine changes before claiming those alternatives are available.
<!-- SECTION:NOTES:END -->
