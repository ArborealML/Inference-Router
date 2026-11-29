---
type: C4 Container
title: AIR server
status: stable
groma:
  id: air-server
  parent: inference-router
  technology: .NET Minimal APIs, Native AOT
description: HTTP entry points for AIR’s router, ingress and host manager roles.
---

**Router API and writer.** The public OpenAI-compatible API admits inference and owns the original ticket. The standalone writer (`serve --manager-router`) uses enrolled host managers. Ordinary serving can also use local or external engines.

**Host manager execution.** In commissioned Manager mode, a separate process exposes the authenticated per-host manager API. It owns the approved physical domain and exact upstream admission. Combined commissioning composes the queue owner and the local physical owner in one process.

**Protected ingress.** A protected writer and its ingress-only forwarders are separate launch roles connected by pinned mutual TLS. Metered provider enrollment is a separate admission path. These roles share server code used by `air serve` and the standalone executable.

[Route a chat completion](../../../../flows/route-a-chat-completion.md) · [Dispatch through a per-host manager](../../../../flows/dispatch-through-a-per-host-manager.md) · [Forward a protected request](../../../../flows/forward-a-protected-request.md)
