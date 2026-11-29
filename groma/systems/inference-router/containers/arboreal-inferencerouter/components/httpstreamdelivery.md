---
type: C4 Component
title: Streaming delivery
status: stable
groma:
  id: httpstreamdelivery
  parent: arboreal-inferencerouter
  code:
    - scanner: csharp
      file: src/Arboreal.InferenceRouter/Threading/HttpStreamDelivery.cs
    - scanner: csharp
      file: src/Arboreal.InferenceRouter/RouterCore.DefaultStreamShutdown.cs
    - scanner: csharp
      file: src/Arboreal.InferenceRouter/RouterCore.StreamRelay.cs
    - scanner: csharp
      file: src/Arboreal.InferenceRouter/SemanticStreamObserver.cs
    - scanner: csharp
      file: src/Arboreal.InferenceRouter/SseBlockBuffer.cs
  group: Backend interfaces and lifecycle
description: Relays complete upstream SSE blocks and tracks bounded delivery and terminal state.
---

Owns bounded SSE buffering, downstream byte credit and flush cleanup for a streaming ticket. On managed routes, physical retirement follows conclusive host evidence through the instance-bound transport.
