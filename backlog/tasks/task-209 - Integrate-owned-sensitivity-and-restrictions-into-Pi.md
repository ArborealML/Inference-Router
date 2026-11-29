---
id: TASK-209
title: Integrate owned sensitivity and restrictions into Pi
status: In Progress
assignee:
  - '@gpt-6.2-sol-config'
created_date: '2026-11-27'
updated_date: '2026-11-29T00:29:00Z'
labels: []
milestone: m-19
dependencies:
  - TASK-184
  - TASK-207
  - TASK-208
references:
  - tools/pi-air/index.mjs
  - src/Arboreal.InferenceRouter/RouterCore.OwnedPolicy.cs
priority: high
ordinal: 209000
---

## Description

<!-- SECTION:DESCRIPTION:BEGIN -->
Implement the user-visible sensitivity read on the existing confirmed-state bridge. Pi associates ordinary and auxiliary requests with the externally established session and policy group, exposes effective sensitivity and restrictions, and uses the minimal AIR policy API. Agent sandboxing, identity issuance and subscription work are separate.
<!-- SECTION:DESCRIPTION:END -->

## Acceptance Criteria
<!-- AC:BEGIN -->
- [ ] #1 Ordinary and auxiliary requests, fork/restore/compaction carry authorized group identity and restrictions; supported Pi integration cannot bypass AIR selection.
- [ ] #2 Escalation waits for durable AIR acknowledgment before dependent inference; failed escalation blocks dependent inference.
- [ ] #3 Pi displays effective sensitivity and affected transcript/group scope; de-escalation uses externally authorized privileged operation, never an inference tool credential.
- [ ] #4 Eligibility-filtered catalog controls conversation ceiling; warn/refuse or compact privately when eligibility shrinks.
- [ ] #5 Pinned Pi API and outbound hook fixtures cover both paths, retries and restore; Installed safety and parity gate production Pi release.
- [ ] #6 Production policy-client enablement requires qualified integrated egress or positively trusted private-only configuration; negative captures cover ordinary, auxiliary, reload and rollback paths. No unguarded legacy send.
- [ ] #7 Both outbound paths consume advertised capability semantics without engine-name-specific provider payload exceptions; preserve supported local behavior and explicitly refuse required unsupported semantics.
- [x] #8 A second Pi extension can query the effective AIR-confirmed sensitivity for its current session on load and after a policy change or session switch. Unverified values display unknown.
<!-- AC:END -->

## Implementation Plan

<!-- SECTION:PLAN:BEGIN -->
Register /sensitivity for bound and unbound sessions. Read the effective level through the existing session query, explain unknown, and verify command discovery and output in fresh Pi RPC. Bind the external credential and existing group before launcher discovery or provider registration. Use scoped catalog and status. Return coherent effective restrictions, policy revision, eligible capabilities and numeric limits. Key caches by caller scope and eligibility. A missing group, altered origin/API or restored unapproved provider blocks dispatch. Separate conversation ceiling, caller floor and actual demand.

Verify both Pi provider entry points against pinned SDK behavior. Refuse conflicting provider overlays. Enforce the final boundary at the transport because an extension hook error can be swallowed. Preserve ordinary tool and reasoning semantics through an explicitly qualified private payload dialect. Advertise supported capabilities and refuse unsupported required behavior. Limit optional telemetry to the advertised surface.

Associate each branch with verified authority. Reauthorize continuations, retries, children, summaries, forks and restores before sending. Keep the captured model and each summary’s distinct thread ID. Serialize escalation across the group. A lost acknowledgment retries the same operation and original expected revision. Require its matched outcome and current effective state. Preserve possible exposures across the first-write race. Lowering requires separate external authority.

Exercise real Pi RPC against private and commercial capture servers, including redirection, direct registry calls and configuration overlays. After a policy change, recheck eligibility and fit before private compaction. A missing safe automatic hook requires refusal or manual compaction. Qualify generated package bytes and an isolated loaded process before deployment.
<!-- SECTION:PLAN:END -->

## Implementation Notes

<!-- SECTION:NOTES:BEGIN -->
The [read-only Pi extension query](https://github.com/ArborealML/Inference-Router/pull/137) merged at 71bec40 after [all hosted checks](https://github.com/ArborealML/Inference-Router/actions/runs/46205389355) passed. Independent review prompted a fix that orders overlapping queries across a policy change. Isolated Pi RPC verified both extension load orders, session changes and invalidation. A separate additive build of the installed extension passed the same RPC fixture and retained every preexisting byte outside the reader addition. The installed reader supports extension queries. The installed [command](https://github.com/ArborealML/Inference-Router/pull/150) ran in fresh stock and launcher sessions. The [request capability correction](https://github.com/ArborealML/Inference-Router/pull/152) passed a live hosted stream selected through Pi. Full policy rollout requires scoped inference, installed parity and near-window isolation.
<!-- SECTION:NOTES:END -->
