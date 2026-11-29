---
type: C4 Container
title: AIR server
status: stable
groma:
  id: air-server
  parent: inference-router
  technology: .NET Minimal APIs, Native AOT
description: Hosts router, commissioned manager and protected ingress process roles.
---

Ordinary serving and the standalone router writer expose OpenAI-compatible inference and admin routes. Use `serve --manager-router` for a router writer with separately enrolled host managers. Use `serve --commissioned` with the protected Manager setting for a separate per-host process with the authenticated manager API. Combined commissioning keeps the router queue and physical owner in one process. The protected ingress writer and forwarder are separate launch roles connected by pinned mutual TLS. These roles share the server code used by `air serve` and the standalone executable.
