---
type: C4 Component
title: Catalog authority exchange
status: stable
groma:
  id: catalogauthorityexchange
  parent: arboreal-inferencerouter
  code:
    - scanner: csharp
      file: src/Arboreal.InferenceRouter/Engines/Lifecycle/CatalogAuthorityExchange.cs
    - scanner: csharp
      file: src/Arboreal.InferenceRouter/Engines/Lifecycle/CatalogAuthorityStore.cs
      symbol: CatalogAuthorityStore
    - scanner: csharp
      file: src/Arboreal.InferenceRouter/Engines/Lifecycle/CatalogAuthorityV2.cs
  group: Commissioning
description: Reads authenticated approved catalog bytes and confirms the installed head.
---
