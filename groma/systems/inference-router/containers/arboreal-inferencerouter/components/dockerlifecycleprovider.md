---
type: C4 Component
title: Native Docker lifecycle provider
status: stable
groma:
  id: dockerlifecycleprovider
  parent: arboreal-inferencerouter
  code:
    - scanner: csharp
      file: src/Arboreal.InferenceRouter/Engines/Lifecycle/DockerLifecycleProvider.cs
      symbol: DockerLifecycleProvider
    - scanner: csharp
      file: src/Arboreal.InferenceRouter/Engines/Lifecycle/DockerLifecycleProvider.Adoption.cs
    - scanner: csharp
      file: src/Arboreal.InferenceRouter/Engines/Lifecycle/DockerLifecycleProvider.Diagnostics.cs
    - scanner: csharp
      file: src/Arboreal.InferenceRouter/Engines/Lifecycle/DockerLifecycleProvider.LocalRecovery.cs
      symbol: DockerLifecycleProvider
    - scanner: csharp
      file: src/Arboreal.InferenceRouter/Engines/Lifecycle/DockerLifecycleProvider.Observation.cs
    - scanner: csharp
      file: src/Arboreal.InferenceRouter/Engines/Lifecycle/DockerOutputReader.cs
      symbol: DockerOutputReader
    - scanner: csharp
      file: src/Arboreal.InferenceRouter/Engines/Lifecycle/VllmProcessReader.cs
    - scanner: csharp
      file: src/Arboreal.InferenceRouter/Engines/Lifecycle/DockerDto.cs
  group: Backend interfaces and lifecycle
description: Observes and mutates only eligible engine containers on the configured daemon.
---

Uses the pinned Engine API with bounded calls. It verifies exact ownership and launch settings for adoption, readiness, diagnostics and selective recovery. It uses images already present on the daemon.

The provider sends and reads explicit, casing-pinned Docker wire DTOs through a source-generated JSON context.

## Relationships

| Source | Target | Description | Technology |
| --- | --- | --- | --- |
| [src/Arboreal.InferenceRouter/Engines/Lifecycle/DockerLifecycleProvider.cs](../../../../../../src/Arboreal.InferenceRouter/Engines/Lifecycle/DockerLifecycleProvider.cs) | [docker-engine](../../../../../externals/docker-engine.md) | Manages eligible containers | Docker Engine API |
| [src/Arboreal.InferenceRouter/Engines/Lifecycle/DockerLifecycleProvider.cs](../../../../../../src/Arboreal.InferenceRouter/Engines/Lifecycle/DockerLifecycleProvider.cs) | [src/Arboreal.InferenceRouter/Config/DockerTargetPlans.cs](../../../../../../src/Arboreal.InferenceRouter/Config/DockerTargetPlans.cs) | Expands exact launch arguments | Target template expansion |
