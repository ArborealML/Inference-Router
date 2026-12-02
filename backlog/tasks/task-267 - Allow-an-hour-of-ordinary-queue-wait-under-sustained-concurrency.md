---
id: TASK-267
title: Allow an hour of ordinary queue wait under sustained concurrency
status: Done
assignee:
  - '@gpt-6.2-astra'
created_date: '2026-12-02T10:01:00Z'
updated_date: '2026-12-02T11:06:00Z'
labels: []
dependencies: []
priority: high
ordinal: 266000
---

## Description

<!-- SECTION:DESCRIPTION:BEGIN -->
High request concurrency can exceed available lanes for more than five minutes. Increase the ordinary default queue deadline to sixty minutes from original enqueue.
<!-- SECTION:DESCRIPTION:END -->

## Acceptance Criteria
<!-- AC:BEGIN -->
- [x] #1 An omitted queue deadline survives the former five-minute boundary, can dispatch before sixty minutes, and expires exactly at the new boundary without making an upstream call.
- [x] #2 Explicit SDK queue limits and cancellation retain their semantics. Ordinary Pi streaming and buffered CLI transport have no earlier AIR-imposed request timeout.
<!-- AC:END -->

## Implementation Plan

<!-- SECTION:PLAN:BEGIN -->
Trace ordinary admissions and client transport, change the single queue default, update boundary and dispatch tests with virtual time, qualify and install with a drain-first restart.
<!-- SECTION:PLAN:END -->

## Implementation Notes

<!-- SECTION:NOTES:BEGIN -->
The [one-hour ordinary queue change](https://github.com/ArborealML/Inference-Router/pull/212) merged after all hosted checks passed. Focused Release checks covered expiry at the hour, dispatch before it, SDK overrides, cancellation, client transport, and the separate five-minute protected fallback. The installed successor returned HTTP 200 and its executable matched the qualified native artifact after a drain-first restart. The owner received the requested notification.
<!-- SECTION:NOTES:END -->
