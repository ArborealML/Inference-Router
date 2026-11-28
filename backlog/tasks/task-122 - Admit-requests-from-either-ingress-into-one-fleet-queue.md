---
id: TASK-122
title: Admit requests from either ingress into one fleet queue
status: In Progress
assignee:
  - '@gpt-6.2-sol-release'
created_date: '2026-11-18T20:32:00Z'
updated_date: '2026-11-28T15:57:00Z'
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
- [ ] #1 Send concurrent requests through two ingress routers. Each accepted request has one queue entry, at most one active delivery claim and one terminal result.
- [ ] #2 Exercise disconnection during claim handoff. After uncertain upstream acceptance, a successor records one indeterminate terminal result and sends zero additional inference requests.
- [ ] #3 Test fleet capacity, cancellation and the no-option deadline through both ingress endpoints, including an unreachable host.
- [ ] #4 Both ingress paths preserve policy, ticket, sequence and limits; the forwarder never owns independent pending work.
- [ ] #5 A slow/refused or unreachable peer cannot block another admissible provider; exact one-time reservation and unknown-acceptance fixtures prove isolation.
- [ ] #6 Forwarder authenticates to the writer and preserves verified caller scope, ticket cancellation and deadlines; no caller-supplied header grants owner or manager authority.
- [ ] #7 Duplicate start or stale router incarnation cannot submit under current authority; after lost ingress acknowledgment the forwarder never replays an ambiguously accepted POST as fresh work.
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
[Protected forwarding](https://github.com/ArborealML/Inference-Router/pull/109) at 15ff163 passed 41 checks including fresh Native AOT writer and forwarder processes. [Hosted run](https://github.com/ArborealML/Inference-Router/actions/runs/46165053077) passed five of six executable cases. The managed case returned 200 before its socket assertion failed. Its prompt allowed immediate retirement. Hold the original use through socket readback, then verify retirement separately. Review at 31e4476 found unverified oversized chunked uploads, incomplete managed recipe coverage and unbounded pre-header waits relative to the role deadline. The direct listener emitted an empty 413 and the forwarder a 502. Verify structured 413s and mirrored scoped operations. The 705ae28 correction holds the exact socket for observation. Writer recovery review at 31e4476 also found the existing live client treats a bare sequence floor as retirement. Remove that inference and test receipt compaction, stale writers and holes in the sequence. TASK-51 owns the ordinary no-option deadline. TASK-124 owns two-host qualification.
<!-- SECTION:NOTES:END -->
