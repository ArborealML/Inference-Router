---
id: TASK-272
title: End the resident tool preference when its Pi run finishes or is cancelled
status: Testing
assignee:
  - '@gpt-6.2-sol-scheduling'
created_date: '2026-12-04T02:45:00Z'
updated_date: '2026-12-04T03:33:00Z'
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
- [ ] #1 Retries and tool returns retain the run ID while fresh prompts and child runs are isolated.
- [ ] #2 Cancellation during a held tool and normal settlement clear only the matching run before the next scheduling tick.
- [ ] #3 Duplicate, stale, unauthorized and cleanup-racing end signals preserve correct ownership. Clients without a run ID retain existing behavior.
<!-- AC:END -->

## Implementation Plan

<!-- SECTION:PLAN:BEGIN -->
Pin the optional wire contract and actual Pi abort boundary. Bind the signal to the originating run, invalidate under the admission gate and wake. Test with frozen time and real Pi RPC. Review and qualify before integration.
<!-- SECTION:PLAN:END -->

## Implementation Notes

<!-- SECTION:NOTES:BEGIN -->
Independent design review found an end-before-bind race. Register a bounded opaque handle before first dispatch. Ending a handle clears a matching offer and prevents a later cleanup or stale request from restoring it. Retain thread, transcript and lineage checks.

Pinned run-ended candidate passed the independent real Pi RPC fixture for tool cancellation, registration races, retry reuse, child isolation and queued same-model supersession. Kestrel and physical-dispatch checks are running. The candidate is in independent code review.

The first [CI build](https://github.com/ArborealML/Inference-Router/actions/runs/47256455012) at 5c0fe13d failed CA1068 in the run fixture because its cancellation parameter preceded another argument. The correction moves that parameter last. The replacement build and focused run tests verify it.

The corrected product passed [full Linux CI and native AOT](https://github.com/ArborealML/Inference-Router/actions/runs/47257646780). Scope tests verified all 15 run-end cases and seven real Pi loopback cases. One pre-existing handoff fixture raced physical release. It reproduced in isolation. The test-only barrier waits for physical release before contention and preserves its timeout and assertions.
<!-- SECTION:NOTES:END -->
