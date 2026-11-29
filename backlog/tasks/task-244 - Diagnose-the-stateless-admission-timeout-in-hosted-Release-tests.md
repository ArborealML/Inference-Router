---
id: TASK-244
title: Diagnose the stateless admission timeout in hosted Release tests
status: Done
assignee:
  - '@gpt-6.2-sol-lifecycle'
created_date: '2026-11-29T03:43:00Z'
labels: []
dependencies: []
priority: high
ordinal: 243000
---

## Description

<!-- SECTION:DESCRIPTION:BEGIN -->
The hosted build and test job at [run 46220562909](https://github.com/ArborealML/Inference-Router/actions/runs/46220562909) on 3c85988 timed out waiting for the deliberately named thread in StatelessAdmissionTests.ADeliberateNamedThreadCanShareTheDiagnosticSpellingWithoutSharingAccounting. Determine why its admission signal can be missed.
<!-- SECTION:DESCRIPTION:END -->

## Acceptance Criteria
<!-- AC:BEGIN -->
- [x] #1 The named and stateless requests retain independent accounting when their diagnostic spellings match, and the affected Release check passes in hosted CI.
<!-- AC:END -->

## Implementation Plan

<!-- SECTION:PLAN:BEGIN -->
Trace line 152 against the named and stateless queue owners. Reproduce the failing ordering, correct the responsible component, then qualify the exact regression in Release and inspect hosted results.
<!-- SECTION:PLAN:END -->

## Implementation Notes

<!-- SECTION:NOTES:BEGIN -->
The former fixture reduced a synthetic inflight counter while dispatch was parked. An unchanged health probe produced zero wakes. Releasing a real router request exercised the production wake and preserved independent accounting. All 13 focused Release cases and [hosted CI](https://github.com/ArborealML/Inference-Router/actions/runs/46222769143) passed. The [repair](https://github.com/ArborealML/Inference-Router/pull/164) merged.
<!-- SECTION:NOTES:END -->
