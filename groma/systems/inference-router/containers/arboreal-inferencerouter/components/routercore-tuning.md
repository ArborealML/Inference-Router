---
type: C4 Component
title: Router tuning fence
status: stable
groma:
  id: routercore-tuning
  parent: arboreal-inferencerouter
  code:
    - scanner: csharp
      file: src/Arboreal.InferenceRouter/RouterCore.Tuning.cs
      symbol: RouterCore
    - scanner: csharp
      file: src/Arboreal.InferenceRouter/Engines/Lifecycle/TuningBrokerProtocol.cs
    - scanner: csharp
      file: src/Arboreal.InferenceRouter/Engines/Lifecycle/TuningEvidenceFacts.cs
  group: Operator and Tune
description: Excludes ordinary dispatch while a protected Tune operation holds its domain.
---

The tuning protocol binds acquisition, counting, generation, settlement and release to the enrolled recipe.
