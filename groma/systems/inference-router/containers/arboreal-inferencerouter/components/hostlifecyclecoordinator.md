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
  group: Managed dispatch
description: Orders host claims, drain, stop, vacancy, launch and route publication.
---

Reconciles pending operations before a new reservation. The current issuer checks the exact launched generation before the controller reopens admission.
