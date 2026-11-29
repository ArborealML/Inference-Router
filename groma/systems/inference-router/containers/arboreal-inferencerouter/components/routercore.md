---
type: C4 Component
title: Ticket and dispatch owner
status: stable
groma:
  id: routercore
  parent: arboreal-inferencerouter
  code:
    - scanner: csharp
      file: src/Arboreal.InferenceRouter/RouterCore.cs
    - scanner: csharp
      file: src/Arboreal.InferenceRouter/Scheduling/DispatchWake.cs
      symbol: DispatchWake
    - scanner: csharp
      file: src/Arboreal.InferenceRouter/Scheduling/ExactTicketAdmission.cs
    - scanner: csharp
      file: src/Arboreal.InferenceRouter/RouterCore.Admission.cs
    - scanner: csharp
      file: src/Arboreal.InferenceRouter/RouterCore.DispatchDiagnostics.cs
    - scanner: csharp
      file: src/Arboreal.InferenceRouter/RouterCore.Reload.cs
    - scanner: csharp
      file: src/Arboreal.InferenceRouter/Scheduling/CapabilityScan.cs
  group: Queue and placement
description: Owns admission, per-model queues, dispatch, and ticket outcomes.
---

Resolves model and thread identity, applies queue limits and routes eligible requests using current evidence. Selection can reuse a fitting resident, start a local switch, or offer activation and then dispatch to an enrolled manager. The writer owns the original ticket, including for forwarded callers. Dispatch also tracks which resource is held until cleanup finishes.

Admission rejects an impossible model only on stable, conclusive capability evidence. The scan takes one immutable snapshot per engine, retries once if observations change, and lets uncertainty or an in-flight switch wait. A conclusive refusal still requires ownership of the ticket.

## Relationships

| Source | Target | Description | Technology |
| --- | --- | --- | --- |
| [src/Arboreal.InferenceRouter/RouterCore.cs](../../../../../../src/Arboreal.InferenceRouter/RouterCore.cs) | [src/Arboreal.InferenceRouter/Queue/ModelQueue.cs](../../../../../../src/Arboreal.InferenceRouter/Queue/ModelQueue.cs) | Queues tickets | in-process call |
| [src/Arboreal.InferenceRouter/RouterCore.cs](../../../../../../src/Arboreal.InferenceRouter/RouterCore.cs) | [src/Arboreal.InferenceRouter/Scheduling/PrefixAwareScheduler.cs](../../../../../../src/Arboreal.InferenceRouter/Scheduling/PrefixAwareScheduler.cs) | Selects engines | in-process call |
| [src/Arboreal.InferenceRouter/RouterCore.cs](../../../../../../src/Arboreal.InferenceRouter/RouterCore.cs) | [src/Arboreal.InferenceRouter/Engines/EngineRuntime.cs](../../../../../../src/Arboreal.InferenceRouter/Engines/EngineRuntime.cs) | Dispatches to engines | in-process call |
| [src/Arboreal.InferenceRouter/RouterCore.cs](../../../../../../src/Arboreal.InferenceRouter/RouterCore.cs) | [src/Arboreal.InferenceRouter/Events/RouterEvent.cs](../../../../../../src/Arboreal.InferenceRouter/Events/RouterEvent.cs) | Publishes events | in-process call |
| [src/Arboreal.InferenceRouter/RouterCore.cs](../../../../../../src/Arboreal.InferenceRouter/RouterCore.cs) | [src/Arboreal.InferenceRouter/Threading/RouterThread.cs](../../../../../../src/Arboreal.InferenceRouter/Threading/RouterThread.cs) | Tracks conversations | in-process call |
| [src/Arboreal.InferenceRouter/RouterCore.cs](../../../../../../src/Arboreal.InferenceRouter/RouterCore.cs) | [src/Arboreal.InferenceRouter/Config/RouterConfig.cs](../../../../../../src/Arboreal.InferenceRouter/Config/RouterConfig.cs) | Reads startup config | in-process call |
| [src/Arboreal.InferenceRouter/RouterCore.cs](../../../../../../src/Arboreal.InferenceRouter/RouterCore.cs) | [src/Arboreal.InferenceRouter/Config/RouterConfigLoader.cs](../../../../../../src/Arboreal.InferenceRouter/Config/RouterConfigLoader.cs) | Config built by this loader | startup composition |
| [src/Arboreal.InferenceRouter/RouterCore.cs](../../../../../../src/Arboreal.InferenceRouter/RouterCore.cs) | [src/Arboreal.InferenceRouter/Scheduling/InProcessHostManager.Remote.cs](../../../../../../src/Arboreal.InferenceRouter/Scheduling/InProcessHostManager.Remote.cs) | Consults enrolled placement | In-process call |
| [src/Arboreal.InferenceRouter/RouterCore.cs](../../../../../../src/Arboreal.InferenceRouter/RouterCore.cs) | [src/Arboreal.InferenceRouter/Engines/MayaContextFit.cs](../../../../../../src/Arboreal.InferenceRouter/Engines/MayaContextFit.cs) | Proves rendered fit | In-process call |
| [src/Arboreal.InferenceRouter/RouterCore.cs](../../../../../../src/Arboreal.InferenceRouter/RouterCore.cs) | [model-loader](../../../../../externals/model-loader.md) | Selects delegated targets | Via the engine runtime |
| [src/Arboreal.InferenceRouter/RouterCore.Admission.cs](../../../../../../src/Arboreal.InferenceRouter/RouterCore.Admission.cs) | [src/Arboreal.InferenceRouter/Threading/HttpStreamDelivery.cs](../../../../../../src/Arboreal.InferenceRouter/Threading/HttpStreamDelivery.cs) | Creates bounded stream delivery | In-process delivery |
