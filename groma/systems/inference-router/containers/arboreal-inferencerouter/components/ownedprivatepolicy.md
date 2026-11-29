---
type: C4 Component
title: Owned private policy
status: stable
groma:
  id: ownedprivatepolicy
  parent: arboreal-inferencerouter
  code:
    - scanner: csharp
      file: src/Arboreal.InferenceRouter/OwnedPrivatePolicy.cs
  group: Request admission and policy
description: Authorizes inference and visibility under verified owner, group and destination scope.
---

Persists policy before admission. Policy may refine the permitted route and guards the private HTTP handoff against a concurrent sensitivity change.

## Relationships

| Source | Target | Description | Technology |
| --- | --- | --- | --- |
| [src/Arboreal.InferenceRouter/OwnedPrivatePolicy.cs](../../../../../../src/Arboreal.InferenceRouter/OwnedPrivatePolicy.cs) | [src/Arboreal.InferenceRouter/OwnedPolicyStore.cs](../../../../../../src/Arboreal.InferenceRouter/OwnedPolicyStore.cs) | Reads and commits policy | Protected snapshot API |
