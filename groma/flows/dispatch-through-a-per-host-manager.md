---
type: Groma Flow
title: Dispatch through a per-host manager
groma:
  id: dispatch-through-a-per-host-manager
---

The standalone router retains the original pending ticket and makes the scheduling decision. Activation and dispatch carry distinct exact offers, each capped by the original caller cutoff and the authenticated host budget. Fresh readiness and normal priority and capacity checks come between the two offers.

## Steps

| From | To | Action |
| --- | --- | --- |
| [OpenAI-compatible client](../externals/openai-client.md) | [Router HTTP API](../systems/inference-router/containers/air-server/components/serverapp.md) | Submit an inference request |
| [Router HTTP API](../systems/inference-router/containers/air-server/components/serverapp.md) | [Ticket and dispatch owner](../systems/inference-router/containers/arboreal-inferencerouter/components/routercore.md) | Admit the original ticket |
| [Ticket and dispatch owner](../systems/inference-router/containers/arboreal-inferencerouter/components/routercore.md) | [Remote manager placement](../systems/inference-router/containers/arboreal-inferencerouter/components/inprocesshostmanager-remote.md) | Consult eligible approved placements |
| [Remote manager placement](../systems/inference-router/containers/arboreal-inferencerouter/components/inprocesshostmanager-remote.md) | [Authenticated manager client](../systems/inference-router/containers/air-server/components/authenticatedremotehostclient.md) | Use the selected host manager |
| [Authenticated manager client](../systems/inference-router/containers/air-server/components/authenticatedremotehostclient.md) | [Per-host manager API](../systems/inference-router/containers/air-server/components/managertransportserver.md) | Send activation and dispatch on the pinned peer channel |
| [Per-host manager API](../systems/inference-router/containers/air-server/components/managertransportserver.md) | [Per-host operation owner](../systems/inference-router/containers/air-server/components/commissionedmanagerleaf.md) | Verify the offers and pass them to the physical owner |
| [Per-host operation owner](../systems/inference-router/containers/air-server/components/commissionedmanagerleaf.md) | [Instance-bound backend transport](../systems/inference-router/containers/arboreal-inferencerouter/components/verifiedinstancetransport.md) | Get the first-write permit for the approved instance |
| [Instance-bound backend transport](../systems/inference-router/containers/arboreal-inferencerouter/components/verifiedinstancetransport.md) | [Inference backend](../externals/inference-engine.md) | Send the committed bytes and observe physical retirement |
