---
id: TASK-227
title: >-
  Decision: Provide the protected peer weight listing and choose an optional GPU
  fit window
status: To Do
assignee:
  - '@claire'
created_date: '2026-11-28T19:15:00Z'
updated_date: '2026-11-28T19:24:00Z'
labels: []
milestone: m-6
dependencies: []
ordinal: 226000
---

## Description

<!-- SECTION:DESCRIPTION:BEGIN -->
Claire can supply filenames and sizes for the two Qwen families from the protected peer archive or name a permitted reader. Ordinary hardware and catalog inventory is already authorized. Separately, the peer’s idle AMD device could be reserved to test a compatible recipe using existing local weights.
<!-- SECTION:DESCRIPTION:END -->

## Acceptance Criteria
<!-- AC:BEGIN -->
- [ ] #1 Provide the protected archive listing, name its permitted reader, or defer that protected read. Limit the requested fields to names and sizes for the two Qwen families.
- [ ] #2 Separately record whether an idle GPU check is authorized. If approved, record the earliest idle window and limit it to thirty minutes with the existing lock and verified local payload and recipe.
<!-- AC:END -->

## Implementation Notes

<!-- SECTION:NOTES:BEGIN -->
Reply to the coordinator with the listing or reader and, optionally, an idle window. About one minute. The coordinator performs the fit check if authorized. This decision covers neither weight transfers, image pulls, service changes, manager enrollment nor primary cutover.
<!-- SECTION:NOTES:END -->
