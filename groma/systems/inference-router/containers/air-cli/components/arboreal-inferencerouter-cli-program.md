---
type: C4 Component
title: CLI command dispatch
status: stable
groma:
  id: arboreal-inferencerouter-cli-program
  parent: air-cli
  code:
    - scanner: csharp
      file: src/Arboreal.InferenceRouter.Cli/Program.cs
      symbol: Program
    - scanner: csharp
      file: src/Arboreal.InferenceRouter.Cli/CliOutput.cs
    - scanner: csharp
      file: src/Arboreal.InferenceRouter.Cli/ShellCompletion.cs
  group: Serve and observe
description: Parses options and dispatches AIR subcommands.
---

Reads local configuration for serving and offline validation. Client verbs use the selected listener and present human-readable results or the requested JSON output.

Shell completion offers command, engine and model candidates from the applied catalog or offline configuration.

## Relationships

| Source | Target | Description | Technology |
| --- | --- | --- | --- |
| [src/Arboreal.InferenceRouter.Cli/Program.cs](../../../../../../src/Arboreal.InferenceRouter.Cli/Program.cs) | [src/Arboreal.InferenceRouter.Server/ServerApp.cs](../../../../../../src/Arboreal.InferenceRouter.Server/ServerApp.cs) | Hosts, and drives over HTTP | in-process call; HTTP |
| [src/Arboreal.InferenceRouter.Cli/Program.cs](../../../../../../src/Arboreal.InferenceRouter.Cli/Program.cs) | [src/Arboreal.InferenceRouter/Config/RouterConfigLoader.cs](../../../../../../src/Arboreal.InferenceRouter/Config/RouterConfigLoader.cs) | Validates config files | file read |
| [src/Arboreal.InferenceRouter.Cli/Program.cs](../../../../../../src/Arboreal.InferenceRouter.Cli/Program.cs) | [src/Arboreal.InferenceRouter.Cli/AirTuneRun.cs](../../../../../../src/Arboreal.InferenceRouter.Cli/AirTuneRun.cs) | Starts a tuning run | In-process call |
