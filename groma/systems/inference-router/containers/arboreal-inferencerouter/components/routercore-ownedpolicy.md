---
type: C4 Component
title: Owned request admission
status: stable
groma:
  id: routercore-ownedpolicy
  parent: arboreal-inferencerouter
  code:
    - scanner: csharp
      file: src/Arboreal.InferenceRouter/RouterCore.OwnedPolicy.cs
    - scanner: csharp
      file: src/Arboreal.InferenceRouter/RouterCore.OwnedPreparation.cs
  group: Request admission and policy
description: Applies scoped policy before queue publication and checks it again at protected handoff.
---

## Relationships

| Source | Target | Description | Technology |
| --- | --- | --- | --- |
| [src/Arboreal.InferenceRouter/RouterCore.OwnedPolicy.cs](../../../../../../src/Arboreal.InferenceRouter/RouterCore.OwnedPolicy.cs) | [src/Arboreal.InferenceRouter/OwnedPrivatePolicy.cs](../../../../../../src/Arboreal.InferenceRouter/OwnedPrivatePolicy.cs) | Checks private route authority | In-process call |
