---
id: TASK-239
title: Restore the deployed monitor and qualify release parity
status: Testing
assignee:
  - '@gpt-6.2-astra'
created_date: '2026-11-29T03:00:00Z'
labels: []
milestone: m-15
dependencies: []
priority: high
ordinal: 238000
---

## Description

<!-- SECTION:DESCRIPTION:BEGIN -->
An installed update replaced independently deployed monitor and routing features with earlier behavior. Recover the prior observable contract on the integration branch and verify the installed executable and server together.
<!-- SECTION:DESCRIPTION:END -->

## Acceptance Criteria
<!-- AC:BEGIN -->
- [ ] #1 Engines, Queues, Events and Threads are stable navigable tables. The current thread streams and the engine inspector shows associated title, terminal session and request metadata.
- [ ] #2 Cold catalog rows, observed switch progress, health publication, compatible resident preference and installed output budgets preserve the earlier contract alongside scoped and hosted routing.
- [ ] #3 Source for each recovered behavior lands on main. A single identified native build passes terminal, administrative endpoint, service and hosted routing checks. Scoped administration prevents cross-group preview disclosure.
<!-- AC:END -->

## Implementation Plan

<!-- SECTION:PLAN:BEGIN -->
Compare the exact previous and new deployment commits. Forward-port each missing behavior onto the current public code and qualify the combined native release with an interactive terminal and synthetic chat traffic before installation.
<!-- SECTION:PLAN:END -->

## Implementation Notes

<!-- SECTION:NOTES:BEGIN -->
The [combined source](https://github.com/ArborealML/Inference-Router/pull/158) restores the four-tab monitor and the routing features lost from the installed binary. A native monitor build passed actual tab navigation and a held synthetic reply with one upstream POST. The installed executable and running service matched after an idle restart; the preview endpoint and engine request records returned successfully. The combined source passed 171 selected tests. Final qualification includes original preferred-profile visibility before installation of the public build.
<!-- SECTION:NOTES:END -->
