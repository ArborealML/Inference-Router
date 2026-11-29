---
type: C4 Component
title: Docker recipe compiler
status: stable
groma:
  id: dockertargetplans
  parent: arboreal-inferencerouter
  code:
    - scanner: csharp
      file: src/Arboreal.InferenceRouter/Config/DockerTargetPlans.cs
    - scanner: csharp
      file: src/Arboreal.InferenceRouter/Config/DockerContainerPolicy.cs
      symbol: DockerContainerPolicy
    - scanner: csharp
      file: src/Arboreal.InferenceRouter/Config/DockerLaunchResources.cs
    - scanner: csharp
      file: src/Arboreal.InferenceRouter/Config/DockerResourcesDto.cs
    - scanner: csharp
      file: src/Arboreal.InferenceRouter/Config/DockerTargetPlans.ContainerPolicy.cs
      symbol: DockerTargetPlans
    - scanner: csharp
      file: src/Arboreal.InferenceRouter/Config/DockerTargetPlans.Gpu.cs
      symbol: DockerTargetPlans
    - scanner: csharp
      file: src/Arboreal.InferenceRouter/Config/DockerTargetPlans.Resources.cs
      symbol: DockerTargetPlans
    - scanner: csharp
      file: src/Arboreal.InferenceRouter/Config/DockerTargetPlans.Toml.cs
      symbol: DockerTargetPlans
  group: Backend interfaces and lifecycle
description: Compiles exact serving-profile launch plans from validated configuration.
---

Binds the chosen tier to launch image, command, environment, device mapping, resources and container settings.
