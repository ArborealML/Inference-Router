---
id: TASK-208
title: Linearize sensitivity escalation and human declassification
status: Testing
assignee:
  - '@gpt-6.2-sol-release'
created_date: '2026-11-27'
updated_date: '2026-11-29T10:37:00Z'
labels: []
milestone: m-19
dependencies:
  - TASK-207
priority: high
ordinal: 208000
---

## Description

<!-- SECTION:DESCRIPTION:BEGIN -->
Implement durable escalation and revision-bound human lowering on the protected listener. A scoped caller can propose lowering. Only the independent authority can approve it. Keep the final send authorization ordered against policy changes. Production enrollment is tracked separately in TASK-217.
<!-- SECTION:DESCRIPTION:END -->

## Acceptance Criteria
<!-- AC:BEGIN -->
- [ ] #1 Persist escalation before acknowledgment; if it wins the send-authorization race, delayed transport, preparation and auxiliary inference cannot authorize old-policy egress.
- [ ] #2 Commercial authorization binds frozen attempt/body/config/provider and policy; consume once after a supplied reservation/durable-liability receipt, rechecking policy/revocation. Use fake receipts in fixtures. Private sends retain final policy/trust checks without monetary receipts.
- [ ] #3 If send authorization wins, record possible exposure and cancel if possible; no claim to recall bytes or prove non-transmission.
- [ ] #4 De-escalation requires externally supplied privileged scope bound to policy group, revision and target; stale approval fails CAS; no inference/escalation credential can lower policy.
- [ ] #5 Capture negative tests cover forged scope, retries, derived IDs, and authorization on either side of delayed persistence/send; no shared gate across I/O.
- [ ] #6 SPEC §§6, 13–14 distinguish AIR checks from external human authority and sandbox guarantees.
- [ ] #7 Pi users can invoke `/sensitive on` and `/sensitive off`; the existing `/sensitivity` spelling remains compatible. Agents can escalate only. The displayed effective group state changes after durable confirmation.
<!-- AC:END -->

## Implementation Plan

<!-- SECTION:PLAN:BEGIN -->
Use per-group durable revisions and a short authorization gate. Authenticate and deduplicate escalation, fence new authorizations, capture unresolved consumed attempts and request cancellation outside the gate. Keep confirmed and proposed snapshots until durable storage and the external head confirm the same operation and predecessor. Acknowledge only after publication. A slow group cannot serialize independent groups’ intent writes. Loss of global authority closes all grants.

Persist an owner-bound attempt intent before transmission. At the last reversible HTTP handoff, validate and consume once under the group gate and register possible exposure. Bind exact projected bytes, destination, scope, writer, trust, credential and policy revisions. A prior fence means zero bytes. Prior consumption means possible exposure even if the actual write comes later. Require fresh authorization for retries and request-derived probes. Reconcile ambiguous writes, cancellation and physical settlement separately across restart. Hold possible paid liability until separately settled. Use only controlled commercial receipts here.

Keep lowering disabled without independent human privilege bound to owner, group, expected revision, operation and target. Historical mutation retries return the previous outcome and current effective policy. Qualify both authorization orders on real loopback HTTP, buffered and streamed, across delayed persistence, lost head confirmation, restart and independent-group progress. Report attempt and current policy separately; Pi owns client presentation.

For lowering, connect the user command to the independent human control path and bind the approval to this owner, group, revision, target and operation. Keep the approval out of agent credentials, transcripts and extension events. Test human on/off, tool and ordinary credential denial, stale approval, retry, restart and inherited sessions. Preserve prior send and spend evidence.
<!-- SECTION:PLAN:END -->

## Implementation Notes

<!-- SECTION:NOTES:BEGIN -->
[Private escalation and send authorization](https://github.com/ArborealML/Inference-Router/pull/102) shipped with scoped cancellation and quarantine for ambiguous intents. A second group can use the same single-slot engine while the first group awaits journal writes. The writer lease survives intent retirement, and shutdown fences queued root creators. [Main CI](https://github.com/ArborealML/Inference-Router/actions/runs/46153306572) passed. Independent human lowering, commercial authorization and deployment qualification remain open.

The [protected sensitivity candidate](https://github.com/ArborealML/Inference-Router/pull/177) passed all 223 focused Release cases, including two authority fixtures rerun on their normal temporary path. Stock-process CI and independent review are pending. Production requires an enrolled authority.
<!-- SECTION:NOTES:END -->
