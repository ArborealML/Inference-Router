---
id: TASK-265
title: Qualify standard Flash Next response completion and prefix reuse
status: Done
assignee:
  - '@gpt-6.2-astra'
created_date: '2026-12-02T09:22:00Z'
updated_date: '2026-12-02T09:40:00Z'
labels: []
dependencies: []
priority: high
ordinal: 264000
---

## Description

<!-- SECTION:DESCRIPTION:BEGIN -->
Qualify the standard base model in a disposable local session. The owner requires separate explicit approval for any subsequent use of uncensored Qwen.
<!-- SECTION:DESCRIPTION:END -->

## Acceptance Criteria
<!-- AC:BEGIN -->
- [x] #1 Record the base model’s selected window, observed backend capacity, reasoning choices, effective output ceiling and final stop reason.
- [x] #2 Measure reused and freshly evaluated prompt tokens on the unchanged continuation. When unexpected churn reproduces, locate the earliest changed prefix boundary and rerun the failing case after correction.
- [x] #3 Record the verified outcome for the standard base model, including conditions and measurements when a reported failure cannot be reproduced.
<!-- AC:END -->

## Implementation Plan

<!-- SECTION:PLAN:BEGIN -->
Use the observed resident base window and run a short tool sequence. Capture the effective request controls, terminal outcome and continuation cache accounting. Investigate the earliest changed boundary if unexpected churn reproduces.
<!-- SECTION:PLAN:END -->

## Implementation Notes

<!-- SECTION:NOTES:BEGIN -->
Two disposable base-model runs each called the read tool and returned the correct fixture code with stop. Backend reported the base weights loaded at 524288 tokens and one slot. Pi offered low, medium and xhigh reasoning. Both measured POSTs sent a 524288-token context minimum, a 32768-token output ceiling and low reasoning. The instrumented continuation reused 3213 prompt tokens and evaluated 122 fresh; the other reused 3215 and evaluated 124. Neither truncation nor complete cache loss reproduced under these conditions. The earlier default-window [correction](https://github.com/ArborealML/Inference-Router/pull/207) was present.
<!-- SECTION:NOTES:END -->
