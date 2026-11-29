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

Checks the exact DeepSeek text renderer and template, positive output allowance and observed window and slots. The count qualifies the same projected request bytes that AIR sends to inference. The resident evidence must still be current at handoff.

The preview supports enrolled Maya loopback endpoints, including local router-managed Docker with a configured lifecycle group, a pinned image and verified residency. It excludes routes owned by local commissioned managers or remote host managers, journal-fenced writers and metered providers.

## Relationships

| Source | Target | Description | Technology |
| --- | --- | --- | --- |
| [src/Arboreal.InferenceRouter/Engines/MayaContextFit.cs](../../../../../../src/Arboreal.InferenceRouter/Engines/MayaContextFit.cs) | [inference-engine](../../../../../externals/inference-engine.md) | Checks rendered count | Enrolled loopback HTTP |
