---
id: TASK-264
title: Open the terminal monitor on Hosts and number the tab shortcuts
status: Done
assignee:
  - '@gpt-6.2-astra'
created_date: '2026-12-02T08:29:00Z'
updated_date: '2026-12-02T08:51:00Z'
labels: []
dependencies: []
references:
  - src/Arboreal.InferenceRouter.Cli/TopScreen.cs
modified_files:
  - src/Arboreal.InferenceRouter.Cli/TopScreen.cs
  - src/Arboreal.InferenceRouter.Cli/AirTop.Hosts.cs
  - tests/Arboreal.InferenceRouter.Tests/AirTopTests.cs
  - tools/air-top/check-navigation.py
  - README.md
  - SPEC.md
priority: high
ordinal: 263000
---

## Description

<!-- SECTION:DESCRIPTION:BEGIN -->
Show Hosts first in the terminal monitor. Number each tab and allow direct selection by its displayed digit. Clarify mixed machine readiness with an engine count.
<!-- SECTION:DESCRIPTION:END -->

## Acceptance Criteria
<!-- AC:BEGIN -->
- [x] #1 Default startup selects Hosts. Every tab shows its one-based shortcut and bare digits select it from table and detail focus.
- [x] #2 Preserve explicit ticket following, mouse and arrow navigation, selection restoration and Threads preview scope.
- [x] #3 Mixed machine readiness shows the ready engine count. Test the installed terminal startup, labels and digits.
<!-- AC:END -->

## Implementation Plan

<!-- SECTION:PLAN:BEGIN -->
Keep one tab order for labels, shortcuts and navigation. Retain existing follow behavior. Replace the mixed readiness label using the existing engine gauges. Verify all five pages and the selected host in an isolated terminal.
<!-- SECTION:PLAN:END -->

## Implementation Notes

<!-- SECTION:NOTES:BEGIN -->
The [numbered monitor tabs](https://github.com/ArborealML/Inference-Router/pull/210) passed independent review, eleven focused Release checks, ordinary and relay native terminal fixtures, and hosted CI. A fresh installed client opened on Hosts, displayed all five shortcut labels and a mixed engine readiness count, and switched to Engines and back using the numbered keys.
<!-- SECTION:NOTES:END -->
