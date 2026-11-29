---
type: C4 Component
title: Remote manager placement
status: stable
groma:
  id: inprocesshostmanager-remote
  parent: arboreal-inferencerouter
  code:
    - scanner: csharp
      file: src/Arboreal.InferenceRouter/Scheduling/InProcessHostManager.Remote.cs
      symbol: InProcessHostManager
    - scanner: csharp
      file: src/Arboreal.InferenceRouter/Scheduling/RemoteHostEnrollment.cs
  group: Queue and placement
description: Builds route bindings from approved recipes and authenticated manager inventory.
---

The scheduling owner delegates effects to the assigned manager. When the selected recipe needs activation, ready is followed by a fresh route observation and eligibility check. An eligible resident receives its own exact dispatch offer.

## Relationships

| Source | Target | Description | Technology |
| --- | --- | --- | --- |
| [src/Arboreal.InferenceRouter/Scheduling/InProcessHostManager.Remote.cs](../../../../../../src/Arboreal.InferenceRouter/Scheduling/InProcessHostManager.Remote.cs) | [src/Arboreal.InferenceRouter.Server/AuthenticatedRemoteHostClient.cs](../../../../../../src/Arboreal.InferenceRouter.Server/AuthenticatedRemoteHostClient.cs) | Uses assigned manager client | Remote host client interface |
