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
  group: request-routing
description: Relays complete upstream SSE blocks and tracks bounded delivery and terminal state.
---

Associates stream credit, cancellation and cleanup with the ticket and holds physical use until upstream cleanup finishes.
