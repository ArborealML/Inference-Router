---
id: TASK-72
title: >-
  Drain the waiting queue by age-weighted value before switching, without
  ping-pong
status: In Progress
assignee:
  - '@gpt-6.2-sol-scheduling'
created_date: '2026-11-18T01:22:00Z'
updated_date: '2026-12-04T03:45:00Z'
labels: []
milestone: m-5
dependencies:
  - TASK-69
  - TASK-25
  - TASK-51
  - TASK-71
  - TASK-273
references:
  - src/Arboreal.InferenceRouter/RouterCore.ToolContinuations.cs
priority: high
ordinal: 72000
---

## Description

<!-- SECTION:DESCRIPTION:BEGIN -->
The scheduling implementer is correcting precedence and cache-reuse predictions in the measured group scheduler. The live comparison awaits a separate owner-approved window.
<!-- SECTION:DESCRIPTION:END -->

## Acceptance Criteria
<!-- AC:BEGIN -->
- [ ] #1 Under continuing arrivals for A and B, count switches and completed cohorts. A bounded-load test respects the SPEC switch limit while serving both models repeatedly.
- [ ] #2 With bounded inference durations and continuing B arrivals inside capacity, an aged eligible A completes within the SPEC scheduling bound. A separate overload test verifies bounded queue expiry and its event.
- [ ] #3 For eligible hosts, batching uses measured transition cost and hysteresis while the maximum-wait bound still protects aged requests. Demand and age cannot override a host refusal.
- [ ] #4 With B resident and eight B tickets plus one equally aged A ticket queued before dispatch, all eight B tickets finish before the switch to A. Record one B-to-A transition and successful A completion.
- [ ] #5 Repeat the fixed cohort with A initially resident. With the batch selected before dispatch, verify A-to-B then B-to-A, eight successful B completions before A, and no intervening switch.
- [ ] #6 Concurrent independent Pi sessions complete same-model and mixed-model requests through one AIR queue. Correlate each session’s streamed replies, model, ticket order and observed transitions.
- [ ] #7 Record per-engine/model switch duration, prompt tokens actually processed, prefill time and supported cache reuse, alongside queue wait and time to first output. Mark unavailable observations explicitly.
<!-- AC:END -->

## Implementation Plan

<!-- SECTION:PLAN:BEGIN -->
Compare the same eligible cohort in resident-first and alternate-first order within its physical group. Include measured transitions, re-prefill and bounded estimates of service and tool return, with a sparse-data fallback. Preserve first draw, protected and overdue peers, authorization and exact-take rechecks. Observe shadow decisions without taking a draw. Compare both policies under fixed arrivals and repeated paired runs before activation. Live inference requires separate approval.
<!-- SECTION:PLAN:END -->

## Implementation Notes

<!-- SECTION:NOTES:BEGIN -->
The baseline scheduler preserves distinct session identities, retires a completed physical HTTP use before admitting an alternate and passed the three offline deadline cases at e13ba1f. Sustained switch-rate proof and live host timings remain open.

The opt-in policy compares the last completion and uses mean as a tie-breaker. Keep legacy batch-order controls, counterbalance workloads, preserve per-peer waits and count overdue bypass. Ordinary Pi reviewers must qualify through the actual streaming request handler. Sparse evidence keeps the baseline policy.

Independent review of the initial candidate identified priority inversion across models, warm prefix credit after an intervening admission and incomplete eligibility rechecks before deferral. Fix and exercise all three before permitting measured-mode trials. The [hosted build](https://github.com/ArborealML/Inference-Router/actions/runs/47261088132) at 69ca362a also failed CA1861 on two constant arrays in the scheduling fixture. The scheduling implementer owns correction and the normal Release analyzer build. For paired trials keep initial cache, lanes and arrivals matched. Retain failures and overdue bypasses. The real capture window awaits owner approval.
<!-- SECTION:NOTES:END -->
