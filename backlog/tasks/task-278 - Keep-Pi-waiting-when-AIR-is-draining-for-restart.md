---
id: TASK-278
title: Keep Pi waiting when AIR is draining for restart
status: Done
assignee:
  - '@gpt-6.2-astra'
created_date: '2026-12-06T00:14:00Z'
updated_date: '2026-12-11T00:18:00Z'
labels: []
milestone: m-5
dependencies: []
references:
  - tools/pi-air/index.mjs
  - src/Arboreal.InferenceRouter/RouterCore.ServiceRestart.cs
priority: high
ordinal: 277000
---

## Description

<!-- SECTION:DESCRIPTION:BEGIN -->
Pi keeps the original turn open across a graceful AIR restart after an explicit loopback pre-admission refusal. The extension revalidates the captured request before sending again.
<!-- SECTION:DESCRIPTION:END -->

## Acceptance Criteria
<!-- AC:BEGIN -->
- [x] #1 On AIR’s explicit pre-admission drain error, display Waiting for AIR restart and wait with a bounded, cancellable backoff through drain and listener downtime.
- [x] #2 Revalidate routing and sensitivity before retrying the original request. Never replay an accepted ticket, started stream, generic 503, or POST with an ambiguous transport failure.
- [x] #3 Disposable Pi tests cover drain to downtime to recovery, cancellation, deadline, and responses that must not be retried.
<!-- AC:END -->

## Implementation Plan

<!-- SECTION:PLAN:BEGIN -->
Within one adapter fetch, accept a new POST only after a bounded, trusted 503 service_draining response proves pre-admission rejection. Preserve prepared bytes and captured identity. Show Waiting for AIR restart; use paced read-only liveness and fresh scoped routing checks through downtime. Liveness alone does not imply admission. Submit the original request once per explicit rejection after validating current route, sensitivity and run authority. Require trustworthy refusal evidence for protected traffic. Reject ambiguous or accepted sends. Enforce cancellation and one five-minute monotonic deadline at each wait and final dispatch boundary without shortening an accepted stream. Pin POST counts and test actual extension activation in disposable Pi.
<!-- SECTION:PLAN:END -->

## Implementation Notes

<!-- SECTION:NOTES:BEGIN -->
Merged and deployed from [PR 227](https://github.com/ArborealML/Inference-Router/pull/227). All 86 affected Python checks and 12 Node catalog tests passed at the reviewed head. Hosted CI passed. The installed extension passed a disposable Pi test with repeated refusal, actual listener loss and recovery. In a separate same-process activation check, both parent and child recovered after idle reload. The interactive composer showed the wait through busy reload refusal. Cancellation and deadline clearing were checked through RPC. Existing interactive sessions activate the extension with /reload when idle. Ambiguous submissions end without replay.
<!-- SECTION:NOTES:END -->
