---
id: TASK-276
title: Show available models and per-engine serving profiles in air top
status: Done
assignee:
  - '@gpt-6.2-astra'
created_date: '2026-12-04T07:07:00Z'
updated_date: '2026-12-04T07:38:00Z'
labels: []
milestone: m-5
dependencies: []
references:
  - src/Arboreal.InferenceRouter.Cli/TopScreen.cs
modified_files:
  - README.md
  - SPEC.md
  - src/Arboreal.InferenceRouter.Cli/AirTop.cs
  - src/Arboreal.InferenceRouter.Cli/TopScreen.cs
  - src/Arboreal.InferenceRouter.Cli/AirTop.Models.cs
  - src/Arboreal.InferenceRouter/Monitoring/RouterMonitor.cs
  - src/Arboreal.InferenceRouter/Monitoring/RouterMonitor.Catalog.cs
  - tests/Arboreal.InferenceRouter.Tests/RouterMonitorTests.cs
  - tests/Arboreal.InferenceRouter.Tests/RouterMonitorTests.Catalog.cs
  - tools/air-top/check-navigation.py
priority: high
ordinal: 275000
---

## Description

<!-- SECTION:DESCRIPTION:BEGIN -->
Operators need a read-only table of configured model placements and their advertised context and parallelism, including cold engines.
<!-- SECTION:DESCRIPTION:END -->

## Acceptance Criteria
<!-- AC:BEGIN -->
- [x] #1 Ordinary Models shows each catalog model on each offering engine, with all advertised context windows and lane counts.
- [x] #2 Existing tab numbers and scoped views remain intact. Empty, unavailable and changed catalogs are handled and stable selection is preserved.
- [x] #3 Focused monitor and terminal checks pass on synthetic catalog data. Opening the tab sends no inference or lifecycle requests.
<!-- AC:END -->

## Implementation Plan

<!-- SECTION:PLAN:BEGIN -->
Append ordinary tab 6. Read the existing admin catalog while visible using bounded cancellable requests; preserve independent status/feed, refresh on change, and avoid exposing stale inventory after authorization loss. Render stable sorted model–engine placements and profile pairs from the advertised catalog, with exact values in detail and missing profiles explicit. Reuse existing table and navigation. Update README and SPEC; qualify read-only behavior, resize/navigation and multi-engine fixtures.
<!-- SECTION:PLAN:END -->

## Implementation Notes

<!-- SECTION:NOTES:BEGIN -->
The [merged Models tab](https://github.com/ArborealML/Inference-Router/pull/224) lists each model and engine with its advertised context windows and lane counts. All 15 focused checks and native terminal navigation passed. The installed CLI displayed all 14 catalog placements. [Hosted Linux CI](https://github.com/ArborealML/Inference-Router/actions/runs/47288541784) passed the full Release suite, native publish and executable checks. Verification used catalog metadata and synthetic fixtures.
<!-- SECTION:NOTES:END -->
