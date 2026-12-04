---
id: TASK-72
title: >-
  Drain the waiting queue by age-weighted value before switching, without
  ping-pong
status: Waiting
assignee:
  - '@gpt-6.2-astra'
created_date: '2026-11-18T01:22:00Z'
updated_date: '2026-12-04T04:11:00Z'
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
Wake when TASK-275 returns its physical baseline measurements. Use them to establish which provider counters are available. A paired live policy comparison needs sufficient compatible history and separate owner approval.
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
The [opt-in scheduling change](https://github.com/ArborealML/Inference-Router/pull/223) passed 210 focused Release cases with analyzers. In two counterbalanced fake-engine runs with a 400 ms tool gap, baseline and shadow finished at 570 ms. Measured ordering finished at 560 ms, reduced the challenger wait from 440 to 40 ms and added a switch and 30 ms of cold prefill. With a 50 ms tool gap the resident served first. Through ordinary streaming Pi headers the last-completion rule chose 13 s over 15 s despite a worse mean. Three targets, sparse history, first draw and overdue precedence were exercised.

Review corrected priority bypass, impossible warm prefix reuse, a winner losing eligibility and a potential deadlock between tool demand and tuning. Final review verified exact warm admission and ordinary drain fences. The analyzer failure in the [earlier build](https://github.com/ArborealML/Inference-Router/actions/runs/47261088132) was corrected. The full suite, native build and stock executable checks passed in [Linux CI](https://github.com/ArborealML/Inference-Router/actions/runs/47263707407).

Legacy fixed-batch controls, bounded sustained arrivals, overdue/expiry and independent physical Pi sessions remain separate criteria. The e13ba1f baseline verified alternate admission after physical release and the three offline deadline cases. Keep initial cache, lanes, arrivals and payloads matched, retain censored cases, measure actual last completion, and require repeatable gain with no additional overdue bypass before recommending activation. The default stays off.
<!-- SECTION:NOTES:END -->
