---
type: C4 System
title: OpenAI-compatible client
status: stable
groma:
  id: openai-client
  technology: OpenAI-compatible HTTP client
description: An application, SDK or agent harness that submits inference requests.
---

Clients see AIR's completion, discovery and streaming interface. The original response provides the ticket identifier used by supported status, event and cancellation routes.

## Relationships

| Source | Target | Description | Technology |
| --- | --- | --- | --- |
| [openai-client](openai-client.md) | [src/Arboreal.InferenceRouter.Server/ServerApp.cs](../../src/Arboreal.InferenceRouter.Server/ServerApp.cs) | Requests completions | OpenAI-compatible HTTP |
| [openai-client](openai-client.md) | [src/Arboreal.InferenceRouter.Server/ProtectedIngressProtocol.cs](../../src/Arboreal.InferenceRouter.Server/ProtectedIngressProtocol.cs) | Invokes forwarded ingress | HTTPS |
