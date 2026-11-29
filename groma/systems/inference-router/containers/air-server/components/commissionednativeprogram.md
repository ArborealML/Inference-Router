---
type: C4 Component
title: Commissioned resident control
status: stable
groma:
  id: commissionednativeprogram
  parent: air-server
  code:
    - scanner: csharp
      file: src/Arboreal.InferenceRouter.Server/CommissionedNativeProgram.cs
    - scanner: csharp
      file: src/Arboreal.InferenceRouter.Server/CommissionedNativeProgram.Manager.cs
      symbol: CommissionedNativeProgram
    - scanner: csharp
      file: src/Arboreal.InferenceRouter.Server/CommissionedDirectStage.cs
      symbol: CommissionedDirectStage
    - scanner: csharp
      file: src/Arboreal.InferenceRouter.Server/CommissionedServerBootstrap.cs
    - scanner: csharp
      file: src/Arboreal.InferenceRouter.Server/ProtectedServingFiles.cs
      symbol: ProtectedServingFiles
    - scanner: csharp
      file: src/Arboreal.InferenceRouter.Server/ServerApp.Commissioned.cs
  group: Host manager execution
description: Attaches the proven serving generation and stages exact replacements.
---

Coordinates the broker, serving evidence and native lifecycle at startup and during successor activation. It can hand a manager leaf the current resident and checked-out connection.

Protected startup opens the host reservation and corroborates catalog, physical partition, operation head and serving broker. Manager mode exposes the per-host leaf. Combined mode composes the writer with the local physical owner.

## Relationships

| Source | Target | Description | Technology |
| --- | --- | --- | --- |
| [src/Arboreal.InferenceRouter.Server/CommissionedServerBootstrap.cs](../../../../../../src/Arboreal.InferenceRouter.Server/CommissionedServerBootstrap.cs) | [src/Arboreal.InferenceRouter.Server/ManagerTransportServer.cs](../../../../../../src/Arboreal.InferenceRouter.Server/ManagerTransportServer.cs) | Starts the manager leaf | In-process composition |
| [src/Arboreal.InferenceRouter.Server/CommissionedNativeProgram.cs](../../../../../../src/Arboreal.InferenceRouter.Server/CommissionedNativeProgram.cs) | [src/Arboreal.InferenceRouter/Scheduling/InProcessHostManager.cs](../../../../../../src/Arboreal.InferenceRouter/Scheduling/InProcessHostManager.cs) | Composes enrolled host ownership | In-process composition |
| [src/Arboreal.InferenceRouter.Server/CommissionedNativeProgram.cs](../../../../../../src/Arboreal.InferenceRouter.Server/CommissionedNativeProgram.cs) | [src/Arboreal.InferenceRouter/Engines/Lifecycle/HostLifecycleCoordinator.cs](../../../../../../src/Arboreal.InferenceRouter/Engines/Lifecycle/HostLifecycleCoordinator.cs) | Binds physical lifecycle control | In-process composition |
| [src/Arboreal.InferenceRouter.Server/CommissionedNativeProgram.cs](../../../../../../src/Arboreal.InferenceRouter.Server/CommissionedNativeProgram.cs) | [src/Arboreal.InferenceRouter/Engines/Lifecycle/CommissionedBrokerBootstrap.cs](../../../../../../src/Arboreal.InferenceRouter/Engines/Lifecycle/CommissionedBrokerBootstrap.cs) | Corroborates startup checkout | In-process startup |
