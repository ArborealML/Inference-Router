---
type: C4 Component
title: Commissioned lifecycle coordinator
status: stable
groma:
  id: hostlifecyclecoordinator
  parent: arboreal-inferencerouter
  code:
    - scanner: csharp
      file: src/Arboreal.InferenceRouter/Engines/Lifecycle/HostLifecycleCoordinator.cs
    - scanner: csharp
      file: src/Arboreal.InferenceRouter/Engines/Lifecycle/HostLifecycleCoordinator.InitialLaunch.cs
    - scanner: csharp
      file: src/Arboreal.InferenceRouter/Engines/Lifecycle/HostClosedRouteStaging.cs
    - scanner: csharp
      file: src/Arboreal.InferenceRouter/Engines/Lifecycle/HostEffectCheckpointState.cs
    - scanner: csharp
      file: src/Arboreal.InferenceRouter/Engines/Lifecycle/HostEffectCheckpoint.cs
  group: Host execution and recovery
description: Orders host claims, drain, stop, vacancy, launch and route publication.
---

Reconciles pending operations before a new reservation. The current issuer checks the exact launched generation before the controller reopens admission.

Durable effect checkpoints record the exact approved stop and launch before either can advance.

## Relationships

| Source | Target | Description | Technology |
| --- | --- | --- | --- |
| [src/Arboreal.InferenceRouter/Engines/Lifecycle/HostLifecycleCoordinator.cs](../../../../../../src/Arboreal.InferenceRouter/Engines/Lifecycle/HostLifecycleCoordinator.cs) | [src/Arboreal.InferenceRouter/Engines/Lifecycle/HostReservation.Enrolled.cs](../../../../../../src/Arboreal.InferenceRouter/Engines/Lifecycle/HostReservation.Enrolled.cs) | Locks the enrolled domain | Scoped file reservation |
