---
id: TASK-243
title: Show connected hosts and commercial providers in the air top Hosts tab
status: Waiting
assignee:
  - '@gpt-6.2-astra'
created_date: '2026-11-29T03:34:00Z'
updated_date: '2026-11-29T15:26:00Z'
labels: []
milestone: m-15
dependencies:
  - TASK-247
priority: high
ordinal: 242000
---

## Description

<!-- SECTION:DESCRIPTION:BEGIN -->
The live Threads inspector handoff in TASK-247 wakes the next monitor assignment. The Hosts tab should show connected machines and commercial providers, their engines and observed work.
<!-- SECTION:DESCRIPTION:END -->

## Acceptance Criteria
<!-- AC:BEGIN -->
- [ ] #1 The Hosts tab lists each connected local or remote machine once, groups its engines beneath it, and also lists connected commercial inference providers by their configured names.
- [ ] #2 Each row identifies its kind and observed connection state. Selecting a row shows its engines or models, current work, and capacity when AIR has that information; unavailable observations are labeled unknown.
- [ ] #3 A mixed fleet with two machines and a commercial provider is visible together. When one disconnects, its status updates without moving the selected row or hiding healthy peers.
<!-- AC:END -->

## Implementation Plan

<!-- SECTION:PLAN:BEGIN -->
Add Hosts as a fifth selectable table using the existing status poll. Return a stable machine or provider ID and kind from the router. Use enrolled identity where available. Support explicit inventory labels for ordinary remote engines behind tunnels. Keep unclassified engines visible with unknown identity. Separate observed reachability from model readiness. Preserve scoped visibility and per-engine capacity. Exercise two machines, one commercial provider, a disconnect and selection stability. Run the released client in a disposable terminal.
<!-- SECTION:PLAN:END -->

## Implementation Notes

<!-- SECTION:NOTES:BEGIN -->
Pulled forward as the next monitor feature. Ordinary status exposes engine health and capacity but no physical host ID. The deployment includes remote engines reached over loopback and an ordinary commercial endpoint. The client cannot group them correctly from addresses. Deployment of the separate host manager and protected commercial routing can proceed independently.

The mixed-fleet plan has been submitted for independent review. The live thread handoff frees the monitor implementation slot.
<!-- SECTION:NOTES:END -->
