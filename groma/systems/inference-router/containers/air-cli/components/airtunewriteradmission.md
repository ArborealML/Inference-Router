---
type: C4 Component
title: Protected tuning client
status: stable
groma:
  id: airtunewriteradmission
  parent: air-cli
  code:
    - scanner: csharp
      file: src/Arboreal.InferenceRouter.Cli/AirTuneWriterAdmission.cs
  group: Tune workloads and evidence
description: Requests a singleton tuning lease from a directly enrolled writer.
---

Uses a provisioned direct HTTPS origin, pinned certificate and scoped proof. The CLI measures through the lease. Progressive qualification uses the injected controlled admission path.

## Relationships

| Source | Target | Description | Technology |
| --- | --- | --- | --- |
| [src/Arboreal.InferenceRouter.Cli/AirTuneWriterAdmission.cs](../../../../../../src/Arboreal.InferenceRouter.Cli/AirTuneWriterAdmission.cs) | [src/Arboreal.InferenceRouter.Server/ServerApp.Tuning.cs](../../../../../../src/Arboreal.InferenceRouter.Server/ServerApp.Tuning.cs) | Requests scoped tuning | Pinned direct HTTPS |
