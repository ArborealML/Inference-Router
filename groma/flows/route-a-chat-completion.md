---
type: Groma Flow
title: Route a chat completion
groma:
  id: route-a-chat-completion
---

The ordinary router admits the original ticket, queues it by model and forwards to an eligible engine. Capacity and prompt-prefix affinity inform selection. Buffered and streaming replies return through the original request.

## Steps

| From | To | Action |
| --- | --- | --- |
| [OpenAI-compatible client](../externals/openai-client.md) | [Router HTTP API](../systems/inference-router/containers/air-server/components/serverapp.md) | Submit an OpenAI-compatible chat request |
| [Router HTTP API](../systems/inference-router/containers/air-server/components/serverapp.md) | [Ticket and dispatch owner](../systems/inference-router/containers/arboreal-inferencerouter/components/routercore.md) | Resolve request metadata and admit the ticket |
| [Ticket and dispatch owner](../systems/inference-router/containers/arboreal-inferencerouter/components/routercore.md) | [ModelQueue](../systems/inference-router/containers/arboreal-inferencerouter/components/modelqueue.md) | Queue the ticket by model |
| [Ticket and dispatch owner](../systems/inference-router/containers/arboreal-inferencerouter/components/routercore.md) | [Serving-route scheduler](../systems/inference-router/containers/arboreal-inferencerouter/components/prefixawarescheduler.md) | Select an eligible engine |
| [Ticket and dispatch owner](../systems/inference-router/containers/arboreal-inferencerouter/components/routercore.md) | [Engine runtime](../systems/inference-router/containers/arboreal-inferencerouter/components/engineruntime.md) | Dispatch the eligible ticket |
| [Engine runtime](../systems/inference-router/containers/arboreal-inferencerouter/components/engineruntime.md) | [Inference backend](../externals/inference-engine.md) | Forward the prepared body and relay the response |
