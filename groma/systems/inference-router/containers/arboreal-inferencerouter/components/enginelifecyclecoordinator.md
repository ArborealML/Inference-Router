---
type: C4 Component
title: EngineLifecycleCoordinator
status: stable
groma:
  id: enginelifecyclecoordinator
  parent: arboreal-inferencerouter
  code:
    - scanner: csharp
      file: src/Arboreal.InferenceRouter/Engines/Lifecycle/EngineLifecycleCoordinator.cs
      symbol: EngineLifecycleCoordinator
    - scanner: csharp
      file: src/Arboreal.InferenceRouter/Engines/Lifecycle/IEngineLifecycleProvider.cs
    - scanner: csharp
      file: src/Arboreal.InferenceRouter/Engines/Lifecycle/ReadinessDeadline.cs
  group: Backend interfaces and lifecycle
description: Runs one lifecycle transaction in the order that makes it safe.
---

Proves ownership, preflights, stops only what the ownership proof claims, then launches the exact target; one transaction per engine at a time, and a failed ownership query refuses the whole switch rather than reading as "nothing is running". It keeps a short journal so an operator can see why a switch was refused.

The coordinator owns the switch sequence across Docker and delegated backends. The provider seam reports owned units, authorizes a plan, stops the exact units and starts the exact target. The same startup deadline bounds readiness probes and handoff.
