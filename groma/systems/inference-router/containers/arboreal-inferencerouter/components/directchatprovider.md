---
type: C4 Component
title: Configured commercial route
status: stable
groma:
  id: directchatprovider
  parent: arboreal-inferencerouter
  code:
    - scanner: csharp
      file: src/Arboreal.InferenceRouter/Config/DirectChatProvider.cs
    - scanner: csharp
      file: src/Arboreal.InferenceRouter/Config/DirectChatProviderDto.cs
    - scanner: csharp
      file: src/Arboreal.InferenceRouter/Config/DirectChatLimits.cs
  group: Metered provider admission
description: Declares provider, model, credential reference and capacity settings.
---
