---
type: C4 Container
title: AIR command line
status: stable
groma:
  id: air-cli
  parent: inference-router
  technology: .NET 11, Native AOT
description: Starts serving roles and runs client, monitor and tuning commands.
---

`air serve` can host the router, a protected ingress role or commissioned serving. Client verbs call inference and admin routes. `air config` validates TOML offline, `air top` reads state and ticket activity, and `air tune` plans and compares saved evidence offline or measures under an admitted lease.
