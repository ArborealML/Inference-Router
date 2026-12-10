---
id: TASK-281
title: Diagnose the model-scoped rate window wake after reopen
status: To Do
assignee:
  - '@gpt-6.2-sol-scheduling'
created_date: '2026-12-10T13:07:00Z'
updated_date: '2026-12-10T22:27:00Z'
priority: high
labels: []
dependencies: []
ordinal: 280000
---

## Description

<!-- SECTION:DESCRIPTION:BEGIN -->
Determine whether timer registration after a clock advance can leave a commercial request queued after its rate window expires. In the [hosted Release run](https://github.com/ArborealML/Inference-Router/actions/runs/48551456095/attempts/1) at c5ed6480, the model-scoped unproved-commit header case timed out at line 550. The other 3390 executed cases passed.
<!-- SECTION:DESCRIPTION:END -->

## Acceptance Criteria
<!-- AC:BEGIN -->
- [ ] #1 Force clock advancement between delay calculation and timer registration and verify actual wake time and request selection.
- [ ] #2 Verify the parameterized controls and retain the original failing receipt alongside the hosted rerun.
<!-- AC:END -->

## Implementation Notes

<!-- SECTION:NOTES:BEGIN -->
All seven local controls passed and the [same-head hosted retry](https://github.com/ArborealML/Inference-Router/actions/runs/48551456095/attempts/2) passed. Source inspection found a possible late relative timer registration. The original timeout contains no timer trace. A deterministic check should distinguish delayed registration from commercial preparation or transport failure.
<!-- SECTION:NOTES:END -->
