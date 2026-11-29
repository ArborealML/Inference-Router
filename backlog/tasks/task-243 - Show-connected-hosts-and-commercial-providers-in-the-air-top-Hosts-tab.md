---
id: TASK-243
title: Show connected hosts and commercial providers in the air top Hosts tab
status: To Do
assignee:
  - '@gpt-6.2-astra'
created_date: '2026-11-29T03:34:00Z'
labels: []
milestone: m-15
dependencies: []
ordinal: 242000
---

## Description

<!-- SECTION:DESCRIPTION:BEGIN -->
Add a Hosts tab to air top so an operator can see which machines and commercial providers are connected to the router and what each can serve.
<!-- SECTION:DESCRIPTION:END -->

## Acceptance Criteria
<!-- AC:BEGIN -->
- [ ] #1 The Hosts tab lists each connected local or remote machine once, groups its engines beneath it, and also lists connected commercial inference providers by their configured names.
- [ ] #2 Each row identifies its kind and observed connection state. Selecting a row shows its engines or models, current work, and capacity when AIR has that information; unavailable observations are labeled unknown.
- [ ] #3 A mixed fleet with two machines and a commercial provider is visible together. When one disconnects, its status updates without moving the selected row or hiding healthy peers.
<!-- AC:END -->

## Implementation Plan

<!-- SECTION:PLAN:BEGIN -->
Use the existing air top tab and table controls. Populate a host and provider inventory from the authorized router status surface, adding only missing fields needed for this view. Exercise a mixed fleet and a disconnect with synthetic status updates.
<!-- SECTION:PLAN:END -->
