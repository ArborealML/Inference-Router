---
id: TASK-236
title: Refresh the architecture map for the router, host manager, Pi and Tune
status: In Progress
assignee:
  - '@gpt-6.2-sol-config'
created_date: '2026-11-29T01:18:00Z'
updated_date: '2026-11-29T01:26:00Z'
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
- [ ] #1 The map traces ingress, independent admission, host execution and recovery to current checked-in code.
- [ ] #2 Pi context and sensitivity and the hardware tuning path identify their implemented limits and sources.
- [ ] #3 A repeat scan and map validation identify broken links, uncurated generated elements and changes still needing review.
<!-- AC:END -->

## Implementation Plan

<!-- SECTION:PLAN:BEGIN -->
Curate the map through its CLI. Check source ownership and links, compare the protected request flow and host retirement boundary with production, then export and rescan.
<!-- SECTION:PLAN:END -->

## Implementation Notes

<!-- SECTION:NOTES:BEGIN -->
The [map](https://github.com/ArborealML/Inference-Router/pull/143) rendered seven flows and retained all prior source references. Independent review found three distinctions to clarify: ticket acknowledgment on inference, physical retirement after HTTP cleanup, and activation only on cold dispatch.
<!-- SECTION:NOTES:END -->
