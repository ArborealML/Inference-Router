---
id: TASK-265
title: >-
  Qualify Flash Next response completion and prefix reuse across configured
  variants
status: Testing
assignee:
  - '@gpt-6.2-astra'
created_date: '2026-12-02T09:22:00Z'
updated_date: '2026-12-02T09:31:00Z'
labels: []
dependencies: []
priority: high
ordinal: 264000
---

## Description

<!-- SECTION:DESCRIPTION:BEGIN -->
A session using the base variant repeatedly truncated final answers. The uncensored variant also showed unexpected reasoning options and cache misses. Qualify the configured variants using disposable local sessions and the same short tool sequence.
<!-- SECTION:DESCRIPTION:END -->

## Acceptance Criteria
<!-- AC:BEGIN -->
- [ ] #1 Record each selected window, observed backend capacity, reasoning choices, effective output ceiling and final stop reason.
- [ ] #2 Measure reused and freshly evaluated prompt tokens on the unchanged continuation. When unexpected churn reproduces, locate the earliest changed prefix boundary and rerun the failing case after correction.
- [ ] #3 Record the verified outcome for both variants, including conditions and measurements when a reported failure cannot be reproduced.
<!-- AC:END -->

## Implementation Plan

<!-- SECTION:PLAN:BEGIN -->
Reuse the existing base-window observation. Exercise the two variants sequentially, compare the rendered histories if the prefix changes, then qualify any correction at its source. Reuse the stable reasoning boundary checks where applicable.
<!-- SECTION:PLAN:END -->

## Implementation Notes

<!-- SECTION:NOTES:BEGIN -->
The paired disposable local tool-turn qualification starts on the verified resident base variant and records wire caps, stop reasons and cache accounting before switching to the alternate.
<!-- SECTION:NOTES:END -->
