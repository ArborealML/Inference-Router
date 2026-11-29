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
  group: Commissioning
description: Applies the approved successor only after a conclusive incumbent stop and vacancy proof.
---
