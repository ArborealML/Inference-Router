---
type: C4 Component
title: Commission intake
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
  group: Commissioning
description: Verifies scoped commissioning evidence within a bounded read.
---
