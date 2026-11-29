---
type: C4 Component
title: Protected commercial serving
status: stable
groma:
  id: commercialserver
  parent: air-server
  code:
    - scanner: csharp
      file: src/Arboreal.InferenceRouter.Server/CommercialServer.cs
    - scanner: csharp
      file: src/Arboreal.InferenceRouter.Server/ServerApp.Commercial.cs
      symbol: ServerApp
  group: Commercial enrollment
description: Composes approved HTTPS routes with protected private inference.
---

Checks installed authority before enabling metered sends. Controlled protected composition can share one writer and queue with private manager placements. Provider billing and installed combined deployment require their own qualification.
