---
type: C4 Component
title: Commissioning head reader
status: stable
groma:
  id: headreadv1endpoint
  parent: arboreal-inferencerouter
  code:
    - scanner: csharp
      file: src/Arboreal.InferenceRouter/Engines/Lifecycle/HeadReadV1Endpoint.cs
      symbol: HeadReadV1Endpoint
    - scanner: csharp
      file: src/Arboreal.InferenceRouter/Engines/Lifecycle/HeadReadStore.cs
      symbol: HeadReadStore
    - scanner: csharp
      file: src/Arboreal.InferenceRouter/Engines/Lifecycle/HeadReadV1.cs
  group: Commissioning and evidence
description: Returns authenticated read-only confirmation of the requested commissioning head.
---
