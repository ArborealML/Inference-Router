---
type: C4 Component
title: Held-partition and physical observation
status: stable
groma:
  id: commissionedphysicalsuccessorobserver
  parent: arboreal-inferencerouter
  code:
    - scanner: csharp
      file: src/Arboreal.InferenceRouter/Engines/Lifecycle/CommissionedPhysicalSuccessorObserver.cs
    - scanner: csharp
      file: src/Arboreal.InferenceRouter/Engines/Lifecycle/CommissionedHeldPartitionProducer.cs
    - scanner: csharp
      file: src/Arboreal.InferenceRouter/Engines/Lifecycle/CommissionedSuccessorObserver.cs
    - scanner: csharp
      file: src/Arboreal.InferenceRouter/Engines/Lifecycle/SuccessorObservationExchange.cs
    - scanner: csharp
      file: src/Arboreal.InferenceRouter/Engines/Lifecycle/SuccessorPhysicalWitnessExchange.cs
  group: Commissioning and evidence
description: Reads current exclusion and physical occupancy for the approved domain.
---

The observation exchange carries scoped evidence from commissioned endpoints.
