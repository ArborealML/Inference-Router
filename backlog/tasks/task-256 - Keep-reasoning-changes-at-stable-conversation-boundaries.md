---
id: TASK-256
title: Keep reasoning changes at stable conversation boundaries
status: In Progress
assignee:
  - '@gpt-6.2-sol-config'
created_date: '2026-11-30T01:52:00Z'
updated_date: '2026-11-30T01:59:00Z'
labels: []
milestone: m-19
dependencies: []
priority: high
ordinal: 255000
---

## Description

<!-- SECTION:DESCRIPTION:BEGIN -->
Keep an unchanged reasoning instruction in the prompt prefix throughout tool continuations, retries and restored branches. Qualify local DeepSeek first. Managed renderers opt in per available route.
<!-- SECTION:DESCRIPTION:END -->

## Acceptance Criteria
<!-- AC:BEGIN -->
- [ ] #1 A high, high, max, max sequence renders one initial instruction and one change, retaining the entire previously rendered prompt on ordinary tool continuations.
- [ ] #2 A retry, fork, resume and intentional history cleanup preserve the effective level at each retained assistant boundary.
- [ ] #3 A disposable local conversation demonstrates cached prompt reuse, and controlled generation checks distinguish a later override from the old setting.
- [ ] #4 Only supported routes receive the new request fields. Existing clients and models retain their supported reasoning contracts.
<!-- AC:END -->

## Implementation Plan

<!-- SECTION:PLAN:BEGIN -->
Reproduce churn with the installed tokenizer. Emit stable per-turn system messages from Pi. Implement the opt-in local renderer and verify cleanup preserves Pi effort metadata. Install backend before client capability. Compare live reused-token counts and matched reasoning controls.
<!-- SECTION:PLAN:END -->

## Implementation Notes

<!-- SECTION:NOTES:BEGIN -->
The design review identified the first-message native instruction, tool ordering, reasoning retention and strict fit validation as cache hazards. Focused renderer checks compare token IDs across consecutive generations. The Pi change uses exact per-placement capability and the projected branch. A real generation and cache measurement remain open.
<!-- SECTION:NOTES:END -->
