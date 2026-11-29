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
  group: engine-access
description: Qualifies the original text request against the current enrolled resident.
---

Checks the exact DeepSeek text renderer and template, positive output allowance and observed window and slots. The qualified count and byte-bound request must still be current at the inference handoff.

## Relationships

| Source | Target | Description | Technology |
| --- | --- | --- | --- |
| [src/Arboreal.InferenceRouter/Engines/MayaContextFit.cs](../../../../../../src/Arboreal.InferenceRouter/Engines/MayaContextFit.cs) | [inference-engine](../../../../../externals/inference-engine.md) | Checks rendered count | Enrolled loopback HTTP |
