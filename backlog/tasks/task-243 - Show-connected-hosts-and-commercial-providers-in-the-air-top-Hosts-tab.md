---
id: TASK-243
title: Show connected hosts and commercial providers in the air top Hosts tab
status: In Progress
assignee:
  - '@gpt-6.2-sol-lifecycle'
created_date: '2026-11-29T03:34:00Z'
updated_date: '2026-11-29T15:41:00Z'
labels: []
milestone: m-15
dependencies:
  - TASK-247
modified_files:
  - README.md
  - SPEC.md
  - src/Arboreal.InferenceRouter.Cli/AirTop.cs
  - src/Arboreal.InferenceRouter.Cli/TopScreen.cs
  - src/Arboreal.InferenceRouter.Server/CommissionedNativeProgram.cs
  - src/Arboreal.InferenceRouter.Server/RemoteRouterProgram.cs
  - src/Arboreal.InferenceRouter/Config/ConfigDto.cs
  - src/Arboreal.InferenceRouter/Config/ReloadConfiguration.cs
  - src/Arboreal.InferenceRouter/Config/RouterConfig.cs
  - src/Arboreal.InferenceRouter/Config/RouterConfigLoader.cs
  - src/Arboreal.InferenceRouter/Monitoring/RouterMonitor.cs
  - src/Arboreal.InferenceRouter/RouterCore.cs
  - src/Arboreal.InferenceRouter/Scheduling/InProcessHostManager.Remote.cs
  - src/Arboreal.InferenceRouter/Scheduling/InProcessHostManager.cs
  - src/Arboreal.InferenceRouter/Scheduling/RemoteHostEnrollment.cs
  - tests/Arboreal.InferenceRouter.Tests/DirectChatTransportTests.cs
  - tests/Arboreal.InferenceRouter.Tests/OwnedPrivatePolicyTests.Streams.cs
  - tests/Arboreal.InferenceRouter.Tests/RemoteHostAdmissionTests.cs
  - tools/air-top/check-navigation.py
  - samples/router.hosts-inventory.toml
  - src/Arboreal.InferenceRouter.Cli/AirTop.Hosts.cs
  - src/Arboreal.InferenceRouter/RouterCore.HostInventory.cs
  - tests/Arboreal.InferenceRouter.Tests/HostInventoryTests.cs
priority: high
ordinal: 242000
---

## Description

<!-- SECTION:DESCRIPTION:BEGIN -->
Implement the Hosts tab for an administrator checking which machines and commercial providers are available, which engines they serve, and their current work.
<!-- SECTION:DESCRIPTION:END -->

## Acceptance Criteria
<!-- AC:BEGIN -->
- [ ] #1 The Hosts tab lists each connected local or remote machine once, groups its engines beneath it, and also lists connected commercial inference providers by their configured names.
- [ ] #2 Each row identifies its kind and observed connection state. Selecting a row shows its engines or models, current work, and capacity when AIR has that information; unavailable observations are labeled unknown.
- [ ] #3 A mixed fleet with two machines and a commercial provider is visible together. When one disconnects, its status updates without moving the selected row or hiding healthy peers.
<!-- AC:END -->

## Implementation Plan

<!-- SECTION:PLAN:BEGIN -->
Add optional machine and provider inventory to the existing unscoped status poll. Derive stable identity from verified execution-domain enrollment or direct provider declaration. Add an explicit display-only configuration hint for otherwise unassigned engines. Keep provenance distinct and avoid endpoint inference. Retain configured rows through observation loss, report engine availability separately from manager reachability, and render the selected host and its engines in a fifth tab. Preserve the protected status shape and clear stale details on scope loss. Verify two machines, a commercial provider, ambiguous identities, selection across refresh and a disposable native terminal.
<!-- SECTION:PLAN:END -->

## Implementation Notes

<!-- SECTION:NOTES:BEGIN -->
Independent plan review established the unscoped visibility boundary, separately namespaced hints, stable selection, and the distinction between reachability and engine health. Reuse the current status snapshots and navigation. The completed Threads native qualification released its implementation slot.
<!-- SECTION:NOTES:END -->
