---
type: C4 Component
title: Durable policy groups
status: stable
groma:
  id: ownedpolicystore
  parent: arboreal-inferencerouter
  code:
    - scanner: csharp
      file: src/Arboreal.InferenceRouter/OwnedPolicyStore.cs
    - scanner: csharp
      file: src/Arboreal.InferenceRouter/OwnedPolicyStore.Groups.cs
  group: Request admission and policy
description: Persists group state, sensitivity revisions and scoped intent.
---

When configured with a mutable store, changes are committed and checked against the protected head before the writer reports them as current.
