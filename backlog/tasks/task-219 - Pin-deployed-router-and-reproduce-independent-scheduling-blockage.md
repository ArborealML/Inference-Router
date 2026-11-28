---
id: TASK-219
title: "Pin deployed router and reproduce independent scheduling blockage"
status: Done
assignee:
  - '@gpt-6.2-astra'
created_date: '2026-11-27'
updated_date: '2026-11-28T19:04:45Z'
labels: []
milestone: m-17
dependencies: []
priority: high
ordinal: 219000
---

## Description

<!-- SECTION:DESCRIPTION:BEGIN -->
The installed router reproduced a shared anonymous thread limit across independent providers. The published integration executable served the same requests concurrently. The historical client headers remain unknown.
<!-- SECTION:DESCRIPTION:END -->

## Acceptance Criteria
<!-- AC:BEGIN -->
- [x] #1 Record executable commit/build digest, configuration digest and tracked versus installed Pi digest, with private artifacts held outside the repository.
- [x] #2 Reproduce default and named thread requests with same/different models across local and remote routes; record blocker scope, queue state, readiness and upstream arrival.
- [x] #3 Distinguish accidental shared anon cap, preferred route masking, deployment-only busy wait and actual shared caps; compare with controlled main fixtures.
- [x] #4 Link redacted evidence and name unresolved deployment differences. TASK-188 owns installing matching Pi bytes; TASK-200 owns the non-streaming incident.
<!-- AC:END -->

## Implementation Plan

<!-- SECTION:PLAN:BEGIN -->
Inspect only approved artifacts and logs. Capture a redacted trace or use a safe capture backend; actual live changes require separate approval. Offline scheduler corrections can proceed while provenance is open.
<!-- SECTION:PLAN:END -->

## Implementation Notes

<!-- SECTION:NOTES:BEGIN -->
[Installed and integration executable results](../milestones/installed-router-dispatch-evidence.md) record the same-model and different-model cases, reverse direction, named credits, occupied route controls and the bounded CPU observation. The on-disk Pi entry differs from its generated counterpart. TASK-188 retains installation qualification. TASK-200 owns the non-streaming incident.
<!-- SECTION:NOTES:END -->
