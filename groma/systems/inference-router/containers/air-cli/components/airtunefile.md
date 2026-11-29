---
type: C4 Component
title: Tuning artifact I/O
status: stable
groma:
  id: airtunefile
  parent: air-cli
  code:
    - scanner: csharp
      file: src/Arboreal.InferenceRouter.Cli/AirTuneFile.cs
  group: Tune workloads and evidence
description: Checks file admission and publishes complete measurement artifacts.
---

Uses Linux file admission and atomic creation to preserve existing output and report when crash durability is unconfirmed.
