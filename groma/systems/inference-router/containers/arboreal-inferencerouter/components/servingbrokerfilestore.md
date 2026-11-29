---
type: C4 Component
title: Serving broker persistence
status: stable
groma:
  id: servingbrokerfilestore
  parent: arboreal-inferencerouter
  code:
    - scanner: csharp
      file: src/Arboreal.InferenceRouter/Engines/Lifecycle/ServingBrokerFileStore.cs
    - scanner: csharp
      file: src/Arboreal.InferenceRouter/Engines/Lifecycle/BrokerAnchorProtocol.cs
    - scanner: csharp
      file: src/Arboreal.InferenceRouter/Engines/Lifecycle/OperationHeadServingBrokerAnchor.cs
      symbol: OperationHeadServingBrokerAnchor
  group: Host execution and recovery
description: Stores broker snapshots selected by a separately anchored scope, revision and digest.
---

## Relationships

| Source | Target | Description | Technology |
| --- | --- | --- | --- |
| [src/Arboreal.InferenceRouter/Engines/Lifecycle/OperationHeadServingBrokerAnchor.cs](../../../../../../src/Arboreal.InferenceRouter/Engines/Lifecycle/OperationHeadServingBrokerAnchor.cs) | [src/Arboreal.InferenceRouter.OperationHead/Program.cs](../../../../../../src/Arboreal.InferenceRouter.OperationHead/Program.cs) | Anchors committed snapshots | Authenticated Unix socket |
| [src/Arboreal.InferenceRouter/Engines/Lifecycle/ServingBrokerFileStore.cs](../../../../../../src/Arboreal.InferenceRouter/Engines/Lifecycle/ServingBrokerFileStore.cs) | [src/Arboreal.InferenceRouter/Engines/Lifecycle/AnchoredSnapshotFile.cs](../../../../../../src/Arboreal.InferenceRouter/Engines/Lifecycle/AnchoredSnapshotFile.cs) | Anchors exact ledger snapshots | Scoped snapshot slots |
