---
type: C4 Component
title: Engine host enrollment
status: stable
groma:
  id: engineruntime-hostlifecycle
  parent: arboreal-inferencerouter
  code:
    - scanner: csharp
      file: src/Arboreal.InferenceRouter/Engines/EngineRuntime.HostLifecycle.cs
  group: Managed dispatch
description: Binds engine publication to the enrolled lifecycle owner.
---

Passes the target and route publication callbacks to the host controller. Commit binds the new resident and clears the runtime's switch marker.
