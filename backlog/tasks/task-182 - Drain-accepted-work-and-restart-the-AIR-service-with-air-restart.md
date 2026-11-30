---
id: TASK-182
title: Drain accepted work and restart the AIR service with air restart
status: Done
assignee:
  - '@gpt-6.2-astra'
created_date: '2026-11-25T00:25:00Z'
updated_date: '2026-11-30T22:02:00Z'
labels: []
milestone: m-8
dependencies: []
references:
  - src/Arboreal.InferenceRouter.Cli/AirBackgroundService.cs
  - src/Arboreal.InferenceRouter/RouterCore.Reload.cs
priority: high
ordinal: 174000
---

## Description

<!-- SECTION:DESCRIPTION:BEGIN -->
Replace external status polling and stop/start scripts with a coordinated service drain and restart.
<!-- SECTION:DESCRIPTION:END -->

## Acceptance Criteria
<!-- AC:BEGIN -->
- [x] #1 Allow queued work, active streams and model switches to finish. Coordinate admission with draining so new arrivals receive a retryable response.
- [x] #2 Validate the configuration before shutdown, start the replacement with the same configuration, and report its readiness.
- [x] #3 Cancellation before shutdown restores admission. Concurrent restart commands cannot initiate overlapping restarts.
<!-- AC:END -->

## Implementation Plan

<!-- SECTION:PLAN:BEGIN -->
Implement air restart for the existing local Linux background user service. Reuse its systemd unit, exact config, working directory, listener, environment and READY notification. Use one owner-local restart operation with a cancellable pre-commit drain; validate the actual config at handoff. Fence fresh admissions with retryable 503 while previously accepted queue entries, switches, response delivery and physical uses retire. Keep existing dispatch alive during drain. Commit once, restart the same unit and wait for a different ready invocation; surface failure and never start a second router or implicitly kill work. Include isolated CLI/server lifecycle tests covering busy and idle paths, cancellation, malformed config, overlap, replacement readiness and an incompatible older service. Update README, SPEC and shell completion.

Use a private local control socket tied to the unit invocation. Commit requests a reserved successful exit status configured to restart the same unit. Verify a different READY invocation. A disposable systemd notify service confirmed exactly one replacement on that exit.
<!-- SECTION:PLAN:END -->

## Implementation Notes

<!-- SECTION:NOTES:BEGIN -->
Merged in [PR 205](https://github.com/ArborealML/Inference-Router/pull/205). All [hosted checks](https://github.com/ArborealML/Inference-Router/actions/runs/46520691859) passed. Review of e71103ad identified a transient inactive interval; 07926d97 waits through it and the follow-up review passed. The final native executable drained active and queued requests, refused new admission, honored cancellation, rejected an invalid configuration, and verified one delayed ready replacement using the edited configuration in an isolated systemd user service.
<!-- SECTION:NOTES:END -->
