---
type: C4 Component
title: First-resident lifecycle
status: stable
groma:
  id: cataloginitiallaunch
  parent: arboreal-inferencerouter
  code:
    - scanner: csharp
      file: src/Arboreal.InferenceRouter/Engines/Lifecycle/CatalogInitialLaunch.cs
      symbol: CatalogInitialLaunch
    - scanner: csharp
      file: src/Arboreal.InferenceRouter/Engines/Lifecycle/CatalogInitialLaunchEvidence.cs
    - scanner: csharp
      file: src/Arboreal.InferenceRouter/Engines/Lifecycle/DockerLifecycleProvider.CatalogInitial.cs
      symbol: DockerLifecycleProvider
    - scanner: csharp
      file: src/Arboreal.InferenceRouter/Engines/Lifecycle/DockerLifecycleProvider.SupervisedCommands.cs
    - scanner: csharp
      file: src/Arboreal.InferenceRouter/Engines/Lifecycle/SupervisedInitialLaunch.cs
    - scanner: csharp
      file: src/Arboreal.InferenceRouter/Engines/Lifecycle/SupervisedLaunchEvidence.cs
    - scanner: csharp
      file: src/Arboreal.InferenceRouter/Engines/Lifecycle/SupervisedLaunchJournal.cs
  group: Commissioning and evidence
description: Activates one approved recipe on a separately verified vacant domain.
---

Persists the exact initial operation and reads back create and start before attaching the first serving generation.

The supervised path carries its own independently anchored intent and launch evidence.
