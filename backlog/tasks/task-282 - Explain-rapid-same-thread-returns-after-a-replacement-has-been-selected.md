---
id: TASK-282
title: Explain rapid same-thread returns after a replacement has been selected
status: Preparing
assignee:
  - '@gpt-6.2-astra'
created_date: '2026-12-12T00:07:00Z'
labels: []
dependencies: []
priority: high
ordinal: 281000
---

## Description

<!-- SECTION:DESCRIPTION:BEGIN -->
Investigate the interval between replacement selection and physical switch start. In a contiguous retained subset of the first full day after PR 226, 37 consecutive switches alternated between two destinations. Of 36 reversals, three returning requests were already queued at the preceding selection, 29 arrived during preparation and four arrived later. All 29 matched an earlier request on the same thread and model. Median return gap was 130 ms. Eighteen followed a completion and eleven followed cancellation. The feed does not establish a semantic tool finish, declared preference or safe preemption.
<!-- SECTION:DESCRIPTION:END -->

## Acceptance Criteria
<!-- AC:BEGIN -->
- [ ] #1 Separate request arrival, accepted ownership, replacement selection and physical launch in an anonymous timeline. Report the limits of inference from queued and terminal events.
- [ ] #2 Reproduce the observed timing with fake engines for an active declared offer, an ordinary open chain, cancellation and missing finish. Distinguish permitted switches from loss of valid protection.
- [ ] #3 Identify the earliest safe decision point and compare fixed workloads by time to last completion, switch count and unfinished requests. Preserve existing grace values, fairness, accepted ownership and client safety.
<!-- AC:END -->

## Implementation Plan

<!-- SECTION:PLAN:BEGIN -->
Audit current settlement, offer and replacement boundaries against the measured timings. Use disposable controlled-clock cases to isolate behavior before and after selection. Obtain independent review before code changes. Do not infer tool semantics from transport completion, retry a sent inference or interrupt a live switch.
<!-- SECTION:PLAN:END -->
