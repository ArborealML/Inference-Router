---
type: C4 Container
title: AIR command line
status: stable
groma:
  id: air-cli
  parent: inference-router
  technology: .NET 11, Native AOT
description: Starts serving roles and runs operator, client and Tune commands.
---

**Serve and observe.** `air serve` starts a supported server role. Client verbs use inference and admin routes. `air config` validates TOML offline, and `air top` displays engine, queue and ticket activity.

**Tune workloads and evidence.** Plan workloads and compare saved results offline. A measurement can use the protected writer to acquire a scoped lease and observes the resulting evidence through settlement.

[Acquire an enrolled tuning lease](../../../../flows/acquire-an-enrolled-tuning-lease.md)
