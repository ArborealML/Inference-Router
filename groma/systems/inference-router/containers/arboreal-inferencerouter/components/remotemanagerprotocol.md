---
type: C4 Component
title: Manager offers and deadlines
status: stable
groma:
  id: remotemanagerprotocol
  parent: arboreal-inferencerouter
  code:
    - scanner: csharp
      file: src/Arboreal.InferenceRouter/Engines/Lifecycle/RemoteManagerProtocol.cs
    - scanner: csharp
      file: src/Arboreal.InferenceRouter/Engines/Lifecycle/ManagedOperationDeadline.cs
      symbol: ManagedOperationDeadline
    - scanner: csharp
      file: src/Arboreal.InferenceRouter/Engines/Lifecycle/ManagerWriterGrant.cs
  group: Host execution and recovery
description: Binds each activation or dispatch to its writer, host and exact ticket.
---

The operation records its own issue time and cutoff, capped by the original caller deadline and the selected host's authenticated budget. Dispatch also binds the rewritten body and serving generation. Recovery keeps the original commitment.
