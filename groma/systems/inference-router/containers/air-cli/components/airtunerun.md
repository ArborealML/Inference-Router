---
type: C4 Component
title: Tuning run command
status: stable
groma:
  id: airtunerun
  parent: air-cli
  code:
    - scanner: csharp
      file: src/Arboreal.InferenceRouter.Cli/AirTuneRun.cs
    - scanner: csharp
      file: src/Arboreal.InferenceRouter.Cli/AirTuneRunEvidence.cs
    - scanner: csharp
      file: src/Arboreal.InferenceRouter.Cli/AirTunePromptFit.cs
  group: Tune workloads and evidence
description: Validates run inputs and publishes the result of the chosen measurement mode.
---

Resolves the configured recipe, host record and output file. It runs the singleton or progressive measurement and publishes a complete, immutable artifact with available evidence or the refusal.

## Relationships

| Source | Target | Description | Technology |
| --- | --- | --- | --- |
| [src/Arboreal.InferenceRouter.Cli/AirTuneRun.cs](../../../../../../src/Arboreal.InferenceRouter.Cli/AirTuneRun.cs) | [src/Arboreal.InferenceRouter.Cli/AirTuneWriterAdmission.cs](../../../../../../src/Arboreal.InferenceRouter.Cli/AirTuneWriterAdmission.cs) | Opens enrolled admission | In-process call |
