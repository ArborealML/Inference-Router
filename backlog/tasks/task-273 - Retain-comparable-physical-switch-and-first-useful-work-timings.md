---
id: TASK-273
title: Retain comparable physical switch and first useful work timings
status: Testing
assignee:
  - '@gpt-6.2-sol-lifecycle'
created_date: '2026-12-04T02:45:00Z'
updated_date: '2026-12-04T03:35:00Z'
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
- [ ] #1 An outgoing sibling stop and incoming verified startup appear exactly once in one correlated transition.
- [ ] #2 First forward, observed prefill, first semantic output and completion preserve unknown or failed outcomes.
- [ ] #3 Bounded numeric history survives restart with compatible configuration and discards incompatible samples. Tool return and observed reused tokens are attributable.
<!-- AC:END -->

## Implementation Plan

<!-- SECTION:PLAN:BEGIN -->
Extend existing measurement hooks, retain bounded off-path summaries and exercise cold, warm, aborted and restarted fixtures.
<!-- SECTION:PLAN:END -->

## Implementation Notes

<!-- SECTION:NOTES:BEGIN -->
Design review requires correlation to the first invocation, detection of semantic output and numerical durations across restarts. Store censored tool intervals separately from observed returns.

Physical measurement is integrated for focused tests. Review added group intent-to-ready time, relay backpressure, legacy lineage and Pi-run censoring. The [CI build](https://github.com/ArborealML/Inference-Router/actions/runs/47259187641) at 8679c327 found CS8604 in the tool sample removal path. The lifecycle implementer added an explicit dictionary check. Verify the focused measurement cases and corrected build.

The subsequent [CI build](https://github.com/ArborealML/Inference-Router/actions/runs/47259677877) at 10ead777 exposed CS7036 in four Pi timing fixture calls after the helper signature changed. The lifecycle implementer corrected all four. Qualify the combined run and timing suite on the updated branch.
<!-- SECTION:NOTES:END -->
