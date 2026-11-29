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
  group: Commercial routing
description: Applies scope, capacity and durable admission before an authorized provider send.
---
