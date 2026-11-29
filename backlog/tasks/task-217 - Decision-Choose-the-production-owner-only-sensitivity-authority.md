---
id: TASK-217
title: "Decision: Choose the production owner-only sensitivity authority"
status: Blocked
assignee:
  - '@claire'
created_date: '2026-11-27'
updated_date: '2026-11-28T11:08:00Z'
labels: []
milestone: m-19
dependencies: []
priority: high
ordinal: 217000
---

## Description

<!-- SECTION:DESCRIPTION:BEGIN -->
The owner must identify which independently authenticated control will approve a user's live lowering request and which trusted principal can create a conversation root. Users must be able to turn sensitivity off. Agents may only raise it.
<!-- SECTION:DESCRIPTION:END -->

## Acceptance Criteria
<!-- AC:BEGIN -->
- [ ] #1 Record the authorized principal and scope for genuinely new roots; resumed and derived sessions preserve their group.
- [ ] #2 Record the human control used by the installed client. A human approval is bound to the owner, group, revision, target and operation; the agent cannot produce that approval.
<!-- AC:END -->

## Implementation Plan

<!-- SECTION:PLAN:BEGIN -->
Reply to the operator handoff with the existing control or the operating-system approval option and identify the authorized root launcher. One line naming each is sufficient (about one minute). This selects the deployment bindings for TASK-208. AIR verifies the scoped result.
<!-- SECTION:PLAN:END -->
