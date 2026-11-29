---
type: C4 Component
title: Protected ingress composition
status: stable
groma:
  id: protectedingressstartup
  parent: air-server
  code:
    - scanner: csharp
      file: src/Arboreal.InferenceRouter.Server/ProtectedIngressStartup.cs
    - scanner: csharp
      file: src/Arboreal.InferenceRouter.Server/ServerApp.ProtectedIngress.cs
  group: Protected ingress
description: Starts a fixed-placement writer or an ingress-only forwarder.
---

The writer hosts direct HTTPS and a distinct pinned peer listener and can use the same configured managers for both. The forwarder runs in its own process and relays to the installed writer. Each role takes its provisioned fence before serving.

## Relationships

| Source | Target | Description | Technology |
| --- | --- | --- | --- |
| [src/Arboreal.InferenceRouter.Server/ServerApp.ProtectedIngress.cs](../../../../../../src/Arboreal.InferenceRouter.Server/ServerApp.ProtectedIngress.cs) | [src/Arboreal.InferenceRouter.Server/ServerApp.cs](../../../../../../src/Arboreal.InferenceRouter.Server/ServerApp.cs) | Admits the relay | ASP.NET Core middleware |
| [src/Arboreal.InferenceRouter.Server/ProtectedIngressStartup.cs](../../../../../../src/Arboreal.InferenceRouter.Server/ProtectedIngressStartup.cs) | [src/Arboreal.InferenceRouter/WriterRequestJournal.cs](../../../../../../src/Arboreal.InferenceRouter/WriterRequestJournal.cs) | Opens protected ticket recovery | Anchored writer journal |
