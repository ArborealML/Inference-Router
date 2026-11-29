---
type: C4 Component
title: Per-host manager API
status: stable
groma:
  id: managertransportserver
  parent: air-server
  code:
    - scanner: csharp
      file: src/Arboreal.InferenceRouter.Server/ManagerTransportServer.cs
    - scanner: csharp
      file: src/Arboreal.InferenceRouter.Server/ManagerProofAuthentication.cs
      symbol: ManagerProofAuthentication
    - scanner: csharp
      file: src/Arboreal.InferenceRouter.Server/ManagerWriterGate.cs
      symbol: ManagerWriterGate
  group: Commissioned host manager
description: Exposes the authenticated manager protocol for one enrolled domain.
---

Accepts requests from the pinned router for inventory, activation, dispatch, reconciliation and signaling. When enrolled it also accepts Tune operations on that peer channel. A recovery-only leaf can report anchored dispositions while it withholds new operations.

## Relationships

| Source | Target | Description | Technology |
| --- | --- | --- | --- |
| [src/Arboreal.InferenceRouter.Server/ManagerTransportServer.cs](../../../../../../src/Arboreal.InferenceRouter.Server/ManagerTransportServer.cs) | [src/Arboreal.InferenceRouter.Server/CommissionedManagerLeaf.cs](../../../../../../src/Arboreal.InferenceRouter.Server/CommissionedManagerLeaf.cs) | Passes authenticated operations | Manager operation interface |
