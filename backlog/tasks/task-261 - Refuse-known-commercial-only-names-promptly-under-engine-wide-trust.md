---
id: TASK-261
title: Refuse known commercial-only names promptly under engine-wide trust
status: To Do
assignee:
  - '@gpt-6.2-sol-scheduling'
created_date: '2026-12-01T19:32:00Z'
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
- [ ] #1 A commercial-only catalog name with idle or unavailable trusted engines returns 403 before queue admission when no trusted engine declares or serves that model.
<!-- AC:END -->
