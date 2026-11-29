---
type: C4 Component
title: Router configuration
status: stable
groma:
  id: routerconfig
  parent: arboreal-inferencerouter
  code:
    - scanner: csharp
      file: src/Arboreal.InferenceRouter/Config/RouterConfig.cs
  group: configuration
description: Carries the immutable configuration for one published generation.
---

Includes engine definitions, serving recipes, probes, defaults and scheduler limits. Authenticated reload can publish a validated next generation while accepted work keeps its captured configuration.
