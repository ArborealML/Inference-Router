---
type: C4 Component
title: Scoped policy endpoints
status: stable
groma:
  id: serverapp-ownedpolicy
  parent: air-server
  code:
    - scanner: csharp
      file: src/Arboreal.InferenceRouter.Server/ServerApp.OwnedPolicy.cs
    - scanner: csharp
      file: src/Arboreal.InferenceRouter.Server/ProtectedCallerVerifier.cs
  group: Router API and writer
description: Verifies caller enrollment and applies group scope to admin and inference handlers.
---

The protected writer resolves proof and group to an externally enrolled owner and permissions. Scoped status, catalog, tickets, events and cancellation use the same policy boundary. Privileged sensitivity escalation requires separate authority.

## Relationships

| Source | Target | Description | Technology |
| --- | --- | --- | --- |
| [src/Arboreal.InferenceRouter.Server/ServerApp.OwnedPolicy.cs](../../../../../../src/Arboreal.InferenceRouter.Server/ServerApp.OwnedPolicy.cs) | [src/Arboreal.InferenceRouter/RouterCore.OwnedPolicy.cs](../../../../../../src/Arboreal.InferenceRouter/RouterCore.OwnedPolicy.cs) | Resolves owned policy | In-process call |
