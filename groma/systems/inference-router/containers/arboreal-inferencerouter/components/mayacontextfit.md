---
type: C4 Component
title: Maya rendered context proof
status: stable
groma:
  id: mayacontextfit
  parent: arboreal-inferencerouter
  code:
    - scanner: csharp
      file: src/Arboreal.InferenceRouter/Engines/MayaContextFit.cs
    - scanner: csharp
      file: src/Arboreal.InferenceRouter/RouterCore.NumericContext.cs
      symbol: RouterCore
  group: Request admission and policy
description: Qualifies the original text request against the current enrolled resident.
---

Checks the exact DeepSeek text renderer and template, positive output allowance and observed window and slots. The qualified count and byte-bound request must still be current at the inference handoff.

Numeric-floor admission checks the configured renderer, destination and capacity before selecting candidates. The preview excludes managed-host, journal-fenced and metered routes.

## Relationships

| Source | Target | Description | Technology |
| --- | --- | --- | --- |
| [src/Arboreal.InferenceRouter/Engines/MayaContextFit.cs](../../../../../../src/Arboreal.InferenceRouter/Engines/MayaContextFit.cs) | [inference-engine](../../../../../externals/inference-engine.md) | Checks rendered count | Enrolled loopback HTTP |
