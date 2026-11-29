---
type: C4 Component
title: Docker successor worker
status: stable
groma:
  id: enrolleddockersuccessorworker
  parent: arboreal-inferencerouter
  code:
    - scanner: csharp
      file: src/Arboreal.InferenceRouter/Engines/Lifecycle/EnrolledDockerSuccessorWorker.cs
    - scanner: csharp
      file: src/Arboreal.InferenceRouter/Engines/Lifecycle/DockerLifecycleProvider.SuccessorCensus.cs
    - scanner: csharp
      file: src/Arboreal.InferenceRouter/Engines/Lifecycle/DockerLifecycleProvider.SuccessorIngress.cs
    - scanner: csharp
      file: src/Arboreal.InferenceRouter/Engines/Lifecycle/EnrolledSuccessor.cs
    - scanner: csharp
      file: src/Arboreal.InferenceRouter/Engines/Lifecycle/EnrolledSuccessorFileJournal.cs
  group: Commissioning and evidence
description: Applies the approved successor only after a conclusive incumbent stop and vacancy proof.
---

The successor journal records frozen intent and exact effects against the independent operation head.

## Relationships

| Source | Target | Description | Technology |
| --- | --- | --- | --- |
| [src/Arboreal.InferenceRouter/Engines/Lifecycle/EnrolledDockerSuccessorWorker.cs](../../../../../../src/Arboreal.InferenceRouter/Engines/Lifecycle/EnrolledDockerSuccessorWorker.cs) | [src/Arboreal.InferenceRouter/Config/EnrolledCatalog.cs](../../../../../../src/Arboreal.InferenceRouter/Config/EnrolledCatalog.cs) | Limits effects to approved recipes | Frozen catalog commitments |
