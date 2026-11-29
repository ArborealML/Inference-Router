---
type: C4 Component
title: Per-host operation owner
status: stable
groma:
  id: commissionedmanagerleaf
  parent: air-server
  code:
    - scanner: csharp
      file: src/Arboreal.InferenceRouter.Server/CommissionedManagerLeaf.Tuning.cs
      symbol: CommissionedManagerLeaf
    - scanner: csharp
      file: src/Arboreal.InferenceRouter.Server/CommissionedManagerLeaf.cs
  group: Host manager execution
description: Owns physical admission and dispatch for the commissioned host.
---

Checks exact offers against the approved recipe and anchored broker. It controls the first backend write and settles physical use against the verified transport terminal result. Physical use stays counted until conclusive host evidence settles it. The original pending ticket remains with the router writer.

## Relationships

| Source | Target | Description | Technology |
| --- | --- | --- | --- |
| [src/Arboreal.InferenceRouter.Server/CommissionedManagerLeaf.cs](../../../../../../src/Arboreal.InferenceRouter.Server/CommissionedManagerLeaf.cs) | [src/Arboreal.InferenceRouter/Engines/Lifecycle/ServingBrokerLedger.cs](../../../../../../src/Arboreal.InferenceRouter/Engines/Lifecycle/ServingBrokerLedger.cs) | Anchors operation dispositions | Broker ledger API |
| [src/Arboreal.InferenceRouter.Server/CommissionedManagerLeaf.cs](../../../../../../src/Arboreal.InferenceRouter.Server/CommissionedManagerLeaf.cs) | [src/Arboreal.InferenceRouter/Engines/Lifecycle/VerifiedInstanceTransport.cs](../../../../../../src/Arboreal.InferenceRouter/Engines/Lifecycle/VerifiedInstanceTransport.cs) | Uses certified upstream | Instance-bound checkout |
| [src/Arboreal.InferenceRouter.Server/CommissionedManagerLeaf.cs](../../../../../../src/Arboreal.InferenceRouter.Server/CommissionedManagerLeaf.cs) | [src/Arboreal.InferenceRouter/Scheduling/VerifiedDispatchEnvelope.cs](../../../../../../src/Arboreal.InferenceRouter/Scheduling/VerifiedDispatchEnvelope.cs) | Freezes exact dispatch bytes | Instance-bound dispatch envelope |
