---
type: C4 Component
title: Anchored snapshot slots
status: stable
groma:
  id: lifecycle-anchoredsnapshotfile
  parent: arboreal-inferencerouter
  code:
    - scanner: csharp
      file: src/Arboreal.InferenceRouter/Engines/Lifecycle/AnchoredSnapshotFile.cs
    - scanner: csharp
      file: src/Arboreal.InferenceRouter/AnchoredSnapshotFile.cs
      symbol: AnchoredSnapshotFile
  group: Anchored state and head
description: Commits exact bounded snapshot bytes through a separate authenticated head.
---

The serving broker and request journal use alternating slots. The head selects the authoritative revision and digest, including after a lost advance reply.

Pinned reads and durable file operations support local authority stores.
