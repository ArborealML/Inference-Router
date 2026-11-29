---
type: C4 Component
title: Commissioned serving issuer
status: stable
groma:
  id: commissionedservingissuer
  parent: arboreal-inferencerouter
  code:
    - scanner: csharp
      file: src/Arboreal.InferenceRouter/Engines/Lifecycle/CommissionedServingIssuer.cs
    - scanner: csharp
      file: src/Arboreal.InferenceRouter/Engines/Lifecycle/CommissionedServingAuthority.cs
    - scanner: csharp
      file: src/Arboreal.InferenceRouter/Engines/Lifecycle/CommissionedServingPins.cs
    - scanner: csharp
      file: src/Arboreal.InferenceRouter/Engines/Lifecycle/CommissionedServingProbeValidation.cs
      symbol: CommissionedServingProbeValidation
    - scanner: csharp
      file: src/Arboreal.InferenceRouter/Engines/Lifecycle/CommissionedServingStartupPort.cs
      symbol: CommissionedServingStartupPort
    - scanner: csharp
      file: src/Arboreal.InferenceRouter/Engines/Lifecycle/CommissionedBrokerBootstrap.cs
  group: Host execution and recovery
description: Binds checkout and readiness to approved host, listener and process evidence.
---

Uses the current broker and route cutoff when attaching the generation and issuing a use.

Startup corroborates the initial serving generation before opening commissioned admission.

## Relationships

| Source | Target | Description | Technology |
| --- | --- | --- | --- |
| [src/Arboreal.InferenceRouter/Engines/Lifecycle/CommissionedServingIssuer.cs](../../../../../../src/Arboreal.InferenceRouter/Engines/Lifecycle/CommissionedServingIssuer.cs) | [src/Arboreal.InferenceRouter/Engines/Lifecycle/ServingBrokerIssuer.cs](../../../../../../src/Arboreal.InferenceRouter/Engines/Lifecycle/ServingBrokerIssuer.cs) | Issues certified backend checkout | In-process checkout interface |
