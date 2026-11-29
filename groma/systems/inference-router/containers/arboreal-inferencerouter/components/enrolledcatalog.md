---
type: C4 Component
title: Enrolled recipe catalog
status: stable
groma:
  id: enrolledcatalog
  parent: arboreal-inferencerouter
  code:
    - scanner: csharp
      file: src/Arboreal.InferenceRouter/Config/EnrolledCatalog.cs
    - scanner: csharp
      file: src/Arboreal.InferenceRouter/Config/EnrolledPairTopology.cs
  group: Commissioning and evidence
description: Checks approved engine, model and profile commitments before commissioned placement.
---
