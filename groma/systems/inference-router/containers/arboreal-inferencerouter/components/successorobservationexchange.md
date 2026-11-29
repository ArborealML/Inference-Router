---
type: C4 Component
title: Successor evidence exchange
status: stable
groma:
  id: successorobservationexchange
  parent: arboreal-inferencerouter
  code:
    - scanner: csharp
      file: src/Arboreal.InferenceRouter/Engines/Lifecycle/SuccessorObservationExchange.cs
    - scanner: csharp
      file: src/Arboreal.InferenceRouter/Engines/Lifecycle/CommissionedSuccessorObserver.cs
    - scanner: csharp
      file: src/Arboreal.InferenceRouter/Engines/Lifecycle/SuccessorPhysicalWitnessExchange.cs
  group: Commissioning
description: Transports scoped evidence from commissioned observation endpoints.
---
