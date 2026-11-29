---
type: C4 Component
title: Direct chat adapters
status: stable
groma:
  id: controlleddirectchat
  parent: arboreal-inferencerouter
  code:
    - scanner: csharp
      file: src/Arboreal.InferenceRouter/Engines/ControlledDirectChat.cs
    - scanner: csharp
      file: src/Arboreal.InferenceRouter/Engines/DirectChatProtocol.cs
    - scanner: csharp
      file: src/Arboreal.InferenceRouter/Engines/DirectChatResponse.cs
      symbol: DirectChatResponse
    - scanner: csharp
      file: src/Arboreal.InferenceRouter/Engines/DirectChatRetryAfter.cs
      symbol: DirectChatRetryAfter
  group: Metered provider admission
description: Project supported provider requests and map responses into the shared inference surface.
---
