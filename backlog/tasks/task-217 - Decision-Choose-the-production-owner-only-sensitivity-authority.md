---
id: TASK-217
title: 'Decision: Choose the production owner-only sensitivity authority'
status: Done
assignee:
  - '@gpt-6.2-astra'
created_date: '2026-11-27'
updated_date: '2026-11-29T10:38:00Z'
labels: []
milestone: m-19
dependencies: []
priority: high
ordinal: 217000
---

## Description

<!-- SECTION:DESCRIPTION:BEGIN -->
The owner authorized cutover when ready. The selected deployment uses the user-started launcher for genuinely new conversations and an operating-system authentication prompt for an actual downgrade. The launcher must preserve the group on resume or derivation. An already-insensitive group requires no downgrade approval.
<!-- SECTION:DESCRIPTION:END -->

## Acceptance Criteria
<!-- AC:BEGIN -->
- [x] #1 Record the authorized principal and scope for genuinely new roots; resumed and derived sessions preserve their group.
- [x] #2 Record the human control used by the installed client. A human approval is bound to the owner, group, revision, target and operation; the agent cannot produce that approval.
<!-- AC:END -->

## Implementation Plan

<!-- SECTION:PLAN:BEGIN -->
Bind each human-approved change to the owner, store, canonical group, current revision, target and operation. The protected service verifies it before changing state. The [sensitivity implementation](https://github.com/ArborealML/Inference-Router/pull/177) contains the receiving policy contract. Installation and the live acceptance checks remain on the implementation tasks.
<!-- SECTION:PLAN:END -->
