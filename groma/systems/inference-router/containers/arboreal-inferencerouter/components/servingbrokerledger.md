---
type: C4 Component
title: Serving broker ledger
status: stable
groma:
  id: servingbrokerledger
  parent: arboreal-inferencerouter
  code:
    - scanner: csharp
      file: src/Arboreal.InferenceRouter/Engines/Lifecycle/ServingBrokerLedger.ManagerOperations.cs
    - scanner: csharp
      file: src/Arboreal.InferenceRouter/Engines/Lifecycle/ServingBrokerLedger.Tuning.cs
      symbol: ServingBrokerLedger
    - scanner: csharp
      file: src/Arboreal.InferenceRouter/Engines/Lifecycle/ServingBrokerLedger.cs
      symbol: ServingBrokerLedger
    - scanner: csharp
      file: src/Arboreal.InferenceRouter/Engines/Lifecycle/ServingBrokerRecords.cs
    - scanner: csharp
      file: src/Arboreal.InferenceRouter/Engines/Lifecycle/ServingBrokerReadiness.cs
  group: Host execution and recovery
description: Anchors ready generations, accepted operations and outstanding physical uses.
---

Tracks exact dispositions and retirement, serving admission cutoffs and the bounded replay window. Unknown operations retain their original liability.
