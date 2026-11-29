---
id: TASK-214
title: Qualify bounded metered commercial routing
status: To Do
assignee:
  - '@gpt-6.2-astra'
created_date: '2026-11-27'
updated_date: '2026-11-29T04:52:00Z'
labels: []
milestone: m-20
dependencies:
  - TASK-203
  - TASK-207
  - TASK-208
  - TASK-210
  - TASK-211
  - TASK-212
  - TASK-200
  - TASK-217
  - TASK-218
priority: high
ordinal: 214000
---

## Description

<!-- SECTION:DESCRIPTION:BEGIN -->
Qualify direct bounded metered inference for the explicitly authorized account; synthetic integrated tests land in TASK-212 first. No Pi UX or subscription prerequisite. Live calls need affirmative authorization, complete fail-closed egress controls and external root/principal contract for the supported policy mode. The privacy milestone separately requires human on/off under decision-85.
<!-- SECTION:DESCRIPTION:END -->

## Acceptance Criteria
<!-- AC:BEGIN -->
- [ ] #1 Record reviewed binary/config and actual account entitlement, model/capability and price bounds without publishing credentials or private configuration.
- [ ] #2 Controlled authorized stream and non-stream runs reconcile usage/charges, cancellation, refusal and unresolved exposure; no unauthorized replay or spend.
- [ ] #3 Private-sensitive and excluded requests never reach commercial capture endpoints; separately verify eligible ready private/external progress while another provider is held.
- [ ] #4 Same AOT release supports ordinary local forwarding and direct configured provider. Operator rollback and account disable are tested.
- [ ] #5 Legacy and new commercial paths obey the same policy/admission/spend guard; rollback disables or migrates legacy routes without bypass.
- [ ] #6 Actual enablement is limited to approved accounts, models, ceiling and expiry; a declined/fixture-only decision cannot unlock live calls.
- [ ] #7 Record verified external singleton, protected principal/root scope and actual enabled privilege mode; verify root and spend authority for every live call. Fixed-root evidence qualifies the commercial route only.
<!-- AC:END -->

## Implementation Plan

<!-- SECTION:PLAN:BEGIN -->
Use already completed synthetic guard tests then qualify only an approved direct authenticated client. Pi release separately needs TASK-209/186/188. External deployment establishes protected ingress, singleton writer, root/credential scope and any enabled lowering authority. TASK-217's applicable root refusal or TASK-218's absent affirmative scope keeps live work parked. A fixed-root run covers only this metering task. Verify rollback and actual entitlement without implicit account changes.
Review at 01a94fc distinguished frame intake from durable settlement. Restart both authority and router around frame acknowledgment, account-head commit and rate confirmation. The authority must redeliver until the exact committed head is acknowledged. Exercise protected HTTPS streaming, stalled TLS/headers/body, expired and untrusted chains, the enrolled CA and shared-name equivalence refusal. Record the deployed trust policy, including certificate revocation behavior. Only the controlled fixture supplied authority and tariff in the first executable run.
<!-- SECTION:PLAN:END -->

## Implementation Notes

<!-- SECTION:NOTES:BEGIN -->
The [installed ordinary release](https://github.com/ArborealML/Inference-Router/pull/161) also passed ProtectedServeDispatchesAuthorizedHttpsAndRecoversPendingRateIngress against an isolated TLS provider and external authority. The same binary passed ordinary local forwarding. This supplies executable evidence only; actual account enablement and reconciliation remain open.
<!-- SECTION:NOTES:END -->
