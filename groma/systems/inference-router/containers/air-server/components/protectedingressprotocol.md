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
description: Forwards whitelisted traffic and verifies inference admission responses.
---

Carries the original deadline and enrolled peer identities over mutual TLS and bounds both copies. For inference, the relay requires the writer's matching ticket acknowledgment or explicit pre-admission refusal before it commits the response. Scoped reads and cancellation use the writer's existing handlers.

## Relationships

| Source | Target | Description | Technology |
| --- | --- | --- | --- |
| [src/Arboreal.InferenceRouter.Server/ProtectedIngressProtocol.cs](../../../../../../src/Arboreal.InferenceRouter.Server/ProtectedIngressProtocol.cs) | [src/Arboreal.InferenceRouter.Server/ServerApp.ProtectedIngress.cs](../../../../../../src/Arboreal.InferenceRouter.Server/ServerApp.ProtectedIngress.cs) | Relays scoped traffic | Pinned mutual TLS |
