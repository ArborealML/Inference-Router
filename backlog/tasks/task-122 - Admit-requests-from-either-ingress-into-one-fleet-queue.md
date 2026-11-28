---
id: TASK-122
title: Admit requests from either ingress into one fleet queue
status: Done
assignee:
  - '@gpt-6.2-astra'
created_date: '2026-11-18T20:32:00Z'
updated_date: '2026-11-28T18:31:00Z'
labels: []
milestone: m-6
dependencies:
  - TASK-77
  - TASK-203
  - TASK-204
priority: high
ordinal: 120000
---

## Description

<!-- SECTION:DESCRIPTION:BEGIN -->
One router writer owns the fleet queue and assignment. Additional ingress forwards to the same authority; no second pending queue, automatic writer takeover or distributed consensus. External deployment establishes singleton operation. Use fixed configured host/model placement first.
<!-- SECTION:DESCRIPTION:END -->

## Acceptance Criteria
<!-- AC:BEGIN -->
- [x] #1 Send concurrent requests through two ingress routers. Each accepted request has one queue entry, at most one active delivery claim and one terminal result.
- [x] #2 Exercise disconnection during claim handoff. After uncertain upstream acceptance, a successor records one indeterminate terminal result and sends zero additional inference requests.
- [x] #3 Test fleet capacity, cancellation and the no-option deadline through both ingress endpoints, including an unreachable host.
- [x] #4 Both ingress paths preserve policy, ticket, sequence and limits; the forwarder never owns independent pending work.
- [x] #5 A slow/refused or unreachable peer cannot block another admissible provider; exact one-time reservation and unknown-acceptance fixtures prove isolation.
- [x] #6 Forwarder authenticates to the writer and preserves verified caller scope, ticket cancellation and deadlines; no caller-supplied header grants owner or manager authority.
- [x] #7 Duplicate start or stale router incarnation cannot submit under current authority; after lost ingress acknowledgment the forwarder never replays an ambiguously accepted POST as fresh work.
<!-- AC:END -->

## Implementation Plan

<!-- SECTION:PLAN:BEGIN -->
Run one writer with direct ingress and an authenticated, queue-free forwarder. Reverify the original caller at the writer. Bind expiry at first ingress, restrict routes and bound relay bytes and duration. Verify exactly one POST across redirects, connection loss and slow writes. Exercise scope, events, cancellation, independent progress and forwarding through a managed private recipe.

For writer restart, anchor admission before any queue acknowledgment and possible use before the first upstream effect. Keep ticket, scope, epoch, queue sequence and expiry. Journal the complete original manager offer for each activation and dispatch, or unmanaged destination and digest. Keep bodies out of the journal. Hold admission publication through asynchronous persistence outside scheduler locks. Retain ticket and manager operation watermarks across restart.

Acquire the externally fenced writer grant and verify independently anchored journal heads before listening. Persist one terminal and event sequence before publication. Restore scoped ticket/event lookup. Accepted, definitely unissued work can end cancelled. Possible use gets one indeterminate terminal. Reconcile the exact original manager effect; no missing record or bare sequence number proves retirement. Retain exact settlement proof until durable writer adoption and acknowledgment. A pending unmanaged use fences its physical domain. Preserve unresolved evidence under compaction. Other eligible domains continue.

Crash before and after admission and possible-use commits. Exercise both ingress paths, duplicate starts, late writes, lost acknowledgments, stale incarnations and restarted scoped cancellation. Count terminals, physical releases and upstream POSTs separately.
<!-- SECTION:PLAN:END -->

## Implementation Notes

<!-- SECTION:NOTES:BEGIN -->
[Protected forwarding](https://github.com/ArborealML/Inference-Router/pull/109) qualified original delivery, shared capacity, forged-scope refusal, scoped cancellation and lost acknowledgments. Both ingress paths applied their no-option deadline to an unavailable target.

[Writer recovery](https://github.com/ArborealML/Inference-Router/pull/114) landed at cb88217. [Final CI](https://github.com/ArborealML/Inference-Router/actions/runs/46175299257) passed 2,720 standard and all eight isolated executable cases. Killing only the writer preserved manager and backend identities. For originals from either ingress, the replacement cancelled unissued work, retained one indeterminate outcome for possible use and preserved a completed terminal. Another host served before the original physical use retired. The stale writer refused startup and neither ingress replayed an ambiguous request.

Review at 21ce711 found an unavailable signer could strand protected offers. The issuer-bound signer survives TLS rotation and lost acknowledgment. Correction 88f8995 checks its live capability before recording activation or dispatch. Later expiry needs signed no-effect proof. All 27 focused cases passed at integrated 22fb802. The transport trusts the pinned mutual-TLS manager and the manager verifies the adoption proof. Commission both signer pins before deployment. TASK-124 owns installed two-host evidence.
<!-- SECTION:NOTES:END -->
