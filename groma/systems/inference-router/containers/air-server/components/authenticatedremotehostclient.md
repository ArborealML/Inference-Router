---
type: C4 Component
title: Authenticated manager client
status: stable
groma:
  id: authenticatedremotehostclient
  parent: air-server
  code:
    - scanner: csharp
      file: src/Arboreal.InferenceRouter.Server/AuthenticatedRemoteHostClient.Delegation.cs
    - scanner: csharp
      file: src/Arboreal.InferenceRouter.Server/AuthenticatedRemoteHostClient.cs
      symbol: AuthenticatedRemoteHostClient
  group: Router API and writer
description: Carries exact activation, dispatch and reconciliation over mutually authenticated HTTPS.
---

Reads enrolled inventory and its host operation budget. It sends the selected operation and body commitment to the same manager and reconciles uncertain results against the original offer.

## Relationships

| Source | Target | Description | Technology |
| --- | --- | --- | --- |
| [src/Arboreal.InferenceRouter.Server/AuthenticatedRemoteHostClient.cs](../../../../../../src/Arboreal.InferenceRouter.Server/AuthenticatedRemoteHostClient.cs) | [src/Arboreal.InferenceRouter.Server/ManagerTransportServer.cs](../../../../../../src/Arboreal.InferenceRouter.Server/ManagerTransportServer.cs) | Offers exact operations | Pinned mutual TLS |
| [src/Arboreal.InferenceRouter.Server/AuthenticatedRemoteHostClient.cs](../../../../../../src/Arboreal.InferenceRouter.Server/AuthenticatedRemoteHostClient.cs) | [src/Arboreal.InferenceRouter/Engines/Lifecycle/RemoteManagerProtocol.cs](../../../../../../src/Arboreal.InferenceRouter/Engines/Lifecycle/RemoteManagerProtocol.cs) | Builds scoped manager offers | Bounded protocol metadata |
