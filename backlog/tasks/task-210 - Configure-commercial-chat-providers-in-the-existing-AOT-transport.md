---
id: TASK-210
title: Configure commercial chat providers in the existing AOT transport
status: In Progress
assignee:
  - '@gpt-6.2-sol-release'
created_date: '2026-11-27'
updated_date: '2026-11-28T21:30:00Z'
labels: []
milestone: m-20
dependencies:
  - TASK-187
  - TASK-122
priority: high
ordinal: 210000
---

## Description

<!-- SECTION:DESCRIPTION:BEGIN -->
One protected writer now serves managed private requests and permitted metered requests through both ingresses. Remaining work covers provider mappings, credential and reload behavior, trust and response identity, and deadlines for first meaningful output.
<!-- SECTION:DESCRIPTION:END -->

## Acceptance Criteria
<!-- AC:BEGIN -->
- [x] #1 Two disabled-by-default example provider definitions load through the same AOT binary with configured origin, credential reference, model mapping, capabilities, price and cap.
- [x] #2 Explicit model equivalence and required parameter semantics are checked; backup substitution is disabled where required and actual served identity is verified.
- [ ] #3 Standard usage needs no mapping. Provider configuration maps demonstrated response header or JSON fields to usage, errors and reported charges with explicit currency, units and provenance. Missing or malformed values stay unknown.
- [ ] #4 Credentials stay outside definitions/logs, redirects disabled by default, outbound headers allowlisted; validated reload freezes admitted configuration and revalidates revocations.
- [x] #5 Observe terminal usage, actual model, error versus sentinel and first semantic output separately; byte relay and legacy completions remain compatible.
- [x] #6 Tests cover malformed mapping, missing/invalid/zero, overflow, bounds and same-binary smoke; SPEC §§5–7, 9–10, 14 and README distinguish implemented from planned.
- [ ] #7 Transport classifies every owned-policy/hybrid destination, including legacy remote and count/tokenize; refuse unknown trust. Commercial sends require bound authorization; private sends require positive trust and current policy. Capture fixtures use fake permits.
- [ ] #8 Missing or wrong authoritative identity withholds semantic output. A later identity conflict ends further output, records partial failure, retains liability and forbids replay. Unsupported protocols refuse strict routing.
- [ ] #9 Controlled clock bounds first meaningful output and strict identity verification even with keepalives; wrong/unknown identity refuses before semantic relay and retains unsettled exposure.
- [x] #10 One protected writer serves private manager-backed and permitted metered requests from the same queue through either ingress. Private-only startup works independently.
<!-- AC:END -->

## Implementation Plan

<!-- SECTION:PLAN:BEGIN -->
One ServerApp.Build owns both listeners, queue, policy, spend, managers and commercial dispatcher. Bind commercial session epoch, writer reservation, manifest and each manager incarnation. Replacement rejects even a newly numbered offer from the previous incarnation at activation, dispatch and worker handoff.

Persist admission before acknowledgment and possible use before effect. Freeze manager operation, ticket, scope, revision, recipe, route, incarnation, expiry and exact framed bytes. Consume its one-use policy and session claim before the first manager HTTP write, including headers. Carry the original ingress expiry through activation and dispatch. Cancellation after possible submission keeps the original obligation until exact retirement or durable transfer. Readback may outlive expiry. Never reoffer an uncertain request.

Preserve paid permission, nonsensitive unrestricted group/scope, equivalence, tariff, maximum liability, bytes, credential epoch and rate fences. Keep network waits outside ordered capacity, spend, group and session locks. Handle authenticated escalation on the authority session. Bind epoch, manifest, store, group, grant, operation and expected revision. Invoke the existing local escalation. Acknowledge after durable head and local publication. Keep heartbeats independent.

Qualify the published writer and forwarder with a separate shipped manager, controlled worker, exact socket and HTTPS capture. Use one mutable paying group, distinct bearer permissions, exact request identities and both listeners. Hold each provider in turn while the other progresses. Verify revocation before first HTTP bytes, sensitivity refusal before commercial contact, rejection of stale incarnations, and crash or acknowledgment loss at both manager and account boundaries with one terminal and zero replay. Real deployment and billing qualify separately.
<!-- SECTION:PLAN:END -->

## Implementation Notes

<!-- SECTION:NOTES:BEGIN -->
[Combined routing](https://github.com/ArborealML/Inference-Router/pull/122) and [successor retirement](https://github.com/ArborealML/Inference-Router/pull/124) landed. Hosted checks verified overlapping private and metered inference in both directions. Restart transferred metered retirement and fenced stale operations. The same suite passed private-only forwarding. [Stock results](https://github.com/ArborealML/Inference-Router/actions/runs/46199485563)
<!-- SECTION:NOTES:END -->
