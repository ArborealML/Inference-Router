---
id: TASK-273
title: Retain comparable physical switch and first useful work timings
status: Done
assignee:
  - '@gpt-6.2-astra'
created_date: '2026-12-04T02:45:00Z'
updated_date: '2026-12-04T03:51:00Z'
labels: []
milestone: m-5
dependencies: []
modified_files:
  - README.md
  - SPEC.md
  - src/Arboreal.InferenceRouter/Config/ConfigDto.cs
  - src/Arboreal.InferenceRouter/Config/RouterConfig.cs
  - src/Arboreal.InferenceRouter/Config/RouterConfigLoader.cs
  - src/Arboreal.InferenceRouter/Engines/EngineRuntime.cs
  - src/Arboreal.InferenceRouter/Queue/ModelQueue.cs
  - src/Arboreal.InferenceRouter/RouterCore.Admission.cs
  - src/Arboreal.InferenceRouter/RouterCore.PhysicalTiming.cs
  - src/Arboreal.InferenceRouter/RouterCore.PiToolRuns.cs
  - src/Arboreal.InferenceRouter/RouterCore.Reload.cs
  - src/Arboreal.InferenceRouter/RouterCore.StreamRelay.cs
  - src/Arboreal.InferenceRouter/RouterCore.ToolContinuations.cs
  - src/Arboreal.InferenceRouter/RouterCore.cs
  - src/Arboreal.InferenceRouter/Scheduling/InferenceWorkEvidence.cs
  - src/Arboreal.InferenceRouter/Scheduling/LocalLifecycleGroup.Timing.cs
  - src/Arboreal.InferenceRouter/Scheduling/LocalLifecycleGroup.cs
  - src/Arboreal.InferenceRouter/Scheduling/PhysicalTimingHistory.cs
  - src/Arboreal.InferenceRouter/Scheduling/SwitchAttemptHistory.cs
  - src/Arboreal.InferenceRouter/SemanticStreamObserver.cs
  - src/Arboreal.InferenceRouter/Threading/HttpStreamDelivery.cs
  - src/Arboreal.InferenceRouter/Threading/RouterThread.cs
  - tests/Arboreal.InferenceRouter.Tests/ConfigLoaderTests.cs
  - >-
    tests/Arboreal.InferenceRouter.Tests/LocalLifecycleGroupTests.PhysicalTiming.PiRuns.cs
  - >-
    tests/Arboreal.InferenceRouter.Tests/LocalLifecycleGroupTests.PhysicalTiming.cs
  - tests/Arboreal.InferenceRouter.Tests/PhysicalTimingHistoryTests.cs
priority: high
ordinal: 272000
---

## Description

<!-- SECTION:DESCRIPTION:BEGIN -->
Correlate the physical group drain and target startup with observed useful work, and measure how long a tool takes to return.
<!-- SECTION:DESCRIPTION:END -->

## Acceptance Criteria
<!-- AC:BEGIN -->
- [x] #1 An outgoing sibling stop and incoming verified startup appear exactly once in one correlated transition.
- [x] #2 First forward, observed prefill, first semantic output and completion preserve unknown or failed outcomes.
- [x] #3 Bounded numeric history survives restart with compatible configuration and discards incompatible samples. Tool return and observed reused tokens are attributable.
<!-- AC:END -->

## Implementation Plan

<!-- SECTION:PLAN:BEGIN -->
Extend existing measurement hooks, retain bounded off-path summaries and exercise cold, warm, aborted and restarted fixtures.
<!-- SECTION:PLAN:END -->

## Implementation Notes

<!-- SECTION:NOTES:BEGIN -->
Merged in [physical switch and useful-work measurements](https://github.com/ArborealML/Inference-Router/pull/222). All 379 focused Release checks passed, including the full interval from group intent through preflight, sibling stop and verified readiness, stream backpressure, missing measurements, compatible restart, bounded eviction and Pi run attribution. [Hosted CI](https://github.com/ArborealML/Inference-Router/actions/runs/47260453371) passed the full suite, native build and stock executable checks. The earlier nullable lookup and fixture call-signature build failures were corrected. Measurements used fake backends. Hardware results require an approved window.
<!-- SECTION:NOTES:END -->
