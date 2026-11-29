---
type: C4 Component
title: Configuration compiler
status: stable
groma:
  id: routerconfigloader
  parent: arboreal-inferencerouter
  code:
    - scanner: csharp
      file: src/Arboreal.InferenceRouter/Config/RouterConfigLoader.cs
      symbol: RouterConfigLoader
    - scanner: csharp
      file: src/Arboreal.InferenceRouter/Config/ConfigDto.cs
    - scanner: csharp
      file: src/Arboreal.InferenceRouter/Config/RouterConfig.cs
    - scanner: csharp
      file: src/Arboreal.InferenceRouter/Config/ReloadConfiguration.cs
  group: Configuration and transport contracts
description: Compiles TOML into validated router, engine and policy settings.
---

Reads an explicit or default path through source-generated binding. Both startup and supported reload use validation. The config command runs it offline.

Source-generated TOML binds only declared DTO properties and compiles them into the validated, immutable domain model. Each published generation includes engine definitions, serving recipes, probes, defaults and scheduler limits. Accepted work keeps its captured generation. An authenticated reload validates catalog and configuration compatibility before publishing a next generation.

## Relationships

| Source | Target | Description | Technology |
| --- | --- | --- | --- |
| [src/Arboreal.InferenceRouter/Config/RouterConfigLoader.cs](../../../../../../src/Arboreal.InferenceRouter/Config/RouterConfigLoader.cs) | [src/Arboreal.InferenceRouter/Config/ConfigDto.cs](../../../../../../src/Arboreal.InferenceRouter/Config/ConfigDto.cs) | Deserializes TOML | source-generated TOML binding |
| [src/Arboreal.InferenceRouter/Config/RouterConfigLoader.cs](../../../../../../src/Arboreal.InferenceRouter/Config/RouterConfigLoader.cs) | [src/Arboreal.InferenceRouter/Config/RouterConfig.cs](../../../../../../src/Arboreal.InferenceRouter/Config/RouterConfig.cs) | Builds startup config | in-process call |
