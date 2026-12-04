---
id: TASK-276
title: Show available models and per-engine serving profiles in air top
status: In Progress
assignee:
  - '@gpt-6.2-sol-scheduling'
created_date: '2026-12-04T07:07:00Z'
updated_date: '2026-12-04T07:10:00Z'
labels: []
milestone: m-5
dependencies: []
references:
  - src/Arboreal.InferenceRouter.Cli/TopScreen.cs
priority: high
ordinal: 275000
---

## Description

<!-- SECTION:DESCRIPTION:BEGIN -->
Operators need a read-only table of configured model placements and their advertised context and parallelism, including cold engines.
<!-- SECTION:DESCRIPTION:END -->

## Acceptance Criteria
<!-- AC:BEGIN -->
- [ ] #1 Ordinary Models shows each catalog model on each offering engine, with all advertised context windows and lane counts.
- [ ] #2 Existing tab numbers and scoped views remain intact. Empty, unavailable and changed catalogs are handled and stable selection is preserved.
- [ ] #3 Focused monitor and terminal checks pass on synthetic catalog data. Opening the tab sends no inference or lifecycle requests.
<!-- AC:END -->

## Implementation Plan

<!-- SECTION:PLAN:BEGIN -->
Append ordinary tab 6. Read the existing admin catalog while visible using bounded cancellable requests; preserve independent status/feed, refresh on change, and avoid exposing stale inventory after authorization loss. Render stable sorted model–engine placements and profile pairs from the advertised catalog, with exact values in detail and missing profiles explicit. Reuse existing table and navigation. Update README and SPEC; qualify read-only behavior, resize/navigation and multi-engine fixtures.
<!-- SECTION:PLAN:END -->

## Implementation Notes

<!-- SECTION:NOTES:BEGIN -->
The existing admin catalog reports configured placements even when cold. Plan review confirmed placement keys and exact profile pairs, separate visible-only refresh, and clearing data on authorization denial. Retain tab numbers 1–5 in ordinary mode and existing scoped views.
<!-- SECTION:NOTES:END -->
