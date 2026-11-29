---
type: C4 Component
title: Protected forwarding relay
status: stable
groma:
  id: protectedingressprotocol
  parent: air-server
  code:
    - scanner: csharp
      file: src/Arboreal.InferenceRouter.Server/ProtectedIngressProtocol.cs
  group: Protected ingress
description: Forwards whitelisted traffic and verifies the writer's admission disposition.
---

Carries the original deadline and enrolled peer identities over mutual TLS. It bounds both copies and requires the writer's matching original ticket or explicit pre-admission refusal before it commits the response.

## Relationships

| Source | Target | Description | Technology |
| --- | --- | --- | --- |
| [src/Arboreal.InferenceRouter.Server/ProtectedIngressProtocol.cs](../../../../../../src/Arboreal.InferenceRouter.Server/ProtectedIngressProtocol.cs) | [src/Arboreal.InferenceRouter.Server/ServerApp.ProtectedIngress.cs](../../../../../../src/Arboreal.InferenceRouter.Server/ServerApp.ProtectedIngress.cs) | Relays scoped traffic | Pinned mutual TLS |
