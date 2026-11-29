---
type: C4 Component
title: Engine runtime
status: stable
groma:
  id: engineruntime
  parent: arboreal-inferencerouter
  code:
    - scanner: csharp
      file: src/Arboreal.InferenceRouter/Engines/EngineRuntime.cs
    - scanner: csharp
      file: src/Arboreal.InferenceRouter/Engines/EngineRuntime.ManagedProfile.cs
    - scanner: csharp
      file: src/Arboreal.InferenceRouter/Engines/EngineRuntime.NativeObservation.cs
      symbol: EngineRuntime
    - scanner: csharp
      file: src/Arboreal.InferenceRouter/Engines/EngineRuntime.Quarantine.cs
    - scanner: csharp
      file: src/Arboreal.InferenceRouter/Engines/EngineRuntime.Reload.cs
    - scanner: csharp
      file: src/Arboreal.InferenceRouter/Prefix/PrefixTrie.cs
    - scanner: csharp
      file: src/Arboreal.InferenceRouter/Engines/EngineRuntime.HostLifecycle.cs
  group: Backend interfaces and lifecycle
description: Tracks one configured engine's capability and ordinary request transport.
---

Publishes model-bound health, window and slot observations. External engines serve current residents. Router-managed engines can use local lifecycle evidence for activation or adoption. Enrolled manager routes get readiness from their verified serving path.

Each engine indexes the prompt prefixes it has served so the scheduler can estimate reuse of that engine’s KV cache. Under enrollment, the runtime gives the physical owner the exact target and publication callbacks. Commit binds the newly resident route and clears the switch marker.

## Relationships

| Source | Target | Description | Technology |
| --- | --- | --- | --- |
| [src/Arboreal.InferenceRouter/Engines/EngineRuntime.cs](../../../../../../src/Arboreal.InferenceRouter/Engines/EngineRuntime.cs) | [src/Arboreal.InferenceRouter/Prefix/PrefixTrie.cs](../../../../../../src/Arboreal.InferenceRouter/Prefix/PrefixTrie.cs) | Indexes prompt prefixes | in-process call |
| [src/Arboreal.InferenceRouter/Engines/EngineRuntime.cs](../../../../../../src/Arboreal.InferenceRouter/Engines/EngineRuntime.cs) | [src/Arboreal.InferenceRouter/Config/RouterConfig.cs](../../../../../../src/Arboreal.InferenceRouter/Config/RouterConfig.cs) | Uses engine definitions | in-process call |
| [src/Arboreal.InferenceRouter/Engines/EngineRuntime.cs](../../../../../../src/Arboreal.InferenceRouter/Engines/EngineRuntime.cs) | [src/Arboreal.InferenceRouter/Events/RouterEvent.cs](../../../../../../src/Arboreal.InferenceRouter/Events/RouterEvent.cs) | Records engine state | in-process call |
| [src/Arboreal.InferenceRouter/Engines/EngineRuntime.cs](../../../../../../src/Arboreal.InferenceRouter/Engines/EngineRuntime.cs) | [inference-engine](../../../../../externals/inference-engine.md) | Runs completions | HTTP |
| [src/Arboreal.InferenceRouter/Engines/EngineRuntime.cs](../../../../../../src/Arboreal.InferenceRouter/Engines/EngineRuntime.cs) | [src/Arboreal.InferenceRouter/Priority/ThreadPriority.cs](../../../../../../src/Arboreal.InferenceRouter/Priority/ThreadPriority.cs) | Priority applied upstream | no direct use; queued ticket order |
| [src/Arboreal.InferenceRouter/Engines/EngineRuntime.cs](../../../../../../src/Arboreal.InferenceRouter/Engines/EngineRuntime.cs) | [src/Arboreal.InferenceRouter/Engines/Lifecycle/EngineLifecycleCoordinator.cs](../../../../../../src/Arboreal.InferenceRouter/Engines/Lifecycle/EngineLifecycleCoordinator.cs) | Coordinates local lifecycle | In-process call |
| [src/Arboreal.InferenceRouter/Engines/EngineRuntime.cs](../../../../../../src/Arboreal.InferenceRouter/Engines/EngineRuntime.cs) | [model-loader](../../../../../externals/model-loader.md) | Delegates the selected switch | Via the lifecycle provider |
| [src/Arboreal.InferenceRouter/Engines/EngineRuntime.cs](../../../../../../src/Arboreal.InferenceRouter/Engines/EngineRuntime.cs) | [src/Arboreal.InferenceRouter/Engines/OwnedPrivateTransport.cs](../../../../../../src/Arboreal.InferenceRouter/Engines/OwnedPrivateTransport.cs) | Constrains enrolled private sends | HTTP handler composition |
| [src/Arboreal.InferenceRouter/Engines/EngineRuntime.cs](../../../../../../src/Arboreal.InferenceRouter/Engines/EngineRuntime.cs) | [src/Arboreal.InferenceRouter/Scheduling/SwitchAttemptHistory.cs](../../../../../../src/Arboreal.InferenceRouter/Scheduling/SwitchAttemptHistory.cs) | Records measured switch outcomes | In-process event history |
