---
id: TASK-225
title: Tune engine batch size and microbatch size for each model and host
status: To Do
assignee:
  - '@gpt-6.2-astra'
created_date: '2026-11-28T18:49:00Z'
labels: []
milestone: m-14
dependencies:
  - TASK-171
  - TASK-224
ordinal: 224000
---

## Description

<!-- SECTION:DESCRIPTION:BEGIN -->
Extend air tune to search the engine settings that control how many prompt tokens are processed together. Keep client concurrency and context capacity fixed when comparing batch settings. An engine adapter declares the settings and bounded candidate values its runtime supports. Report the best measured setting for the selected workload.
<!-- SECTION:DESCRIPTION:END -->

## Acceptance Criteria
<!-- AC:BEGIN -->
- [ ] #1 Represent logical token batch size and physical microbatch size separately where supported. Map each to the engine's documented units and constraints. An unsupported setting has an explicit result.
- [ ] #2 Compare the current settings with bounded candidates on identical inputs, model, hardware, context, concurrency and cache state. Verify the effective runtime values before scoring a trial.
- [ ] #3 Report prefill tokens/s, time to first token, decode tokens/s and peak memory for each eligible trial. Exclude failed, out-of-memory and service-floor violations from recommendations.
- [ ] #4 Return the best measured settings under the selected workload objective and memory and latency limits. Preserve ties, skipped candidates and the baseline when no improvement qualifies. Apply a winner only through explicit adoption.
- [ ] #5 Single-model tuning and the resumable catalog sweep use the same search. Evidence and resume identities distinguish every tested batch configuration.
<!-- AC:END -->
