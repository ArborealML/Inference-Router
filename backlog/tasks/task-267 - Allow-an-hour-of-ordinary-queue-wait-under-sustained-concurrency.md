---
id: TASK-267
title: Allow an hour of ordinary queue wait under sustained concurrency
status: Testing
assignee:
  - '@gpt-6.2-sol-scheduling'
created_date: '2026-12-02T10:01:00Z'
updated_date: '2026-12-02T10:36:00Z'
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
- [ ] #1 An omitted queue deadline survives the former five-minute boundary, can dispatch before sixty minutes, and expires exactly at the new boundary without making an upstream call.
- [ ] #2 Explicit SDK queue limits and cancellation retain their semantics. Ordinary Pi streaming and buffered CLI transport have no earlier AIR-imposed request timeout.
<!-- AC:END -->

## Implementation Plan

<!-- SECTION:PLAN:BEGIN -->
Trace ordinary admissions and client transport, change the single queue default, update boundary and dispatch tests with virtual time, qualify and install with a drain-first restart.
<!-- SECTION:PLAN:END -->

## Implementation Notes

<!-- SECTION:NOTES:BEGIN -->
The ordinary one-hour default is installed and the owner was notified. Hosted CI [build + test](https://github.com/ArborealML/Inference-Router/actions/runs/46857529207) on 4b6007b7 found the protected writer queue also inherited the longer timeout. The failing signed-ingress test expects its existing five-minute cutoff. The implementer restored that separate fallback in 95570a34 and is qualifying both deadlines before integration.
<!-- SECTION:NOTES:END -->
