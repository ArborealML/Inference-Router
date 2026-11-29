---
type: Groma Flow
title: Switch a model on a running engine
groma:
  id: switch-a-model-on-a-running-engine
---

This scenario uses the delegated selector. The operator asks AIR to drain one engine and switch to the selected target. The engine runtime waits for readiness before reopening admission. Native Docker and commissioned managers have their own lifecycle authority.

## Steps

| From | To | Action |
| --- | --- | --- |
| [Operator](../actors/operator.md) | [AIR server](../systems/inference-router/containers/air-server/container.md) | Submit an admin switch request |
| [Router HTTP API](../systems/inference-router/containers/air-server/components/serverapp.md) | [Ticket and dispatch owner](../systems/inference-router/containers/arboreal-inferencerouter/components/routercore.md) | Start the switch operation |
| [Ticket and dispatch owner](../systems/inference-router/containers/arboreal-inferencerouter/components/routercore.md) | [Engine runtime](../systems/inference-router/containers/arboreal-inferencerouter/components/engineruntime.md) | Drain the selected engine |
| [Engine runtime](../systems/inference-router/containers/arboreal-inferencerouter/components/engineruntime.md) | [Delegated model selector](../externals/model-loader.md) | Run the configured selector and verify readiness |
