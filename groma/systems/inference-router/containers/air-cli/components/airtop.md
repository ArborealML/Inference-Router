---
type: C4 Component
title: Terminal monitor
status: stable
groma:
  id: airtop
  parent: air-cli
  code:
    - scanner: csharp
      file: src/Arboreal.InferenceRouter.Cli/AirTop.cs
      symbol: AirTop
    - scanner: csharp
      file: src/Arboreal.InferenceRouter.Cli/TopScreen.cs
  group: Serve and observe
description: Displays engine, queue and selected ticket state from admin reads and events.
---

`air top` renders read-only gauge and activity views. It marks stale status and event-history gaps and follows a selected ticket through reconnects.

## Relationships

| Source | Target | Description | Technology |
| --- | --- | --- | --- |
| [src/Arboreal.InferenceRouter.Cli/AirTop.cs](../../../../../../src/Arboreal.InferenceRouter.Cli/AirTop.cs) | [src/Arboreal.InferenceRouter/Monitoring/RouterMonitor.cs](../../../../../../src/Arboreal.InferenceRouter/Monitoring/RouterMonitor.cs) | Reads operator monitoring state | In-process monitoring client |
