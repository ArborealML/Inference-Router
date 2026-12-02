---
id: TASK-203
title: Dispatch independently admissible work across providers
status: In Progress
assignee:
  - '@gpt-6.2-sol-lifecycle'
created_date: '2026-11-27'
updated_date: '2026-12-02T11:25:00Z'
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
The [ordinary operator readout](https://github.com/ArborealML/Inference-Router/pull/126) reports queue advice. Disposable commercial fixtures held provider, account, model and key limits separately. At each limit, an independent provider completed while the original ticket queued, then that ticket resumed exactly once after release. Its HTTP snapshot and SSE wait event agreed on reason, scope, alias and observation ID. The stock terminal displayed the held account and alias. After completion current advice cleared while the historical event remained. Ten existing focused tests passed. No external provider was contacted. Criterion 9 remains open for protected exact-ticket wait history and scoped operator presentation. Protected lifecycle replay keeps its anchored cursor separate from transient wait observations, and the exact-ticket design must share bounded relay capacity. Existing protected restart and isolation evidence is in the [hosted qualification](https://github.com/ArborealML/Inference-Router/actions/runs/46187733259).
<!-- SECTION:NOTES:END -->
