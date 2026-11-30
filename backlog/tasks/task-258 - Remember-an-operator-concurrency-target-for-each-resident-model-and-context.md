---
id: TASK-258
title: >-
  Set persistent concurrency per host engine and model with drain-first
  expansion
status: Done
assignee:
  - '@gpt-6.2-astra'
created_date: '2026-11-30T20:03:00Z'
updated_date: '2026-11-30T21:13:00Z'
labels: []
milestone: m-22
dependencies: []
references:
  - src/Arboreal.InferenceRouter/RouterCore.cs
  - src/Arboreal.InferenceRouter/RouterCore.HostInventory.cs
priority: high
ordinal: 257000
---

## Description

<!-- SECTION:DESCRIPTION:BEGIN -->
Remember one positive target per host, engine and concrete model across context changes. The current context bounds attainable lanes. The CLI operates independently of profile names.
<!-- SECTION:DESCRIPTION:END -->

## Acceptance Criteria
<!-- AC:BEGIN -->
- [x] #1 Set, show and clear against an unambiguous current resident. Stale writes cannot change the wrong model.
- [x] #2 Request 100000 when the current window supports two, serve two, retain 100000 across restart and context changes, and show requested, achievable, actual and effective counts.
- [x] #3 Use verified spare lanes immediately. For physical expansion close conflicting admissions, drain all active and reserved physical uses, then apply a supported same-context launch through the lifecycle owner.
- [x] #4 Withdraw or time out before mutation without interrupting active work. Reconcile issued mutations before publishing verified capacity. Queued requests retain identity, order, deadlines and cancellation.
- [x] #5 Cover independent settings, partial fulfillment, smaller targets, clear, retarget during drain, held streams, restart and context changes. Report drain, unsupported and failed outcomes.
- [x] #6 One persisted target of 100000 yields two verified lanes at the larger window and four automatically at a smaller required window that supports four, without a second setting change.
<!-- AC:END -->

## Implementation Plan

<!-- SECTION:PLAN:BEGIN -->
Persist host/engine/model intent independently of recipes. Resolve attainable lanes from supported same-context launches and existing hard limits. Keep a sufficient resident; otherwise choose the smallest sufficient same-window launch, or largest available below target. Request expansion immediately without waiting for inference demand. Revalidate latest intent and residency at the physical mutation boundary after drain. Verify the launch before raising admissions and preserve outstanding work. Test normal CLI and wire, isolated transition fixtures and persisted replay. Update SPEC and README.

Reevaluate from actual required context when eligible work arrives, even if the wider resident could serve it. A newly smaller floor can unlock more lanes after drain; keep all still-applicable context floors and exact pins. Empty queues alone do not establish a smaller required window.
<!-- SECTION:PLAN:END -->

## Implementation Notes

<!-- SECTION:NOTES:BEGIN -->
Merged in [PR 204](https://github.com/ArborealML/Inference-Router/pull/204). The final revision passed 180 focused tests, both native publishes and [hosted CI](https://github.com/ArborealML/Inference-Router/actions/runs/46511998867). The ordinary HTTP request held a larger resident through drain and then completed on four verified fixture lanes. Corrective review accepted recovery, stale-edit protection and alias handling. Native lifecycle tests used a fake Docker daemon; production hardware was not exercised.
<!-- SECTION:NOTES:END -->
