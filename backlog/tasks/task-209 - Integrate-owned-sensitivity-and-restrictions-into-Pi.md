---
id: TASK-209
title: "Integrate owned sensitivity and restrictions into Pi"
status: To Do
assignee:
  - '@gpt-6.2-astra'
created_date: '2026-11-27'
updated_date: '2026-11-28T11:08:00Z'
labels: []
milestone: m-19
dependencies:
  - TASK-184
  - TASK-207
  - TASK-208
priority: high
ordinal: 209000
---

## Description

<!-- SECTION:DESCRIPTION:BEGIN -->
Pi remains an AIR client. Associate ordinary and auxiliary calls with the externally established session/policy group, expose effective sensitivity and restrictions, and request escalation/de-escalation through AIR's minimal policy API. No agent sandbox, identity issuer or client route scorer.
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
<!-- AC:END -->

## Implementation Plan

<!-- SECTION:PLAN:BEGIN -->
Use the writer’s existing caller verifier for inference, scoped catalog, status, ticket events and cancellation. Treat X-Inference-Policy-Group as a lookup key. Start with preprovisioned groups. Discovery requires an existing verified group, so handle missing or stale enrollment before registering a provider. A new root requires separate external authority. Read sensitivity and revision from scoped status.

Bind the group to the verified session or branch independently of Pi’s routing thread. A summary keeps its own routing ID. A fork, restored session or inherited callback must obtain its authorized association before any transcript leaves Pi. Preserve the selected model across tool continuations and retries. Revalidate capability, policy and context before transport, including direct registry calls and manual or automatic summaries. Keep authorization material out of request bodies and session history.

Escalate using the existing operation ID and expected-revision API. Hold dependent inference through durable acknowledgment. On lost acknowledgment, resolve the original operation and read current policy before release. Lowering stays unavailable to inference credentials. Refresh eligible models and numeric context after a policy change. Exercise the pinned Pi RPC fixture with two independent groups, concurrent branches, fake private/commercial capture and zero unauthorized writes. TASK-188 verifies the generated install artifact and TASK-186 qualifies near-window turns before deployment.
<!-- SECTION:PLAN:END -->

## Implementation Notes

<!-- SECTION:NOTES:BEGIN -->
The scoped client plan went to independent review on November 28. A packaged Pi RPC fixture is available for continuation, retry and summary tests without touching a live session. TASK-188 records the deployed profile-header difference.
<!-- SECTION:NOTES:END -->
