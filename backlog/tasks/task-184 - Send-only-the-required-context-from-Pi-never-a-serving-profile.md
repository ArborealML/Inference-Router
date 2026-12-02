---
id: TASK-184
title: Send only the required context from Pi; never a serving profile
status: Waiting
assignee:
  - '@gpt-6.2-astra'
created_date: '2026-11-25T07:52:00Z'
updated_date: '2026-12-02T11:38:00Z'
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
Wake: hosted qualification of the [restored-context correction](https://github.com/ArborealML/Inference-Router/pull/217). The earlier [window-only migration](https://github.com/ArborealML/Inference-Router/pull/146) and [explicit minimum](https://github.com/ArborealML/Inference-Router/pull/138) preserve reuse at measured capacity without choosing lane counts. A disposable Pi using the installed fix replaced a withdrawn 32768 ceiling with the configured 262144 default on its next request. The picker and wire agreed after a transient refresh failure. Denial withdrew the catalog without sending inference. Valid migrated capacity and an explicit floor retain their semantics. Broader task criteria remain separately tracked.
<!-- SECTION:NOTES:END -->
