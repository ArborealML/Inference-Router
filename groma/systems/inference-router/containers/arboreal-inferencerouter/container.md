---
type: C4 Container
title: Shared router library
description: Routing, lifecycle, transport, and admission code embedded in the AIR executables.
status: draft
groma:
  id: arboreal-inferencerouter
  parent: inference-router
  technology: .NET 11
---

The router, CLI and authority executables use the library in-process. It provides per-model queues, scheduling, engine observations, protected admission and request delivery, plus the protocols and storage primitives for commissioned host authority. Each executable composes the portions it needs.
