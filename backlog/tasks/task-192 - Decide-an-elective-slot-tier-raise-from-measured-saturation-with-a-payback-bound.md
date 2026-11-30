---
id: TASK-192
title: >-
  Decide an elective slot-tier raise from measured saturation with a payback
  bound
status: To Do
assignee:
  - '@gpt-6.2-astra'
created_date: '2026-11-26T01:06:00Z'
updated_date: '2026-11-30T11:30:00Z'
labels: []
milestone: m-22
dependencies:
  - TASK-183
  - TASK-190
  - TASK-197
  - TASK-198
  - TASK-195
  - TASK-216
  - TASK-191
references:
  - src/Arboreal.InferenceRouter/Scheduling/PrefixAwareScheduler.cs
  - src/Arboreal.InferenceRouter/Scheduling/LocalLifecycleGroup.cs
  - src/Arboreal.InferenceRouter.Cli/AirTuneProgressive.Waves.cs
priority: high
ordinal: 184000
---

## Description

<!-- SECTION:DESCRIPTION:BEGIN -->
AIR independently selects context, physical lanes and admission target for actual active/enqueued eligible work. Fit is hard; required expansion differs from elective resizing. Optimize finite-work service, not perpetual saturation; priority only selects competing pending work.
<!-- SECTION:DESCRIPTION:END -->

## Acceptance Criteria
<!-- AC:BEGIN -->
- [ ] #1 Compare same cohort using measured full/partial wave times at exact recipe, context, physical lanes and occupancy; include unavoidable drain, transition and cache loss.
- [ ] #2 Compare singleton, underfilled, burst, full, mixed-context and staggered workloads to fixed baseline. Missing comparable evidence retains feasible incumbent.
- [ ] #3 At unchanged context vary admission/physical lanes when beneficial; at unchanged lanes expand and contract context where qualified.
- [ ] #4 Admission-only changes never restart or claim physical memory/speed recovery; lowering target permits natural drain.
- [ ] #5 Required fitting expansion obeys bounded wait/activation; elective physical changes require conservative benefit, hysteresis, cooldown and outage bounds.
- [ ] #6 Committed transition closes only conflicting admissions, preserves streams and refuses unsafe drain/identity; unrelated domains progress.
- [ ] #7 Select cohort by existing pending order/eligibility before optimization; no priority-dependent throughput, context, spending or lanes.
- [ ] #8 SPEC §§5, 7.6, 10, 14 replace contraction non-goal, record thresholds/uncertainty and report actual/desired/available capacity. Untested recipes never qualify.
- [ ] #9 Per-model and per-host elective changes obey explicit drain/outage budgets, hysteresis and cooldown; failed-attempt backoff survives restart.
- [ ] #10 Synthetic estimator/controller fixtures land disabled; each production mode requires adopted real comparable evidence, including representative mixed/staggered replays when enabled; physical mutation uses the sole manager authority.
- [ ] #11 Existing status/events and CLI/monitor show desired/actual W/P/C, occupancy, qualified evidence, decision rationale and transition/cooldown scope with bounded redacted detail.
<!-- AC:END -->

## Implementation Plan

<!-- SECTION:PLAN:BEGIN -->
1. Observe ordinary dispatch without reserving work. Compare configured same-host, model, quant and context recipes, initially one qualified one-lane/two-lane pair. Count each original ticket once under its own route eligibility, queue order, thread permits, deadlines, pins and tool-return fairness. Exclude speculative arrivals. Abstain if alternate routing or displaced work cannot be accounted for. Use spare verified lanes first.
2. Compare last completion of identical active and ready work from now. Keeping the resident refills slots normally. Expansion drains conflicting uses, relaunches, verifies readiness and serves remaining work. Use adopted host measurements for exact recipes, occupancy, partial batches, workload sizes, rolling refill and cache conditions. Charge cold prefill once. Unknown evidence retains the resident. Require sustained conservative savings beyond uncertainty and bounded peer wait.
3. Bind the explicit target, evidence, resident generation and group revision to one eligible original queued owner. The existing host manager drains only its conflict group. Before any residency-changing action, fence ownership and recompute remaining benefit from now; require independent pending work for both lanes. Lost owner or advantage reopens admission before mutation. After mutation reconcile even on cancellation. Preserve streams and ticket identity; publish capacity only after exact recipe, context and physical slots verify.
4. Bound every drain attempt, including aborts, by host/model attempt and closure budgets, cooldown and one overall deadline including recovery. Persist backoff across restart. Report desired and verified lanes, both time estimates, uncertainty, skips, closures and outages. Test with a fake clock; replay fixed versus adaptive bursts, cancellations, tool returns, competing routes and warm/cold prefixes. Enable only for the qualified pair by configuration.
<!-- SECTION:PLAN:END -->

## Implementation Notes

<!-- SECTION:NOTES:BEGIN -->
Independent review of e40d7415 requested revisions. The plan now keeps an exact queued owner, counts displaced work, separates remaining costs at final recheck and budgets aborted drains. Observer first; production requires measured evidence and safe recovery. Startup selection, context changes and downsizing retain their existing scope.
<!-- SECTION:NOTES:END -->
