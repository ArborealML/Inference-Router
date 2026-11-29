---
id: TASK-236
title: Refresh the architecture map for the router, host manager, Pi and Tune
status: Done
assignee:
  - '@gpt-6.2-astra'
created_date: '2026-11-29T01:18:00Z'
updated_date: '2026-11-29T02:14:00Z'
labels: []
milestone: m-10
dependencies: []
type: docs
ordinal: 235000
---

## Description

<!-- SECTION:DESCRIPTION:BEGIN -->
Describe the current shipped implementation through the architecture CLI. Keep the split between the authoritative writer and the manager for each physical host visible even when both roles use the same executable.
<!-- SECTION:DESCRIPTION:END -->

## Acceptance Criteria
<!-- AC:BEGIN -->
- [x] #1 The map traces ingress, independent admission, host execution and recovery to current checked-in code.
- [x] #2 Pi context and sensitivity and the hardware tuning path identify their implemented limits and sources.
- [x] #3 A repeat scan and map validation identify broken links, uncurated generated elements and changes still needing review.
<!-- AC:END -->

## Implementation Plan

<!-- SECTION:PLAN:BEGIN -->
Curate the map through its CLI. Check source ownership and links, compare the protected request flow and host retirement boundary with production, then export and rescan.
<!-- SECTION:PLAN:END -->

## Implementation Notes

<!-- SECTION:NOTES:BEGIN -->
The [first map](https://github.com/ArborealML/Inference-Router/pull/143) landed. The [navigation revision](https://github.com/ArborealML/Inference-Router/pull/147) reduced the core library from 69 to 50 components and disconnected library nodes from 45 to nine. All 215 source references and seven flow definitions survived. Two rescans were byte-stable. The deployed public-facing viewer was opened at the selected model-switch flow in a clean browser; alternate flow controls were visible. Independent review found two wording issues, corrected before publication. The navigation revision merged and the deployed viewer served all seven flows.
<!-- SECTION:NOTES:END -->
