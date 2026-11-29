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
  group: Serving authority
description: Binds checkout and readiness to approved host, listener and process evidence.
---

Uses the current broker and route cutoff when attaching the generation and issuing a use.
