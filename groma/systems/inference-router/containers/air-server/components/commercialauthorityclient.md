---
type: C4 Component
title: Commercial authority client
status: stable
groma:
  id: commercialauthorityclient
  parent: air-server
  code:
    - scanner: csharp
      file: src/Arboreal.InferenceRouter.Server/CommercialAuthorityClient.cs
    - scanner: csharp
      file: src/Arboreal.InferenceRouter.Server/CommercialAuthorityProtocol.cs
  group: Commercial enrollment
description: Reads and commits externally authorized commercial admission evidence.
---

Binds provider route, credentials, spend authority and protected material to the current writer and verifies the authority responses under enrollment.
