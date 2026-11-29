---
type: C4 Component
title: Broker checkout issuer
status: stable
groma:
  id: servingbrokerissuer
  parent: arboreal-inferencerouter
  code:
    - scanner: csharp
      file: src/Arboreal.InferenceRouter/Engines/Lifecycle/ServingBrokerIssuer.cs
  group: Host execution and recovery
description: Issues and retires broker-tracked uses for the current serving generation.
---

## Relationships

| Source | Target | Description | Technology |
| --- | --- | --- | --- |
| [src/Arboreal.InferenceRouter/Engines/Lifecycle/ServingBrokerIssuer.cs](../../../../../../src/Arboreal.InferenceRouter/Engines/Lifecycle/ServingBrokerIssuer.cs) | [src/Arboreal.InferenceRouter/Engines/Lifecycle/ServingBrokerLedger.cs](../../../../../../src/Arboreal.InferenceRouter/Engines/Lifecycle/ServingBrokerLedger.cs) | Admits and retires uses | Broker ledger API |
