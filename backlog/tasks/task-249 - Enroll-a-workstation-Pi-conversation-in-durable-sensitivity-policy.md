---
id: TASK-249
title: Enroll a workstation Pi conversation in durable sensitivity policy
status: Testing
assignee:
  - '@gpt-6.2-astra'
created_date: '2026-11-29T10:40:00Z'
updated_date: '2026-11-29T18:19:00Z'
labels: []
milestone: m-19
dependencies: []
priority: high
ordinal: 248000
---

## Description

<!-- SECTION:DESCRIPTION:BEGIN -->
Ordinary Pi conversations start with sensitivity off. The user's slash command sets or clears it for the current conversation. Other extensions can read the result immediately and after reload.
<!-- SECTION:DESCRIPTION:END -->

## Acceptance Criteria
<!-- AC:BEGIN -->
- [x] #1 A fresh and a previously unclassified resumed ordinary Pi conversation report off to a peer extension before inference.
- [ ] #2 Both slash command spellings change sensitivity immediately and preserve it on reload. A protected binding continues to use the router's confirmed state.
- [ ] #3 The agent tool only raises sensitivity. Sensitive inference stays protected and a failed protected observation cannot turn sensitivity off.
- [x] #4 The installed launcher and the selected conversation expose the confirmed setting to the previously blocked peer extension.
<!-- AC:END -->

## Implementation Plan

<!-- SECTION:PLAN:BEGIN -->
Use the same read and refresh hooks for ordinary and enrolled conversations. Record ordinary settings durably for the current conversation and preserve any earlier protected state. Enforce sensitive inference restrictions. Limit lowering to the user command. Exercise startup, resume, an independent reader and the escalation-only agent tool. Install through the normal user launcher and check the selected conversation.
<!-- SECTION:PLAN:END -->

## Implementation Notes

<!-- SECTION:NOTES:BEGIN -->
The [implementation and focused checks](https://github.com/ArborealML/Inference-Router/pull/199) cover ordinary session revisions, branch recovery and the distinct enrolled user command. A read-only reopen of the selected conversation confirmed off and fetched the previously blocked peer's authenticated catalog. Its transcript digest stayed identical. An isolated copy verified the installed peer allowed, blocked, then allowed access across reopening. Final qualification covers an unresolved escalation, an ambiguous lowering reply and older enrollment compatibility.
<!-- SECTION:NOTES:END -->
