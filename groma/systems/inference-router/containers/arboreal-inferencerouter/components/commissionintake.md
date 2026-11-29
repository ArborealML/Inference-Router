---
type: C4 Component
title: Commissioning catalog and pair intake
status: stable
groma:
  id: commissionintake
  parent: arboreal-inferencerouter
  code:
    - scanner: csharp
      file: src/Arboreal.InferenceRouter/Engines/Lifecycle/CommissionIntake.cs
    - scanner: csharp
      file: src/Arboreal.InferenceRouter/Engines/Lifecycle/CommissionCodec.cs
    - scanner: csharp
      file: src/Arboreal.InferenceRouter/Engines/Lifecycle/CommissionReadBudget.cs
    - scanner: csharp
      file: src/Arboreal.InferenceRouter/Engines/Lifecycle/CommissioningHeadV1Reader.cs
      symbol: CommissioningHeadV1Reader
    - scanner: csharp
      file: src/Arboreal.InferenceRouter/Engines/Lifecycle/CommissionObserverEndpoint.cs
      symbol: CommissionObserverEndpoint
    - scanner: csharp
      file: src/Arboreal.InferenceRouter/Engines/Lifecycle/CatalogAuthorityStore.cs
      symbol: CatalogAuthorityStore
    - scanner: csharp
      file: src/Arboreal.InferenceRouter/Engines/Lifecycle/CatalogAuthorityV2.cs
    - scanner: csharp
      file: src/Arboreal.InferenceRouter/Engines/Lifecycle/CatalogAuthorityExchange.cs
  group: Commissioning and evidence
description: Verifies scoped commissioning evidence within a bounded read.
---

The catalog exchange reads authenticated approved bytes and corroborates the installed head.
