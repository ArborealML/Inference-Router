---
type: C4 Component
title: Physical effect checkpoint
status: stable
groma:
  id: hosteffectcheckpoint
  parent: arboreal-inferencerouter
  code:
    - scanner: csharp
      file: src/Arboreal.InferenceRouter/Engines/Lifecycle/HostEffectCheckpoint.cs
    - scanner: csharp
      file: src/Arboreal.InferenceRouter/Engines/Lifecycle/HostEffectCheckpointState.cs
  group: Serving authority
description: Records the exact approved stop and launch effects before they can advance.
---
