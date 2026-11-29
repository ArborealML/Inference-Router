---
type: Groma Flow
title: Read Pi session sensitivity
groma:
  id: read-pi-session-sensitivity
---

A Pi peer extension reads current sensitivity for the active saved session. The client asks the protected writer with the externally enrolled read proof and group. A confirmed current policy supplies sensitivity and revision. Missing, stale or unconfirmed observations produce unknown.

## Steps

| From | To | Action |
| --- | --- | --- |
| [Pi extension](../externals/pi-extension.md) | [Router HTTP API](../systems/inference-router/containers/air-server/components/serverapp.md) | Request scoped status over the authorized HTTPS origin |
| [Router HTTP API](../systems/inference-router/containers/air-server/components/serverapp.md) | [Scoped policy endpoints](../systems/inference-router/containers/air-server/components/serverapp-ownedpolicy.md) | Verify the group read proof |
| [Scoped policy endpoints](../systems/inference-router/containers/air-server/components/serverapp-ownedpolicy.md) | [Owned request admission](../systems/inference-router/containers/arboreal-inferencerouter/components/routercore-ownedpolicy.md) | Resolve policy for the verified group |
| [Owned request admission](../systems/inference-router/containers/arboreal-inferencerouter/components/routercore-ownedpolicy.md) | [Owned private policy](../systems/inference-router/containers/arboreal-inferencerouter/components/ownedprivatepolicy.md) | Confirm the scope and permissions |
| [Owned private policy](../systems/inference-router/containers/arboreal-inferencerouter/components/ownedprivatepolicy.md) | [Durable policy groups](../systems/inference-router/containers/arboreal-inferencerouter/components/ownedpolicystore.md) | Read the current protected policy |
