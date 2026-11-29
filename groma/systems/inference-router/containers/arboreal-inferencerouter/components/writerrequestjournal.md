---
type: C4 Component
title: Protected writer recovery journal
status: stable
groma:
  id: writerrequestjournal
  parent: arboreal-inferencerouter
  code:
    - scanner: csharp
      file: src/Arboreal.InferenceRouter/WriterRequestJournal.cs
    - scanner: csharp
      file: src/Arboreal.InferenceRouter/RouterCore.WriterRecovery.cs
      symbol: RouterCore
  group: Request admission and policy
description: Anchors original ticket outcomes and exact possible effects across writer replacement.
---

Persists scoped admission, lifecycle events and terminal state without storing prompt or response bodies. Replacement reconciles the original offers and keeps unresolved physical liability attached to their exact destination.
