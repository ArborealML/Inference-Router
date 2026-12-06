---
id: TASK-278
title: Keep Pi waiting when AIR is draining for restart
status: To Do
assignee:
  - '@gpt-6.2-astra'
created_date: '2026-12-06T00:14:00Z'
updated_date: '2026-12-06T00:14:00Z'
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
Pi currently fails the turn when AIR returns HTTP 503 with error.code service_draining before admission. Keep the turn alive and submit the same captured request once the router is accepting work again.
<!-- SECTION:DESCRIPTION:END -->

## Acceptance Criteria
<!-- AC:BEGIN -->
- [ ] #1 On AIR’s explicit pre-admission drain error, display Waiting for AIR restart and wait with a bounded, cancellable backoff through drain and listener downtime.
- [ ] #2 Revalidate routing and sensitivity before retrying the original request. Never replay an accepted ticket, started stream, generic 503, or POST with an ambiguous transport failure.
- [ ] #3 Disposable Pi tests cover drain to downtime to recovery, cancellation, deadline, and responses that must not be retried.
<!-- AC:END -->

## Implementation Notes

<!-- SECTION:NOTES:BEGIN -->
The AIR Pi extension owns this wait and retry independently of Pi automatic retry settings. Start one five-minute deadline on the first explicit pre-admission service_draining response. Show Waiting for AIR restart until the same request can be submitted safely. Use bounded, cancellable backoff and read-only readiness checks during listener downtime. Preserve the captured model, context and thread. If cancellation or the deadline wins, end the wait without another POST. Repeated drain responses share the original deadline.
<!-- SECTION:NOTES:END -->
