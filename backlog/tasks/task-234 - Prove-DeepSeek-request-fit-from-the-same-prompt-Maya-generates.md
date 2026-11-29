---
id: TASK-234
title: Prove DeepSeek request fit from the same prompt Maya generates
status: Preparing
assignee:
  - '@gpt-6.2-sol-config'
created_date: '2026-11-29T00:18:00Z'
updated_date: '2026-11-29T00:22:00Z'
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
The native fit plan has passed source review. Implementation follows the explicit-floor preview correction. The installed Maya meter undercounted a forced tool call and overcounted repeated tool results. Automatic allocation needs a native fit contract for ordinary text, tools and reasoning that preserves the existing meter, cache and legacy generation.
<!-- SECTION:DESCRIPTION:END -->

## Acceptance Criteria
<!-- AC:BEGIN -->
- [ ] #1 A read-only fit request and the ordinary generation path share final initial token IDs across forced tools, tool results, typed text, and supported reasoning and shared defaults.
- [ ] #2 The receipt separates input, reserved output, possible internal continuation growth and native slack. Every generation start enforces the matched plan and actual resident context, including after internal restarts.
- [ ] #3 Counting cannot alter guard counters, conversation slots, tool order, shared settings or generation output. Changed settings or an unsupported input cannot produce a positive fit.
- [ ] #4 Real-template CPU fixtures cover forced DSML, repeated tool calls and quoted reasoning stop tokens at the exact fit boundary. Hidden blocked calls never escape as executable client tools.
<!-- AC:END -->

## Implementation Plan

<!-- SECTION:PLAN:BEGIN -->
Extract the text-only initial preparation shared with generation; retain guard diagnostics on actual generation only. Bind an additive fit protocol to identical request bytes, native renderer and current effective settings. Compute separate conservative growth for server-inserted continuations and enforce remaining output and positive room before every generation call. Preserve full ordinary output allowance and guard behavior. An unresolved or excessively large bound refuses numeric fit. Coordinate the matching opt-in with AIR. Qualify using the existing native template and fake engine before any live deployment.
<!-- SECTION:PLAN:END -->

## Implementation Notes

<!-- SECTION:NOTES:BEGIN -->
Independent source review identified mutable tool ordering, loop-guard notes and collapse, forced tool prefixes, hidden tokens on reasoning restarts and the one-token continuation after exhaustion. These distinguish an actual native fit receipt from the existing UI counter. The initial AIR ingress and Pi explicit minimum can land separately.
<!-- SECTION:NOTES:END -->
