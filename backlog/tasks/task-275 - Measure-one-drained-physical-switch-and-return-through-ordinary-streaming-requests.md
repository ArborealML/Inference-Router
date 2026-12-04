---
id: TASK-275
title: >-
  Measure one drained physical switch and return through ordinary streaming
  requests
status: Blocked
assignee:
  - '@gpt-6.2-astra'
created_date: '2026-12-04T03:52:00Z'
labels: []
milestone: m-5
dependencies:
  - TASK-274
priority: high
ordinal: 274000
---

## Description

<!-- SECTION:DESCRIPTION:BEGIN -->
Blocked on the owner choosing a drained window in TASK-274. Measure the first real switch on baseline admission, record observed resident identities and the missing or available provider counters, then return to the starting model.
<!-- SECTION:DESCRIPTION:END -->

## Acceptance Criteria
<!-- AC:BEGIN -->
- [ ] #1 Through ordinary queued requests, measure one outbound and one return transition and verify resident identities, original ticket continuity, and first useful output.
- [ ] #2 Record coverage for processed and reused tokens, prefill duration and stream backpressure. On failure preserve the evidence and restore the agreed starting setup.
<!-- AC:END -->

## Implementation Notes

<!-- SECTION:NOTES:BEGIN -->
The first baseline qualifies capture only. It does not authorize or qualify policy activation.
<!-- SECTION:NOTES:END -->
