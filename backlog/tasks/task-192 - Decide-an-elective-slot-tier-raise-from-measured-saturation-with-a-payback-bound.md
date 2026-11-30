---
id: TASK-192
title: >-
  Decide an elective slot-tier raise from measured saturation with a payback
  bound
status: To Do
assignee:
  - '@gpt-6.2-astra'
created_date: '2026-11-26T01:06:00Z'
updated_date: '2026-11-30T10:50:00Z'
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
1. First deliver same-context lane increases for one managed host. On ordinary dispatch wakes, take the pending tickets that could actually use the same model, quant and context, in scheduler order. Respect thread limits, exact profile pins, tool-continuation fairness and alternate routes. Count each ticket once. After drain, require enough independent work to use an additional lane.
2. Add an observation-only decision. For the same work, estimate elapsed time until the last ticket finishes if AIR keeps serving versus drains and relaunches. The keep case refills free slots during drain time. Use adopted per-host recipe timings at actual occupancy, including partial batches. Charge the upgrade for remaining active service, relaunch, readiness and lost warm-prefix prefill exactly once. Missing comparable measurements keeps the resident. Report estimates, reason and chosen recipe through existing diagnostics.
3. Enable by host/model configuration after qualification. Require a conservative saving beyond measurement uncertainty, within configured drain/outage limits and cooldown. Consider admission room on existing physical lanes first. Recheck demand and resident generation before drain and immediately before teardown. If the advantage disappears, reopen admission. Only the existing lifecycle owner may switch. Preserve original tickets and streams. Verify target recipe, context and measured slots before dispatch. On failure reconcile ownership and apply persistent backoff.
4. Test with a fake clock, then replay identical singleton, burst, staggered, cancellation and tool-return workloads against fixed and adaptive policies. Record completion times, peer waits, downtime and repeated swaps. Qualify one configured one-lane/two-lane pair before enabling it. Keep startup selection, context changes and downsizing in their existing milestones.
<!-- SECTION:PLAN:END -->

## Implementation Notes

<!-- SECTION:NOTES:BEGIN -->
Preserve TASK-189 no-op, TASK-195 identity and TASK-196 explanation. Supersedes upsize-only policy.

Independent plan review dispatched November 30 covering the finish-time comparison, drain races and qualification gates. Implementation has not started.
<!-- SECTION:NOTES:END -->
