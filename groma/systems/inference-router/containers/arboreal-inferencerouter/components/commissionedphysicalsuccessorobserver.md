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
  group: Commissioning
description: Reads current exclusion and physical occupancy for the approved domain.
---
