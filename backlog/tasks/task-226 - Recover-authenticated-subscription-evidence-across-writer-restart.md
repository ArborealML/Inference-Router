---
id: TASK-226
title: Recover authenticated subscription evidence across writer restart
status: Preparing
assignee:
  - '@gpt-6.2-astra'
created_date: '2026-11-28T19:03:00Z'
updated_date: '2026-11-28T19:52:00Z'
labels: []
milestone: m-21
dependencies:
  - TASK-213
priority: high
ordinal: 225000
---

## Description

<!-- SECTION:DESCRIPTION:BEGIN -->
Qualify progressive and conflicting meter evidence across restart of the shipped protected writer and a separately authenticated authority. Preserve the account fence and maximum exposure until a verified resolution. Specify how a contradictory pending receipt is handled operationally.
<!-- SECTION:DESCRIPTION:END -->

## Acceptance Criteria
<!-- AC:BEGIN -->
- [ ] #1 Restart after a protected account update reaches its external head and before acknowledgment. Reconnect through the real authority protocol. Reordered same-epoch partials converge to the greatest lower bound; no original is sent twice.
- [ ] #2 Two positive partial epochs followed by a contradictory complete receipt retain the last confirmed head, fence the affected account and produce zero extra provider POSTs across a second reopen. Independent authorized work still progresses.
- [ ] #3 Exercise aggregate lower bounds above the quote, a third partial epoch and conflicting complete receipts. Verify unknown exposure never returns usable allowance and the refusal is observable without exposing raw receipts.
- [ ] #4 Document and test the supported operator disposition for poisoned ingress, including what remains fenced and how unrelated accounts proceed. Any retraction requires independent authenticated authority and preserves prior evidence; silently clearing the fence fails acceptance.
- [ ] #5 After the stream acknowledgment, inject failure before account commit and after commit before application acknowledgment. A bounded retry or fenced reconnect resolves the exact update, preserves both liabilities and never repeats a provider request.
- [ ] #6 On one authenticated authority session, hold a subscription update while renewing a manager grant. Private work progresses, paid first-write stays fenced, and a writer restart preserves the outcome and both original identities.
<!-- AC:END -->

## Implementation Plan

<!-- SECTION:PLAN:BEGIN -->
Fence the ingress before the stream acknowledgment. Retain authority payloads through application disposition. Give control traffic its own capacity. Coalesce application work by account; cap bytes, jobs, RPCs, retries and retained proofs. Exhaustion parks that account durably and retains payload custody across reconnects.

Merge only that account’s pending observations under its serialization. Validate every unseen report, retain provider-start facts even from older windows and refuse NeverSent reporters. Apply meter/period coverage to the correct window. Commit the reduction and pending acknowledgment together, including no-ops. Retain one immutable proposal with base, proposed bytes, ingress and application identity. A confirmed base cannot release an uncertain proposal. Reconcile or retry that exact proposal before any different publication.

An idempotent authenticated acknowledgment binds domain, account, ingress digest, original application and applying head. Recover by proving that tuple, then clean up while retaining resolved linkage. Unsupported authorities remain fenced. Refuse contradictions before commit and park with a separate sanitized disposition. Independent authenticated resolution must retain prior obligations.

Reopen the shipped process at transport receipt, CAS, application acknowledgment and cleanup. Release late CAS after cleanup, repeat stale pending snapshots, no-ops, older reporter facts and changed transport epochs. Verify exact physical and paid identities, bounded parking, independent manager renewals and zero inference replay.
<!-- SECTION:PLAN:END -->

## Implementation Notes

<!-- SECTION:NOTES:BEGIN -->
Review of 267b585 confirmed that a recoverable application error consumes the update, no-op receipts lack durable acknowledgment linkage and a stale pending-set union can restore a resolved fence. Further review traced the older-window early return before reporter validation. The plan retains attempt facts across window changes, serializes pending merges by account and binds each acknowledgment to the applying proposal. Controlled qualification uses retained payload and acknowledgment replay.
<!-- SECTION:NOTES:END -->
