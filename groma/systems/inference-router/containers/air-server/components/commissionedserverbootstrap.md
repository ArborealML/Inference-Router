---
type: C4 Component
title: Commissioned serving startup
status: stable
groma:
  id: commissionedserverbootstrap
  parent: air-server
  code:
    - scanner: csharp
      file: src/Arboreal.InferenceRouter.Server/CommissionedServerBootstrap.cs
    - scanner: csharp
      file: src/Arboreal.InferenceRouter.Server/ServerApp.Commissioned.cs
    - scanner: csharp
      file: src/Arboreal.InferenceRouter.Server/ProtectedServingFiles.cs
      symbol: ProtectedServingFiles
  group: Commissioned host manager
description: Checks protected startup evidence and selects combined or manager-only serving.
---

Reads protected enrollment, opens the host reservation and corroborates the catalog, physical partition, operation head and serving broker. The Manager setting exposes the manager leaf. Without it, the router is composed with the local physical owner.

## Relationships

| Source | Target | Description | Technology |
| --- | --- | --- | --- |
| [src/Arboreal.InferenceRouter.Server/CommissionedServerBootstrap.cs](../../../../../../src/Arboreal.InferenceRouter.Server/CommissionedServerBootstrap.cs) | [src/Arboreal.InferenceRouter.Server/ManagerTransportServer.cs](../../../../../../src/Arboreal.InferenceRouter.Server/ManagerTransportServer.cs) | Starts the manager leaf | In-process composition |
