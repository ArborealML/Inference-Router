---
id: TASK-263
title: Summarize fleet availability and work per host in the terminal
status: Done
assignee:
  - '@gpt-6.2-astra'
created_date: '2026-12-02T07:45:00Z'
updated_date: '2026-12-02T08:06:00Z'
labels: []
milestone: m-15
dependencies: []
priority: high
ordinal: 262000
---

## Description

<!-- SECTION:DESCRIPTION:BEGIN -->
Group machines and providers by declared identity. Summarize availability and current work per host and retain engine details on selection.
<!-- SECTION:DESCRIPTION:END -->

## Acceptance Criteria
<!-- AC:BEGIN -->
- [x] #1 Known hosts summarize current serving and in-flight work.
- [x] #2 One unidentified group preserves each engine and stable selection.
- [x] #3 A disposable native terminal verifies missing and stale observations.
<!-- AC:END -->

## Implementation Plan

<!-- SECTION:PLAN:BEGIN -->
Use one status snapshot. Qualify mixed identities, selection and missing evidence, install the client and verify the operational inventory.
<!-- SECTION:PLAN:END -->

## Implementation Notes

<!-- SECTION:NOTES:BEGIN -->
The [Hosts table](https://github.com/ArborealML/Inference-Router/pull/208) passed eleven focused checks, a native terminal fixture and hosted CI. Independent review identified stale model rosters on unhealthy or switching engines. The corrected summary uses healthy, nonswitching rosters. A fresh installed terminal showed one machine and one commercial provider with their respective in-flight counts after a metadata-only hot reload.
<!-- SECTION:NOTES:END -->
