---
id: TASK-272
title: End the resident tool preference when its Pi run finishes or is cancelled
status: Done
assignee:
  - '@gpt-6.2-astra'
created_date: '2026-12-04T02:45:00Z'
updated_date: '2026-12-04T03:49:00Z'
labels: []
milestone: m-5
dependencies: []
modified_files:
  - README.md
  - SPEC.md
  - src/Arboreal.InferenceRouter.Server/ServerApp.PiToolRuns.cs
  - src/Arboreal.InferenceRouter.Server/ServerApp.cs
  - src/Arboreal.InferenceRouter/Queue/ModelQueue.cs
  - src/Arboreal.InferenceRouter/RouterCore.Admission.cs
  - src/Arboreal.InferenceRouter/RouterCore.PiToolRuns.cs
  - src/Arboreal.InferenceRouter/RouterCore.ToolContinuations.cs
  - src/Arboreal.InferenceRouter/Threading/RouterThread.cs
  - tests/Arboreal.InferenceRouter.Tests/LocalLifecycleGroupTests.PiToolRuns.cs
  - tools/pi-air/README.md
  - tools/pi-air/index.mjs
  - tools/pi-air/sensitivity.mjs
  - tools/pi-air/test_turn_selection.py
  - tools/pi-air/turn-fixture.mjs
priority: high
ordinal: 271000
---

## Description

<!-- SECTION:DESCRIPTION:BEGIN -->
A finished agent run releases its scheduling preference on the same wake while the physical ticket keeps its normal lifecycle.
<!-- SECTION:DESCRIPTION:END -->

## Acceptance Criteria
<!-- AC:BEGIN -->
- [x] #1 Retries and tool returns retain the run ID while fresh prompts and child runs are isolated.
- [x] #2 Cancellation during a held tool and normal settlement clear only the matching run before the next scheduling tick.
- [x] #3 Duplicate, stale, unauthorized and cleanup-racing end signals preserve correct ownership. Clients without a run ID retain existing behavior.
<!-- AC:END -->

## Implementation Plan

<!-- SECTION:PLAN:BEGIN -->
Pin the optional wire contract and actual Pi abort boundary. Bind the signal to the originating run, invalidate under the admission gate and wake. Test with frozen time and real Pi RPC. Review and qualify before integration.
<!-- SECTION:PLAN:END -->

## Implementation Notes

<!-- SECTION:NOTES:BEGIN -->
Merged in [the Pi run-end change](https://github.com/ArborealML/Inference-Router/pull/221). The independent loopback HTTP/SSE check passed all six cases. Seven Pi RPC tests covered tool cancellation, retry identity, fresh user turns and isolated children. The final 88 Release checks passed, including stale and duplicate ends, cleanup races, scoping, fallback and physical release. The [Linux CI run](https://github.com/ArborealML/Inference-Router/actions/runs/47260124920) passed the full suite, native build and isolated executable checks. The fixture waits for physical release before simulating new contention. The live measurement window is a separate owner decision.
<!-- SECTION:NOTES:END -->
