---
type: C4 Component
title: Operation-head protocol
status: stable
groma:
  id: operationheadprotocol
  parent: arboreal-inferencerouter
  code:
    - scanner: csharp
      file: src/Arboreal.InferenceRouter/Engines/Lifecycle/OperationHeadProtocol.cs
    - scanner: csharp
      file: src/Arboreal.InferenceRouter/Engines/Lifecycle/OperationHeadTransport.cs
  group: Anchored state and head
description: Defines scoped head operations and the authenticated local client.
---

## Relationships

| Source | Target | Description | Technology |
| --- | --- | --- | --- |
| [src/Arboreal.InferenceRouter/Engines/Lifecycle/OperationHeadTransport.cs](../../../../../../src/Arboreal.InferenceRouter/Engines/Lifecycle/OperationHeadTransport.cs) | [src/Arboreal.InferenceRouter.OperationHead/Program.cs](../../../../../../src/Arboreal.InferenceRouter.OperationHead/Program.cs) | Reads and advances heads | Authenticated Unix socket |
