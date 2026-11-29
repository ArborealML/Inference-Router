---
type: C4 Component
title: Supervised launch transaction
status: stable
groma:
  id: supervisedinitiallaunch
  parent: arboreal-inferencerouter
  code:
    - scanner: csharp
      file: src/Arboreal.InferenceRouter/Engines/Lifecycle/SupervisedInitialLaunch.cs
    - scanner: csharp
      file: src/Arboreal.InferenceRouter/Engines/Lifecycle/DockerLifecycleProvider.SupervisedCommands.cs
    - scanner: csharp
      file: src/Arboreal.InferenceRouter/Engines/Lifecycle/SupervisedLaunchEvidence.cs
    - scanner: csharp
      file: src/Arboreal.InferenceRouter/Engines/Lifecycle/SupervisedLaunchJournal.cs
  group: Commissioning
description: Tracks the earlier supervised initial launch paths and their independently anchored evidence.
---
