---
type: C4 Container
title: Operation-head service
status: stable
groma:
  id: air-operation-head
  parent: inference-router
  technology: Native AOT, Unix socket
description: Anchors operation and broker revisions under separate authority.
---

The Linux service listens on a protected Unix socket and persists the exact revision and digest of a committed operation or serving snapshot. The writer or host manager reads and conditionally advances its scoped head.
