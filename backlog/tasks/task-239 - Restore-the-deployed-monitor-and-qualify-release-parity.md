---
id: TASK-239
title: Restore the deployed monitor and qualify release parity
status: Waiting
assignee:
  - '@gpt-6.2-astra'
created_date: '2026-11-29T03:00:00Z'
updated_date: '2026-11-29T04:47:00Z'
labels: []
milestone: m-15
dependencies: []
priority: high
ordinal: 238000
---

## Description

<!-- SECTION:DESCRIPTION:BEGIN -->
The shared-model discovery and placement correction in TASK-245 wakes the remaining catalog qualification. The tabbed monitor, service and routing sources are integrated and deployed together.
<!-- SECTION:DESCRIPTION:END -->

## Acceptance Criteria
<!-- AC:BEGIN -->
- [x] #1 Engines, Queues, Events and Threads are stable navigable tables. The current thread streams and the engine inspector shows associated title, terminal session and request metadata.
- [ ] #2 Cold catalog rows, observed switch progress, health publication, compatible resident preference and installed output budgets preserve the earlier contract alongside scoped and hosted routing.
- [ ] #3 Source for each recovered behavior lands on main. A single identified native build passes terminal, administrative endpoint, service and hosted routing checks. Scoped administration prevents cross-group preview disclosure.
<!-- AC:END -->

## Implementation Plan

<!-- SECTION:PLAN:BEGIN -->
Compare the exact previous and new deployment commits. Forward-port each missing behavior onto the current public code and qualify the combined native release with an interactive terminal and synthetic chat traffic before installation.
<!-- SECTION:PLAN:END -->

## Implementation Notes

<!-- SECTION:NOTES:BEGIN -->
The [restored monitor](https://github.com/ArborealML/Inference-Router/pull/158) and [session accounting release](https://github.com/ArborealML/Inference-Router/pull/161) are installed. Before and after the idle cutover, all 14 configured engine catalogs and known context capacities matched. The installed binary passed four-tab navigation, held stream inspection, title and terminal metadata, background serving, graceful and forced stopping, authenticated reload and private cache headers. A two-provider fixture compared five placements on the old and new releases. Both refused the larger shared-name request before dispatch, while exact private and provider-specific requests reached the correct models. TASK-245 carries the open shared-name correction.
<!-- SECTION:NOTES:END -->
