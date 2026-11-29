---
type: C4 Component
title: Local enrolled host manager
status: stable
groma:
  id: inprocesshostmanager
  parent: arboreal-inferencerouter
  code:
    - scanner: csharp
      file: src/Arboreal.InferenceRouter/Scheduling/InProcessHostManager.cs
  group: Host execution and recovery
description: Binds lifecycle and verified upstream admission to a local enrolled domain.
---

The combined process uses it to keep physical work attached to the staged resident while RouterCore owns pending tickets.
