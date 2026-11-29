---
type: Groma Flow
title: Forward a protected inference request
groma:
  id: forward-a-protected-request
---

Direct and forwarded calls reach the same writer. For inference, the relay requires the writer's acknowledgment of the original ticket or an explicit pre-admission refusal before exposing a response. Scoped reads and cancellation use the writer's existing policy and ticket handlers.

## Steps

| From | To | Action |
| --- | --- | --- |
| [OpenAI-compatible client](../externals/openai-client.md) | [Protected forwarding relay](../systems/inference-router/containers/air-server/components/protectedingressprotocol.md) | Send a group-scoped inference request |
| [Protected forwarding relay](../systems/inference-router/containers/air-server/components/protectedingressprotocol.md) | [Protected ingress composition](../systems/inference-router/containers/air-server/components/protectedingressstartup.md) | Relay bounded traffic with its original deadline |
| [Protected ingress composition](../systems/inference-router/containers/air-server/components/protectedingressstartup.md) | [Router HTTP API](../systems/inference-router/containers/air-server/components/serverapp.md) | Pass accepted ingress to the writer's handlers |
| [Router HTTP API](../systems/inference-router/containers/air-server/components/serverapp.md) | [Scoped policy endpoints](../systems/inference-router/containers/air-server/components/serverapp-ownedpolicy.md) | Verify the calling proof and requested scope |
| [Router HTTP API](../systems/inference-router/containers/air-server/components/serverapp.md) | [Ticket and dispatch owner](../systems/inference-router/containers/arboreal-inferencerouter/components/routercore.md) | Admit one original ticket |
