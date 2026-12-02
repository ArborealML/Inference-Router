---
id: TASK-209
title: Integrate owned sensitivity and restrictions into Pi
status: Testing
assignee:
  - '@gpt-6.2-sol-config'
created_date: '2026-11-27'
updated_date: '2026-12-02T09:31:00Z'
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
Implement session sensitivity changes on the installed authenticated inference path. The read-only command is delivered; an ordinary session cannot assert a confirmed policy. Pi associates ordinary and auxiliary requests with the externally established session and policy group, exposes effective sensitivity and restrictions, and uses the minimal AIR policy API. Agent sandboxing, identity issuance and subscription work are separate.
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
Support a user command and agent tool that raise sensitivity through the authenticated group and wait for its confirmed revision. A genuinely new authorized root defaults insensitive. Refuse an unbound request explicitly. Block dependent commercial, ordinary and auxiliary sends on failed escalation. Enforce inherited policy for continuations, compaction and forks, including after reload. Keep lowering disabled without separately verified human authority. Exercise the installed package in a fresh Pi session against private and commercial capture endpoints. Verify visible state and the peer-extension read against actual request routing.

Register both slash spellings locally. Read current group state before off. Confirm already-insensitive groups immediately. For a sensitive group, retain its policy while an independently approved change is pending and require a newer authenticated group revision before releasing its send guard.
<!-- SECTION:PLAN:END -->

## Implementation Notes

<!-- SECTION:NOTES:BEGIN -->
The [read-only Pi extension query](https://github.com/ArborealML/Inference-Router/pull/137) merged at 71bec40 after [all hosted checks](https://github.com/ArborealML/Inference-Router/actions/runs/46205389355) passed. Independent review prompted a fix that orders overlapping queries across a policy change. Isolated Pi RPC verified both extension load orders, session changes and invalidation. A separate additive build of the installed extension passed the same RPC fixture and retained every preexisting byte outside the reader addition. The installed reader supports extension queries. The installed [command](https://github.com/ArborealML/Inference-Router/pull/150) ran in fresh stock and launcher sessions. The [request capability correction](https://github.com/ArborealML/Inference-Router/pull/152) passed a live hosted stream selected through Pi. Full policy rollout requires scoped inference, installed parity and near-window isolation.

The [user controls candidate](https://github.com/ArborealML/Inference-Router/pull/177) passed three isolated Pi RPC sensitivity tests and the existing accounting regression after integration. The deployed peer extension guard in an isolated Pi run followed confirmed off, on, pending and approved off with zero inference requests. Fresh root and exact late binding for a resumed session are qualified on loopback. Installed verification awaits production enrollment.

After drain-first restart, running and installed binaries matched. A fresh sensitive Pi turn received 403 private_route_unavailable in 1 ms without a ticket header. Trusted local Pi streamed to stop; backend reported the requested model loaded at 524288 tokens, one slot.
<!-- SECTION:NOTES:END -->
