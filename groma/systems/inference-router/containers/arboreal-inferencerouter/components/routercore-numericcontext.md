---
type: C4 Component
title: Numeric floor routing
status: stable
groma:
  id: routercore-numericcontext
  parent: arboreal-inferencerouter
  code:
    - scanner: csharp
      file: src/Arboreal.InferenceRouter/RouterCore.NumericContext.cs
      symbol: RouterCore
  group: engine-access
description: Admits explicit context floors only for qualified local Maya routes.
---

Checks configured renderer, destination and current capacity before selecting viable candidates. Managed-host, journal-fenced and metered routes are outside this preview.
