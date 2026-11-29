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
  group: Managed dispatch
description: Uses a certified connection to the exact serving generation.
---

The current authority controls the first write and tracks response and native retirement separately. The manager path keeps these proofs at the physical host.

## Relationships

| Source | Target | Description | Technology |
| --- | --- | --- | --- |
| [src/Arboreal.InferenceRouter/Engines/Lifecycle/VerifiedInstanceTransport.cs](../../../../../../src/Arboreal.InferenceRouter/Engines/Lifecycle/VerifiedInstanceTransport.cs) | [inference-engine](../../../../../externals/inference-engine.md) | Sends to the certified instance | Verified HTTP transport |
