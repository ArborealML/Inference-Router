---
type: C4 Component
title: Instance-bound backend transport
status: stable
groma:
  id: verifiedinstancetransport
  parent: arboreal-inferencerouter
  code:
    - scanner: csharp
      file: src/Arboreal.InferenceRouter/Engines/Lifecycle/VerifiedInstanceTransport.cs
    - scanner: csharp
      file: src/Arboreal.InferenceRouter/Engines/Lifecycle/ServingBackendConnection.cs
    - scanner: csharp
      file: src/Arboreal.InferenceRouter/Engines/Lifecycle/LinuxServingAcceptedSocket.cs
    - scanner: csharp
      file: src/Arboreal.InferenceRouter/Engines/Lifecycle/ServingNativeTerminalSource.cs
    - scanner: csharp
      file: src/Arboreal.InferenceRouter/Engines/Lifecycle/LinuxServingHostSocketEvidence.cs
  group: Host execution and recovery
description: Uses a certified connection to the exact serving generation.
---

The current authority controls the first write to the exact serving generation. On managed routes, conclusive host proof settles physical use independently of response relay and downstream flush.

## Relationships

| Source | Target | Description | Technology |
| --- | --- | --- | --- |
| [src/Arboreal.InferenceRouter/Engines/Lifecycle/VerifiedInstanceTransport.cs](../../../../../../src/Arboreal.InferenceRouter/Engines/Lifecycle/VerifiedInstanceTransport.cs) | [inference-engine](../../../../../externals/inference-engine.md) | Sends to the certified instance | Verified HTTP transport |
