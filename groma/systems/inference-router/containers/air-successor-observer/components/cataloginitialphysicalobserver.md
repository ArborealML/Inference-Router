---
type: C4 Component
title: First-resident physical observer
status: stable
groma:
  id: cataloginitialphysicalobserver
  parent: air-successor-observer
  code:
    - scanner: csharp
      file: src/Arboreal.InferenceRouter.SuccessorObserver/CatalogInitialPhysicalObserver.cs
      symbol: CatalogInitialPhysicalObserver
    - scanner: csharp
      file: src/Arboreal.InferenceRouter.SuccessorObserver/CommissionedPartitionKernelGuard.cs
description: Checks independent vacancy, approved devices and installed exclusion.
---

Corroborates the physical boundary before a first-resident launch can claim an empty domain.

The physical check includes the approved Linux kernel and process boundary for the held partition.
