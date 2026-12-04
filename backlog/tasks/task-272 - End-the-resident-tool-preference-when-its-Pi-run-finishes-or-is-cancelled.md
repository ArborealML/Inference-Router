---
id: TASK-272
title: End the resident tool preference when its Pi run finishes or is cancelled
status: In Progress
assignee:
  - '@gpt-6.2-sol-scheduling'
created_date: '2026-12-04T02:45:00Z'
updated_date: '2026-12-04T02:51:00Z'
labels: []
milestone: m-5
dependencies: []
priority: high
ordinal: 271000
---

## Description

<!-- SECTION:DESCRIPTION:BEGIN -->
A finished agent run releases its scheduling preference on the same wake while the physical ticket keeps its normal lifecycle.
<!-- SECTION:DESCRIPTION:END -->

## Acceptance Criteria
<!-- AC:BEGIN -->
- [ ] #1 Retries and tool returns retain the run ID while fresh prompts and child runs are isolated.
- [ ] #2 Cancellation during a held tool and normal settlement clear only the matching run before the next scheduling tick.
- [ ] #3 Duplicate, stale, unauthorized and cleanup-racing end signals preserve correct ownership. Clients without a run ID retain existing behavior.
<!-- AC:END -->

## Implementation Plan

<!-- SECTION:PLAN:BEGIN -->
Pin the optional wire contract and actual Pi abort boundary. Bind the signal to the originating run, invalidate under the admission gate and wake. Test with frozen time and real Pi RPC. Review and qualify before integration.
<!-- SECTION:PLAN:END -->

## Implementation Notes

<!-- SECTION:NOTES:BEGIN -->
Independent design review found an end-before-bind race. Register a bounded opaque handle before first dispatch. Ending a handle clears a matching offer and prevents a later cleanup or stale request from restoring it. Retain thread, transcript and lineage checks.
<!-- SECTION:NOTES:END -->
