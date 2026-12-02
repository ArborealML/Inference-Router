---
id: TASK-269
title: Restore real request completion in the native release smoke fixture
status: Done
assignee:
  - '@gpt-6.2-astra'
created_date: '2026-12-02T12:17:00Z'
labels:
  - ci
  - release
dependencies: []
priority: high
ordinal: 268000
---

## Description

<!-- SECTION:DESCRIPTION:BEGIN -->
The [hosted native Linux package rehearsal](https://github.com/ArborealML/Inference-Router/actions/runs/46878606423) for merged source 8993fab8 passed health and model listing, then the first nonstreaming chat timed out after thirty seconds with zero bytes. Find which admission or transport condition prevented the fake backend from serving it. The Windows native build also passed and its first chat timed out with zero response bytes after thirty seconds. Both jobs withheld their archives.
<!-- SECTION:DESCRIPTION:END -->

## Acceptance Criteria
<!-- AC:BEGIN -->
- [x] #1 The fixture produces an actual buffered reply, complete streamed reply, CLI reply and expected upstream error on both release platforms.
- [x] #2 Establish the original cause, preserve real capacity and admission checks, and verify packaged executables still report the expected revision.
<!-- AC:END -->

## Implementation Plan

<!-- SECTION:PLAN:BEGIN -->
Reproduce against the installed native binary using an isolated loopback fixture. Observe the queuing reason and actual upstream received requests. Correct the fixture or real behavior at the first failing transition. Run the release smoke unchanged against the correction, recheck sample validity and rerun the hosted package jobs.
<!-- SECTION:PLAN:END -->

## Implementation Notes

<!-- SECTION:NOTES:BEGIN -->
The [sample correction](https://github.com/ArborealML/Inference-Router/pull/219) merged after hosted CI passed. Both Linux and Windows release executables passed the unchanged buffered, SSE, CLI and engine-error checks in the [cross-platform archive run](https://github.com/ArborealML/Inference-Router/actions/runs/46880436653). Both extracted binaries reported the rehearsal version and expected source before uploading. Independently downloaded archives matched their published checksums. The router originally observed two slots and zero context. The ticket reported no_available_engine and the fake received zero completion POSTs. Configuring its existing nested context gauge yielded 8192 tokens, an 8k profile, three successful completion POSTs and the expected upstream 503 mapped to a router 502. Independent review of 0ffb4156 confirmed the probe timing, slot gauge and scheduler were preserved.
<!-- SECTION:NOTES:END -->
