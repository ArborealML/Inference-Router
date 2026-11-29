---
type: C4 Component
title: Commercial request dispatch
status: stable
groma:
  id: routercore-directchat
  parent: arboreal-inferencerouter
  code:
    - scanner: csharp
      file: src/Arboreal.InferenceRouter/RouterCore.DirectChat.cs
      symbol: RouterCore
    - scanner: csharp
      file: src/Arboreal.InferenceRouter/RouterCore.CommercialSpend.cs
  group: Metered provider admission
description: Applies scope, capacity and durable admission before an authorized provider send.
---

## Relationships

| Source | Target | Description | Technology |
| --- | --- | --- | --- |
| [src/Arboreal.InferenceRouter/RouterCore.DirectChat.cs](../../../../../../src/Arboreal.InferenceRouter/RouterCore.DirectChat.cs) | [src/Arboreal.InferenceRouter/Scheduling/CommercialCapacity.cs](../../../../../../src/Arboreal.InferenceRouter/Scheduling/CommercialCapacity.cs) | Checks metered route capacity | In-process capacity state |
| [src/Arboreal.InferenceRouter/RouterCore.DirectChat.cs](../../../../../../src/Arboreal.InferenceRouter/RouterCore.DirectChat.cs) | [src/Arboreal.InferenceRouter/Commercial/CommercialSpendStore.cs](../../../../../../src/Arboreal.InferenceRouter/Commercial/CommercialSpendStore.cs) | Checks durable liability evidence | Protected spend ledger |
