---
type: C4 Actor
title: Operator
status: stable
groma:
  id: operator
description: Configures and monitors AIR and its engines.
---

Runs AIR, prepares engine catalogs and lifecycle policy, watches queues and tickets, and performs authorized model switches. Protected deployments also use independently installed enrollment and startup evidence.

## Relationships

| Source | Target | Description | Technology |
| --- | --- | --- | --- |
| [operator](operator.md) | [air-cli](../systems/inference-router/containers/air-cli/container.md) | Runs and configures | command line |
| [operator](operator.md) | [air-server](../systems/inference-router/containers/air-server/container.md) | Watches and switches | HTTP admin API |
