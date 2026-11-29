---
type: Groma Flow
title: Dispatch through a per-host manager
groma:
  id: dispatch-through-a-per-host-manager
---

The standalone router retains the original pending ticket and schedules the work. A recipe that needs activation gets its own offer, followed by fresh readiness and eligibility checks. A qualified resident can proceed directly to an exact dispatch offer. The original caller cutoff and the authenticated host budget constrain each offer.

## Steps

| From | To | Action |
| --- | --- | --- |
| [OpenAI-compatible client](../externals/openai-client.md) | [Router HTTP API](../systems/inference-router/containers/air-server/components/serverapp.md) | Submit an inference request |
| [Router HTTP API](../systems/inference-router/containers/air-server/components/serverapp.md) | [Ticket and dispatch owner](../systems/inference-router/containers/arboreal-inferencerouter/components/routercore.md) | Admit the original ticket |
| [Ticket and dispatch owner](../systems/inference-router/containers/arboreal-inferencerouter/components/routercore.md) | [Remote manager placement](../systems/inference-router/containers/arboreal-inferencerouter/components/inprocesshostmanager-remote.md) | Consult eligible approved placements |
| [Remote manager placement](../systems/inference-router/containers/arboreal-inferencerouter/components/inprocesshostmanager-remote.md) | [Authenticated manager client](../systems/inference-router/containers/air-server/components/authenticatedremotehostclient.md) | Use the selected host manager |
| [Authenticated manager client](../systems/inference-router/containers/air-server/components/authenticatedremotehostclient.md) | [Per-host manager API](../systems/inference-router/containers/air-server/components/managertransportserver.md) | Offer activation when needed and submit exact dispatch |
| [Per-host manager API](../systems/inference-router/containers/air-server/components/managertransportserver.md) | [Per-host operation owner](../systems/inference-router/containers/air-server/components/commissionedmanagerleaf.md) | Verify the offers and pass them to the physical owner |
| [Per-host operation owner](../systems/inference-router/containers/air-server/components/commissionedmanagerleaf.md) | [Instance-bound backend transport](../systems/inference-router/containers/arboreal-inferencerouter/components/verifiedinstancetransport.md) | Get the first-write permit for the approved instance |
| [Instance-bound backend transport](../systems/inference-router/containers/arboreal-inferencerouter/components/verifiedinstancetransport.md) | [Inference backend](../externals/inference-engine.md) | Send the committed bytes and observe physical retirement |
