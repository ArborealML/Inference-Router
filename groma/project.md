---
type: Groma Project
title: Arboreal Inference Router
groma:
  profile: architecture
description: OpenAI-compatible inference from configured backends.
---

AIR accepts inference for external, locally managed or enrolled per-host backends. The router owns each ticket. The host manager owns physical execution on its enrolled host. Operators configure the services and use admin and Tune tools, and the in-repository Pi extension uses AIR as an inference client.

Start with [the system overview](systems/inference-router/system.md). Follow [a chat completion](flows/route-a-chat-completion.md) or [per-host dispatch](flows/dispatch-through-a-per-host-manager.md) for execution details.
