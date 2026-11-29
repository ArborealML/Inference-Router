---
id: TASK-234
title: Prove DeepSeek request fit from the same prompt Maya generates
status: Done
assignee:
  - '@gpt-6.2-astra'
created_date: '2026-11-29T00:18:00Z'
updated_date: '2026-11-29T01:26:00Z'
labels: []
milestone: m-22
dependencies: []
references:
  - https://github.com/ArborealML/project-maya
priority: high
ordinal: 233000
---

## Description

<!-- SECTION:DESCRIPTION:BEGIN -->
Maya computes ordinary DeepSeek request fit with the same preparation used by generation. Router adoption and deployment are tracked separately.
<!-- SECTION:DESCRIPTION:END -->

## Acceptance Criteria
<!-- AC:BEGIN -->
- [x] #1 A read-only fit request and the ordinary generation path share final initial token IDs across forced tools, tool results, typed text, and supported reasoning and shared defaults.
- [x] #2 The receipt separates input, reserved output, possible internal continuation growth and native slack. Every generation start enforces the matched plan and actual resident context, including after internal restarts.
- [x] #3 Counting cannot alter guard counters, conversation slots, tool order, shared settings or generation output. Changed settings or an unsupported input cannot produce a positive fit.
- [x] #4 Real-template CPU fixtures cover forced DSML, repeated tool calls and quoted reasoning stop tokens at the exact fit boundary. Hidden blocked calls never escape as executable client tools.
<!-- AC:END -->

## Implementation Plan

<!-- SECTION:PLAN:BEGIN -->
Extract the text-only initial preparation shared with generation; retain guard diagnostics on actual generation only. Bind an additive fit protocol to identical request bytes, native renderer and current effective settings. Compute separate conservative growth for server-inserted continuations and enforce remaining output and positive room before every generation call. Preserve full ordinary output allowance and guard behavior. An unresolved or excessively large bound refuses numeric fit. Coordinate the matching opt-in with AIR. Qualify using the existing native template and fake engine before any live deployment.
<!-- SECTION:PLAN:END -->

## Implementation Notes

<!-- SECTION:NOTES:BEGIN -->
The [native planner](https://github.com/ArborealML/project-maya/pull/3) landed after 20 exact-source tests using the deployed template and real tokenizer. Three recorded inputs matched 291, 291 and 421 generated prompt tokens. Controls cover bounded planner work, hidden tool handling and generation restart. The composed telemetry and fit build separately passed 28 tests. This result covers the native planner, with installed routing qualification tracked in the AIR milestones.
<!-- SECTION:NOTES:END -->
