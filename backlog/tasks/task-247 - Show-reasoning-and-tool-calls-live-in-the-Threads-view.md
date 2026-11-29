---
id: TASK-247
title: Show reasoning and tool calls live in the Threads view
status: Blocked
assignee:
  - '@gpt-6.2-astra'
created_date: '2026-11-29T04:08:00Z'
labels: []
milestone: m-15
dependencies: []
priority: high
ordinal: 243000
---

## Description

<!-- SECTION:DESCRIPTION:BEGIN -->
The owner’s source assignment in TASK-246 is needed for implementation. The selected thread should show the user prompt, reasoning output emitted by the provider, tool calls with their arguments, and the assistant response. Use the existing capped preview for the latest streamed request.
<!-- SECTION:DESCRIPTION:END -->

## Acceptance Criteria
<!-- AC:BEGIN -->
- [ ] #1 A held synthetic stream shows reasoning, tool-call names and arguments, and assistant text in distinguishable sections before completion. The latest prompt stays visible.
- [ ] #2 Fragmented and interleaved tool calls retain their own arguments by choice and call index or ID. Escapes, split frames, bounded truncation and late events cannot corrupt or cross requests.
- [ ] #3 Existing clients can still read User and Reply; memory and retention remain bounded. Original inference bytes are preserved, and protected sessions keep their existing visibility rules.
<!-- AC:END -->

## Implementation Plan

<!-- SECTION:PLAN:BEGIN -->
Extend the existing preview accumulator and additive admin detail fields, reuse supported semantic delta names, then render the selected thread in the existing inspector. Exercise synthetic structured output through a real relay and terminal in addition to focused parser tests.
<!-- SECTION:PLAN:END -->

## Implementation Notes

<!-- SECTION:NOTES:BEGIN -->
A disposable native router and terminal reproduced the missing fields. The synthetic client received reasoning, a tool call in two fragments and assistant text in one upstream request. The live preview contained only TicketId, User and Reply. The existing stream observer recognizes reasoning and tool output, while the preview accumulator reads only content.
<!-- SECTION:NOTES:END -->
