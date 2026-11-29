---
type: C4 Component
title: Serving-route scheduler
status: stable
groma:
  id: prefixawarescheduler
  parent: arboreal-inferencerouter
  code:
    - scanner: csharp
      file: src/Arboreal.InferenceRouter/Scheduling/PrefixAwareScheduler.cs
  group: Queue and placement
description: Ranks eligible engines using priority, capacity and prompt-prefix affinity.
---

Uses the captured configuration and current capability snapshot. It evaluates named recipes or context demand and can consider independently eligible routes when a preferred route is busy.

## Relationships

| Source | Target | Description | Technology |
| --- | --- | --- | --- |
| [src/Arboreal.InferenceRouter/Scheduling/PrefixAwareScheduler.cs](../../../../../../src/Arboreal.InferenceRouter/Scheduling/PrefixAwareScheduler.cs) | [src/Arboreal.InferenceRouter/Prefix/PrefixTrie.cs](../../../../../../src/Arboreal.InferenceRouter/Prefix/PrefixTrie.cs) | Ranks by matched prefix | value from the engine runtime's trie |
