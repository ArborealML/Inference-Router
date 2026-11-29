---
type: C4 Component
title: Commissioned resident control
status: stable
groma:
  id: commissionednativeprogram
  parent: air-server
  code:
    - scanner: csharp
      file: src/Arboreal.InferenceRouter.Server/CommissionedNativeProgram.cs
    - scanner: csharp
      file: src/Arboreal.InferenceRouter.Server/CommissionedNativeProgram.Manager.cs
      symbol: CommissionedNativeProgram
    - scanner: csharp
      file: src/Arboreal.InferenceRouter.Server/CommissionedDirectStage.cs
      symbol: CommissionedDirectStage
  group: Commissioned host manager
description: Attaches the proven serving generation and stages exact replacements.
---

Coordinates the broker, serving evidence and native lifecycle at startup and during successor activation. It can hand a manager leaf the current resident and checked-out connection.
