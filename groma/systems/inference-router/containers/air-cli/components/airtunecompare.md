---
type: C4 Component
title: Tuning evidence comparison
status: stable
groma:
  id: airtunecompare
  parent: air-cli
  code:
    - scanner: csharp
      file: src/Arboreal.InferenceRouter.Cli/AirTuneCompare.cs
      symbol: AirTuneCompare
  group: Tune workloads and evidence
description: Compares saved throughput at matching tested concurrency.
---

Reads standalone short-grid summaries or supported singleton artifacts. It reports failed, untested and incomparable levels alongside observational deltas.
