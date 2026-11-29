---
type: Groma Flow
title: Acquire an enrolled tuning lease
groma:
  id: acquire-an-enrolled-tuning-lease
---

The singleton tuning command can use a directly enrolled protected writer and one certified manager recipe. The writer fences ordinary dispatch for the domain and keeps the original acquisition in its journal. The manager tracks count, generation and retirement against the exact resident through release.

## Steps

| From | To | Action |
| --- | --- | --- |
| [Operator](../actors/operator.md) | [AIR command line](../systems/inference-router/containers/air-cli/container.md) | Start an enrolled singleton measurement |
| [CLI command dispatch](../systems/inference-router/containers/air-cli/components/arboreal-inferencerouter-cli-program.md) | [Tuning run command](../systems/inference-router/containers/air-cli/components/airtunerun.md) | Validate the requested recipe and run inputs |
| [Tuning run command](../systems/inference-router/containers/air-cli/components/airtunerun.md) | [Protected tuning client](../systems/inference-router/containers/air-cli/components/airtunewriteradmission.md) | Load the enrolled direct writer binding |
| [Protected tuning client](../systems/inference-router/containers/air-cli/components/airtunewriteradmission.md) | [Protected writer tuning](../systems/inference-router/containers/air-server/components/serverapp-tuning.md) | Request the exclusive lease with scoped permission |
| [Protected writer tuning](../systems/inference-router/containers/air-server/components/serverapp-tuning.md) | [Authenticated manager client](../systems/inference-router/containers/air-server/components/authenticatedremotehostclient.md) | Request the lease from the assigned manager |
| [Authenticated manager client](../systems/inference-router/containers/air-server/components/authenticatedremotehostclient.md) | [Per-host manager API](../systems/inference-router/containers/air-server/components/managertransportserver.md) | Send the Tune operation over pinned mutual TLS |
| [Per-host manager API](../systems/inference-router/containers/air-server/components/managertransportserver.md) | [Per-host operation owner](../systems/inference-router/containers/air-server/components/commissionedmanagerleaf.md) | Bind the lease to the verified current resident |
