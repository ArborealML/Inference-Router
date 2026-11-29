---
id: TASK-184
title: Send only the required context from Pi; never a serving profile
status: In Progress
assignee:
  - '@gpt-6.2-sol-config'
created_date: '2026-11-25T07:52:00Z'
updated_date: '2026-11-29T05:55:00Z'
labels: []
milestone: m-22
dependencies:
  - TASK-183
priority: high
ordinal: 176000
---

## Description

<!-- SECTION:DESCRIPTION:BEGIN -->
Pi selects a conversation window. The host and router own the number of simultaneous lanes. Apply this to ordinary choices and saved named choices, then add opt-in automatic fit. Deployment and session isolation have independent checks.
<!-- SECTION:DESCRIPTION:END -->

## Acceptance Criteria
<!-- AC:BEGIN -->
- [ ] #1 Both Pi outbound paths omit named/preferred profile in numeric mode; intentional numeric floor survives.
- [ ] #2 A 1M conversation ceiling does not force a 1M floor on a small automatic request; AIR computes/validates actual demand.
- [ ] #3 Picker shows numeric context and potential capability from existing or private-fixture catalog; resident allocation is separate.
- [ ] #4 Impossible explicit floor gets router refusal; preserve captured turns and existing compaction/warnings. Per-agent isolation is a separate release gate.
- [ ] #5 Restore, auxiliary calls, turn capture and priority survive; pinned Pi API and final outbound bytes are tested.
- [ ] #6 SPEC §§6 and 13 document additive migration; supported old clients still work. No server-side header retirement prerequisite.
- [ ] #7 Ordinary and restored Pi selections send no named or preferred profile. A 256k requirement can reuse a resident with one, two or four lanes when its measured window is sufficient.
- [ ] #8 A configured minimum Pi window applies to fresh, restored and refreshed sessions. A saved smaller ceiling rises to that minimum without selecting lanes or forcing automatic requests onto a larger physical profile.
<!-- AC:END -->

## Implementation Plan

<!-- SECTION:PLAN:BEGIN -->
Show each window once. Preserve a selected window and restore the numeric capacity of older named choices. Send only the ordinary numeric context minimum on an explicit window choice. A default request leaves routing to AIR. Preserve the distinct automatic fit protocol and intentional floor where both peers support them. Exercise original, follow-up, retry, auxiliary and independent child requests in fresh fixtures. Third-party callers that explicitly request a physical profile retain their existing wire behavior.
<!-- SECTION:PLAN:END -->

## Implementation Notes

<!-- SECTION:NOTES:BEGIN -->
The [explicit minimum](https://github.com/ArborealML/Inference-Router/pull/138) landed. A compiled router with a synthetic backend completed one 262144-token-minimum request each at 262144×1, 262144×4 and 1048576×2, with zero selector invocations. The [window-only Pi extension](https://github.com/ArborealML/Inference-Router/pull/146) landed and was installed. An isolated launcher sent a 262144-token minimum without either profile header. The [automatic path](https://github.com/ArborealML/Inference-Router/pull/144) follows separately.

A disposable installed Pi session saved 32768, then reopened with only 262144, 524288 and 1048576 advertised. Pi still reported a 32768 ceiling. Selecting /context default restored 262144. Cover both ordinary and numeric saved selections while preserving valid explicit choices.
<!-- SECTION:NOTES:END -->
