---
type: C4 Component
title: Standalone router writer
status: stable
groma:
  id: remoterouterprogram
  parent: air-server
  code:
    - scanner: csharp
      file: src/Arboreal.InferenceRouter.Server/RemoteRouterProgram.cs
  group: Router API and writer
description: Runs the public router with approved remote manager placements.
---

Holds a single writer fence, owns the original ticket index and scheduler, and enrolls managers with exact recipe bindings. Protected ingress and recovery can compose this same writer.

## Relationships

| Source | Target | Description | Technology |
| --- | --- | --- | --- |
| [src/Arboreal.InferenceRouter.Server/RemoteRouterProgram.cs](../../../../../../src/Arboreal.InferenceRouter.Server/RemoteRouterProgram.cs) | [src/Arboreal.InferenceRouter.Server/AuthenticatedRemoteHostClient.cs](../../../../../../src/Arboreal.InferenceRouter.Server/AuthenticatedRemoteHostClient.cs) | Enrolls approved managers | In-process composition |
