---
id: TASK-184
title: Send only the required context from Pi; never a serving profile
status: In Progress
assignee:
  - '@gpt-6.2-sol-config'
created_date: '2026-11-25T07:52:00Z'
updated_date: '2026-11-29T00:46:00Z'
labels: []
milestone: m-22
dependencies:
  - TASK-183
priority: high
ordinal: 176000
---

## Description

<!-- SECTION:DESCRIPTION:BEGIN -->
Pi separates its conversation and compaction ceiling, an intentional request minimum and the capacity AIR selects. AIR owns physical parallelism. An explicit-floor preview is under integration; automatic fit and verified installation remain open.
<!-- SECTION:DESCRIPTION:END -->

## Acceptance Criteria
<!-- AC:BEGIN -->
- [ ] #1 Both Pi outbound paths omit named/preferred profile in numeric mode; intentional numeric floor survives.
- [ ] #2 A 1M conversation ceiling does not force a 1M floor on a small automatic request; AIR computes/validates actual demand.
- [ ] #3 Picker shows numeric context and potential capability from existing or private-fixture catalog; resident allocation is separate.
- [ ] #4 Impossible explicit floor gets router refusal; preserve captured turns and existing compaction/warnings. Per-agent isolation is a separate release gate.
- [ ] #5 Restore, auxiliary calls, turn capture and priority survive; pinned Pi API and final outbound bytes are tested.
- [ ] #6 SPEC §§6 and 13 document additive migration; supported old clients still work. No server-side header retirement prerequisite.
<!-- AC:END -->

## Implementation Plan

<!-- SECTION:PLAN:BEGIN -->
Reuse catalog/session controls and existing tracked extension; use current/private-fixture capability catalog. Coordinate advertised capability projection with TASK-209; Pi must not grow provider-specific route logic. TASK-209 owns policy-filtered catalog and private compaction; TASK-186/188 gate actual installed release and isolation. Preserve explicit third-party minima and old named semantics; retire only by explicit later migration decision.
<!-- SECTION:PLAN:END -->

## Implementation Notes

<!-- SECTION:NOTES:BEGIN -->
The [explicit-floor preview](https://github.com/ArborealML/Inference-Router/pull/138) at 651cff4 passed 32 Pi loopback tests including both sensitivity extension load orders, plus 115 router tests. A 1M conversation ceiling can accompany a 64K intentional minimum. Restoring a saved opt-in selection with preview disabled refuses before sending. Stream buffering preserves the count deadline. The deployed client still needs verified no-floor automatic fit and installation.
<!-- SECTION:NOTES:END -->
