---
type: C4 Component
title: Operation-head endpoint
status: stable
groma:
  id: arboreal-inferencerouter-operationhead-program
  parent: air-operation-head
  code:
    - scanner: csharp
      file: src/Arboreal.InferenceRouter.OperationHead/Program.cs
    - scanner: csharp
      file: src/Arboreal.InferenceRouter.OperationHead/OperationHeadLinux.cs
description: Authenticates scoped local peers and serves operation and broker head requests.
---
