---
type: C4 Component
title: Router HTTP API
status: stable
groma:
  id: serverapp
  parent: air-server
  code:
    - scanner: csharp
      file: src/Arboreal.InferenceRouter.Server/ServerApp.cs
      symbol: ServerApp
    - scanner: csharp
      file: src/Arboreal.InferenceRouter.Server/AdminSwitchOperations.cs
    - scanner: csharp
      file: src/Arboreal.InferenceRouter.Server/ServerApp.DefaultStreamOutput.cs
    - scanner: csharp
      file: src/Arboreal.InferenceRouter.Server/ServerApp.Reload.cs
    - scanner: csharp
      file: src/Arboreal.InferenceRouter.Server/ServerApp.StreamSink.cs
    - scanner: csharp
      file: src/Arboreal.InferenceRouter.Server/AirServerJson.cs
  group: Router API and writer
description: Maps OpenAI-compatible inference, admin, and health routes.
---

Parses request metadata and forwards inference to the queue owner. It advertises numeric floor wire support on the catalog, maps errors to the shared lowercase envelope, and delivers ordinary and streaming outcomes. It also exposes applied catalog, ticket, event, switch and configured reload routes.

Native AOT source-generated JSON covers completion responses, admin status, ticket views and event frames.

## Relationships

| Source | Target | Description | Technology |
| --- | --- | --- | --- |
| [src/Arboreal.InferenceRouter.Server/ServerApp.cs](../../../../../../src/Arboreal.InferenceRouter.Server/ServerApp.cs) | [src/Arboreal.InferenceRouter/RouterCore.cs](../../../../../../src/Arboreal.InferenceRouter/RouterCore.cs) | Routes inference requests | in-process call |
| [src/Arboreal.InferenceRouter.Server/ServerApp.cs](../../../../../../src/Arboreal.InferenceRouter.Server/ServerApp.cs) | [src/Arboreal.InferenceRouter/Events/RouterEvent.cs](../../../../../../src/Arboreal.InferenceRouter/Events/RouterEvent.cs) | Streams events | SSE frames |
| [src/Arboreal.InferenceRouter.Server/ServerApp.cs](../../../../../../src/Arboreal.InferenceRouter.Server/ServerApp.cs) | [src/Arboreal.InferenceRouter.Server/AirServerJson.cs](../../../../../../src/Arboreal.InferenceRouter.Server/AirServerJson.cs) | Encodes payloads | source-generated JSON |
| [src/Arboreal.InferenceRouter.Server/ServerApp.cs](../../../../../../src/Arboreal.InferenceRouter.Server/ServerApp.cs) | [src/Arboreal.InferenceRouter.Server/ServerApp.OwnedPolicy.cs](../../../../../../src/Arboreal.InferenceRouter.Server/ServerApp.OwnedPolicy.cs) | Applies caller scope | ASP.NET Core middleware |
