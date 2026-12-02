---
id: TASK-257
title: Give fast tool continuations one bounded turn on the resident engine
status: Done
assignee:
  - '@gpt-6.2-astra'
created_date: '2026-11-30T08:26:00Z'
updated_date: '2026-11-30T09:51:00Z'
labels: []
milestone: m-5
dependencies: []
priority: high
ordinal: 256000
---

## Description

<!-- SECTION:DESCRIPTION:BEGIN -->
Design the ordinary local managed chat dispatch rule for a session returning tool results. Start with 500 ms grace and 15 seconds of uninterrupted engine service, configurable per engine. Zero grace restores ordinary dispatch.
<!-- SECTION:DESCRIPTION:END -->

## Acceptance Criteria
<!-- AC:BEGIN -->
- [x] #1 Only a completed chat with an unambiguous tool-call finish qualifies; invalid, incomplete, cancelled and failed streams and ordinary stops give no preference.
- [x] #2 Only a matching tool continuation on the same scoped thread and compatible resident claims the preference once. Stale IDs, incomplete parallel results and ordinary prompts follow normal admission.
- [x] #3 A higher effective priority or accepted drain wins. Spare slots and independent routes progress during grace; a requested conflicting switch can proceed at expiry.
- [x] #4 An eligible competitor suffers at most one preferential bypass before its normal turn. Reaching the service budget denies even the first bypass; a running generation finishes normally.
- [x] #5 Arrival, expiry, cancellation, reload, residency changes and shutdown cannot strand work or retain physical leases. Zero grace reproduces baseline ordering.
- [x] #6 Deterministic tests and paired client qualification demonstrate fast continuation, slow tool expiry, long generation yield, no starvation, multi-slot progress and model switching.
<!-- AC:END -->

## Implementation Plan

<!-- SECTION:PLAN:BEGIN -->
1. Pin ordinary single-slot, multi-slot and switch ordering with two clients. Specify the scheduling exception, settings and measurement boundaries in SPEC §5.
2. Extend SemanticStreamObserver and the buffered chat response path to recognize successful single-choice tool-call finishes. Fingerprint bounded call IDs; match the latest assistant call group and complete tool results on ingress. Ambiguous evidence uses ordinary admission.
3. Record monotonic service from first forward through physical completion, including the parent request and subsequent preferred turns. Publish an expiring preference before the released capacity becomes dispatchable. Key it to scoped thread, engine and resident generation. Release leases normally.
4. Enforce the same decision in round selection, predecessor validation, exact take and new local drain admission. Protect one slot; allow independent work through. On a bypass protect the skipped eligible ticket across scans and new preferences until it runs or stops contending. Priority changes and existing drain ownership remain authoritative.
5. Reuse DispatchWake for arrivals and one TimeProvider wake for the earliest expiry. Add a wait reason and aggregate counts for claims, expiries, fairness yields and idle slot time.
6. Qualify on a fake clock and through two independent clients on an authorized engine. Compare grace disabled and enabled with identical prompts. Record dispatch order, continuation latency, peer wait, and idle time; update SPEC and README.
<!-- SECTION:PLAN:END -->

## Implementation Notes

<!-- SECTION:NOTES:BEGIN -->
Delivered in [PR 203](https://github.com/ArborealML/Inference-Router/pull/203). [Hosted CI passed](https://github.com/ArborealML/Inference-Router/actions/runs/46392648878). All 116 focused and neighboring Release cases passed, including 42 continuation cases. Independent review confirmed release ordering, incumbent protection and the distinction between pre-settlement cancellation and a completed parent closing its connection. Native paired clients on an isolated CPU engine returned after 52 ms. Selection took under 1 ms with grace and 977 ms with grace disabled. A 751 ms return and a 21-second parent yielded. On two slots both threads ran concurrently. A conflicting model switch completed and the original returning request subsequently finished.
<!-- SECTION:NOTES:END -->
