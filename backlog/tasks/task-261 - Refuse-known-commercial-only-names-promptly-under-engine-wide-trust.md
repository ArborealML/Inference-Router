---
id: TASK-261
title: Refuse known commercial-only names promptly under engine-wide trust
status: Done
assignee:
  - '@gpt-6.2-astra'
created_date: '2026-12-01T19:32:00Z'
updated_date: '2026-12-02T08:20:00Z'
labels: []
dependencies: []
priority: high
ordinal: 260000
---

## Description

<!-- SECTION:DESCRIPTION:BEGIN -->
With trusted engine defaults and offline private candidates, a direct request to the private endpoint for a known commercial-only model waited. Explicit model trust returned 403 immediately. Private discovery excluded the commercial engine in both cases.
<!-- SECTION:DESCRIPTION:END -->

## Acceptance Criteria
<!-- AC:BEGIN -->
- [x] #1 A commercial-only catalog name with idle or unavailable trusted engines returns 403 before queue admission when no trusted engine declares or serves that model.
<!-- AC:END -->

## Implementation Plan

<!-- SECTION:PLAN:BEGIN -->
Reproduce commercial-only admission with offline trusted engines. Check catalog ownership before parking a request, preserving shared trusted placements and existing unknown-model behavior.
<!-- SECTION:PLAN:END -->

## Implementation Notes

<!-- SECTION:NOTES:BEGIN -->
The [private admission fix](https://github.com/ArborealML/Inference-Router/pull/209) passed 21 focused checks and hosted CI. The baseline admitted a commercial-only selector while unrelated trusted engines were offline. The corrected path returns HTTP 403 before admission, with zero ticket, authority or backend calls. Configured disabled declarations are known catalog names. Unrecognized names retain discovery behavior.
<!-- SECTION:NOTES:END -->
