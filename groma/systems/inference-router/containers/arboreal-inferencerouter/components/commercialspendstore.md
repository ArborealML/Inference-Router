---
type: C4 Component
title: Commercial admission ledger
status: stable
groma:
  id: commercialspendstore
  parent: arboreal-inferencerouter
  code:
    - scanner: csharp
      file: src/Arboreal.InferenceRouter/Commercial/CommercialSpendStore.cs
    - scanner: csharp
      file: src/Arboreal.InferenceRouter/Commercial/CommercialSpendStore.Subscription.cs
      symbol: CommercialSpendStore
    - scanner: csharp
      file: src/Arboreal.InferenceRouter/Commercial/CommercialSpendEnrollment.cs
    - scanner: csharp
      file: src/Arboreal.InferenceRouter/Commercial/CommercialSubscription.cs
  group: Metered provider admission
description: Records durable maximum liability and subscription capacity commitments.
---
