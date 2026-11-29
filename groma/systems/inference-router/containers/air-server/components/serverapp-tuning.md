---
type: C4 Component
title: Protected writer tuning
status: stable
groma:
  id: serverapp-tuning
  parent: air-server
  code:
    - scanner: csharp
      file: src/Arboreal.InferenceRouter.Server/ServerApp.Tuning.cs
  group: Router API and writer
description: Admits direct, scoped singleton tuning for one approved manager recipe.
---

Requires an enrolled group and recipe, Tune and inference permission, an anchored writer journal and a certified one-lane resident. It binds acquisition to the exact manager through release and retirement.

## Relationships

| Source | Target | Description | Technology |
| --- | --- | --- | --- |
| [src/Arboreal.InferenceRouter.Server/ServerApp.Tuning.cs](../../../../../../src/Arboreal.InferenceRouter.Server/ServerApp.Tuning.cs) | [src/Arboreal.InferenceRouter.Server/AuthenticatedRemoteHostClient.cs](../../../../../../src/Arboreal.InferenceRouter.Server/AuthenticatedRemoteHostClient.cs) | Requests exact manager lease | In-process call |
| [src/Arboreal.InferenceRouter.Server/ServerApp.Tuning.cs](../../../../../../src/Arboreal.InferenceRouter.Server/ServerApp.Tuning.cs) | [src/Arboreal.InferenceRouter/RouterCore.Tuning.cs](../../../../../../src/Arboreal.InferenceRouter/RouterCore.Tuning.cs) | Fences the tuning domain | In-process fence API |
