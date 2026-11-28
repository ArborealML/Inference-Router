---
id: TASK-227
title: 'Decision: Authorize the peer model inventory and an idle GPU fit check'
status: To Do
assignee:
  - '@claire'
created_date: '2026-11-28T19:15:00Z'
labels: []
milestone: m-6
dependencies: []
ordinal: 226000
---

## Description

<!-- SECTION:DESCRIPTION:BEGIN -->
Claire chooses the scope for the first physical cluster prerequisite. The peer has a different GPU allocation from the primary and its model archive is protected. An inventory shows which requested weights are already present. An idle-device check can then measure a compatible local recipe. Existing Docker ownership does not schedule shared hardware.
<!-- SECTION:DESCRIPTION:END -->

## Acceptance Criteria
<!-- AC:BEGIN -->
- [ ] #1 Record inventory-only, inventory plus an approved idle GPU window, or defer. Name the permitted archive reader and the earliest start or scheduling condition for any GPU work.
- [ ] #2 Limit the inventory to names and sizes for the two requested Qwen families. Limit any fit check to verified existing payloads, an idle reserved device and thirty minutes. Record the result before proposing deployment.
<!-- AC:END -->

## Implementation Notes

<!-- SECTION:NOTES:BEGIN -->
Reply in the existing owner DM with the scope, the reader or operator-produced listing, and the window if applicable. About one minute. The coordinator performs the check. Inventory-only resolves artifact availability; a GPU window can additionally prove measured fit. Weight transfers, image pulls, changes to running services and primary cutover require separate scope.
<!-- SECTION:NOTES:END -->
