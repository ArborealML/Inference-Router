---
type: C4 Component
title: Local lifecycle group
status: stable
groma:
  id: locallifecyclegroup
  parent: arboreal-inferencerouter
  code:
    - scanner: csharp
      file: src/Arboreal.InferenceRouter/Scheduling/LocalLifecycleGroup.cs
  group: Backend interfaces and lifecycle
description: Coordinates overlapping Docker engines that share one configured resource group.
---

Holds local claims across activation and the admitted request so the incumbent can drain before a replacement starts.
