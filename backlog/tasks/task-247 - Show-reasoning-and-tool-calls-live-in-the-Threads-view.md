---
id: TASK-247
title: Show reasoning and tool calls live in the Threads view
status: Testing
assignee:
  - '@gpt-6.2-sol-lifecycle'
created_date: '2026-11-29T04:08:00Z'
updated_date: '2026-11-29T15:26:00Z'
labels: []
milestone: m-15
dependencies: []
priority: high
ordinal: 243000
---

## Description

<!-- SECTION:DESCRIPTION:BEGIN -->
The selected thread should show the latest user prompt, provider-emitted reasoning, tool calls with arguments and the assistant response as the stream arrives. Source capacity has returned. The corrected native terminal passed qualification. The integrated branch is awaiting hosted CI.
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
[Live thread previews](https://github.com/ArborealML/Inference-Router/pull/186) adds provider-emitted reasoning and tool calls to the selected thread. The 15 focused Release checks passed. The native terminal showed reasoning, tool names, argument fragments, assistant text and truncation while the request was held, for both zero and positive relay credit. The eventual provider bytes matched exactly. A gated half-terminal frame kept the ticket executing until release, after which the completed preview remained stable. Navigation passed separately.

The independent review identified split alias histories, empty placeholders consuming display slots and oversized temporary buffers. The correction preserves complementary histories, marks genuine ambiguity, recycles empty placeholders and sizes cleared scratch buffers to input. Final review accepted the correction. Source visibility remains scoped to the selected ordinary preview.
<!-- SECTION:NOTES:END -->
