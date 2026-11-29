---
type: C4 Component
title: Durable head store
status: stable
groma:
  id: operationheadstore
  parent: air-operation-head
  code:
    - scanner: csharp
      file: src/Arboreal.InferenceRouter.OperationHead/OperationHeadStore.cs
description: Validates pinned state and compares exact prior heads before advancing.
---
