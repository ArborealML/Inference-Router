---
type: C4 Component
title: Tuning workload plan
status: stable
groma:
  id: airtuneworkloadplan
  parent: air-cli
  code:
    - scanner: csharp
      file: src/Arboreal.InferenceRouter.Cli/AirTuneWorkloadPlan.cs
    - scanner: csharp
      file: src/Arboreal.InferenceRouter.Cli/AirTuneTextGenerator.cs
      symbol: AirTuneTextGenerator
    - scanner: csharp
      file: src/Arboreal.InferenceRouter.Cli/AirTuneRecord.cs
  group: Tune workloads and evidence
description: Expands declared tiers into a deterministic offline measurement manifest.
---

Records exact corpus and body coordinates, configuration limits and candidate occupancy levels. The generator emits reproducible text inputs.
