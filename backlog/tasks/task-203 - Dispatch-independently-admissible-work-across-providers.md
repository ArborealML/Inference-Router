---
id: TASK-203
title: Dispatch independently admissible work across providers
status: In Progress
assignee:
  - '@gpt-6.2-sol-lifecycle'
created_date: '2026-11-27'
updated_date: '2026-11-28T20:16:00Z'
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
Capture the admitted model, profile, context, access and actual scheduler outcomes. Exclude permanently incompatible and inaccessible routes, including from truncation totals. A final take refusal supersedes a ready probe. Report plugin waits at scheduler scope. Never repeat a plugin, commercial probe, reservation, drain, timer or I/O for diagnostics.

Keep current advice only while its queue entry, fairness competitors, configuration, policy, candidate membership, relevant capacities and deadlines still match. Include omitted candidates, dynamic membership, profile switching, private preparation, subscription ingress and shared commercial limits. Preserve the existing dispatch wake protocol. Recheck compact evidence on read. Historical events stay historical; equal refreshes extend validity without duplicate events. Bound output to eight rows.

Qualify ordinary requests with incompatible profiles, a shared cap and an independent alternative; change unrelated and relevant state before and after publication. Cover plugins, dynamic candidates, ninth-route truncation, expiry and cancellation. Compare ticket, event, CLI and monitor while counting side effects.
<!-- SECTION:PLAN:END -->

## Implementation Notes

<!-- SECTION:NOTES:BEGIN -->
[Independent dispatch](https://github.com/ArborealML/Inference-Router/pull/101) qualified HTTP delivery across held local and remote capacity. [Finite rounds](https://github.com/ArborealML/Inference-Router/pull/88) and [scoped preparation](https://github.com/ArborealML/Inference-Router/pull/94) preserve fairness and exclusive claims. Header429WakesOnlyItsAccountAtTheMonotonicDueTime and SharedLimitBlocksOnlyItsScopeAcrossAliases cover scoped commercial admission.

Plan review at 507746d found the global revision check and all-route validity suppress advice on unrelated wakes, while profile switching and completed private preparation can go untracked. Existing snapshots can outlive their evidence. The revised plan addresses those cases and preserves actual final refusals and plugin outcomes.

The [operator readout](https://github.com/ArborealML/Inference-Router/pull/126) passed 115 focused Release cases at 39ede4e. Protected ticket reads expose current advice. The protected event feed retains committed transitions across restart. The [hosted run](https://github.com/ArborealML/Inference-Router/actions/runs/46185391271) passed nine isolated cases. Review found an undersized loaded model could appear as eligible without a fitting tier. The correction at cd51840 passed 114 focused checks; both no-tier controls failed on 39ede4e. Hosted qualification of 94b9bb0 is pending. Assertions cover both ingresses, a nonzero restart cursor and exact blocked-body counts. Criterion 9 still requires protected wait events. The exact-ticket stream design keeps its scoped cursor separate from anchored lifecycle replay and shares bounded relay capacity.
<!-- SECTION:NOTES:END -->
