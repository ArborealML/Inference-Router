---
type: C4 Component
title: Router monitoring client
status: stable
groma:
  id: routermonitor
  parent: arboreal-inferencerouter
  code:
    - scanner: csharp
      file: src/Arboreal.InferenceRouter/Monitoring/RouterMonitor.cs
    - scanner: csharp
      file: src/Arboreal.InferenceRouter/Monitoring/MonitorEventReader.cs
      symbol: MonitorEventReader
  group: Operator and Tune
description: Combines status and event reads into a bounded terminal-monitor snapshot.
---
