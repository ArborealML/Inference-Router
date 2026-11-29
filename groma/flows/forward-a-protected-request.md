---
type: Groma Flow
title: Forward a protected request
groma:
  id: forward-a-protected-request
---

Direct and forwarded traffic reaches the same writer and queue. The relay does not hold engine authority. It requires the writer's acknowledgement of the original ticket or an explicit pre-admission refusal before exposing a response.

## Steps

| From | To | Action |
| --- | --- | --- |
| [OpenAI-compatible client](../externals/openai-client.md) | [Protected forwarding relay](../systems/inference-router/containers/air-server/components/protectedingressprotocol.md) | Send a group-scoped request to the forwarder |
| [Protected forwarding relay](../systems/inference-router/containers/air-server/components/protectedingressprotocol.md) | [Protected ingress composition](../systems/inference-router/containers/air-server/components/protectedingressstartup.md) | Relay bounded traffic with its original deadline |
| [Protected ingress composition](../systems/inference-router/containers/air-server/components/protectedingressstartup.md) | [Router HTTP API](../systems/inference-router/containers/air-server/components/serverapp.md) | Pass accepted ingress to the writer's handlers |
| [Router HTTP API](../systems/inference-router/containers/air-server/components/serverapp.md) | [Scoped policy endpoints](../systems/inference-router/containers/air-server/components/serverapp-ownedpolicy.md) | Verify the calling proof and requested scope |
| [Router HTTP API](../systems/inference-router/containers/air-server/components/serverapp.md) | [Ticket and dispatch owner](../systems/inference-router/containers/arboreal-inferencerouter/components/routercore.md) | Admit one original ticket |
