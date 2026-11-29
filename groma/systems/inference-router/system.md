---
type: C4 System
title: Arboreal Inference Router
status: stable
groma:
  id: inference-router
description: One OpenAI-compatible interface for configured inference engines.
---

The router owns the queue, priority, affinity and serving-profile selection for each ticket. Ordinary serving probes external engines and can manage local Docker groups or call a delegated selector. Protected serving can put the router writer and physical host managers in separate processes. The writer keeps the original ticket while each manager owns lifecycle and exact upstream use on its own enrolled domain. Direct and forwarded ingress can reach the same protected writer. The .NET processes ship Native AOT and use source-generated JSON and TOML.

[Architecture and serving contracts](../../../SPEC.md#4-architecture)
