---
id: TASK-232
title: Honor the original configured deadline for slow managed inference
status: Preparing
assignee:
  - '@gpt-6.2-astra'
created_date: '2026-11-28T22:21:00Z'
labels: []
milestone: m-18
dependencies: []
priority: high
ordinal: 231000
---

## Description

<!-- SECTION:DESCRIPTION:BEGIN -->
The writer imposes a fixed two-minute operation deadline on both model activation and inference. The standalone manager cancels in-flight work when that deadline expires. On the measured peer the 27B backend took about 268 seconds from input preparation to a ready roster. The Flash backend took 272.5 seconds from a ready roster to its original completed response. The same requests can exceed the manager cap even when their configured budgets and original ticket permit them.
<!-- SECTION:DESCRIPTION:END -->

## Acceptance Criteria
<!-- AC:BEGIN -->
- [ ] #1 A valid slow activation or dispatch can finish within its approved configuration and original writer deadline, including through forwarded ingress. The short transport setup timeouts remain separately bounded.
- [ ] #2 A shorter caller, ticket, configuration or authenticated manager limit always wins. Recovery and retries cannot extend the original deadline, repeat physical work or free an unresolved use.
- [ ] #3 Exercise activation and dispatch on both sides of the former two-minute boundary with controlled time. On the installed peer record readiness, first output and terminal times for the two original Qwen requests.
<!-- AC:END -->

## Implementation Plan

<!-- SECTION:PLAN:BEGIN -->
Cap each signed offer at the original ingress cutoff, the authenticated five-minute manager limit from offer time, and any shorter whole-operation limit. Preserve the original cutoff in Tune admission and version its policy digest. Keep queue expiry, selected startup, first stream body byte or completed nonstream response, and idle limits separately enforceable. Headers alone cannot establish first output. Keep control and upload bounded. Preserve persisted offers and recovery identities. Test both sides of 120 seconds, shorter caller deadlines, headers-only streams, loss of acceptance and zero duplicate operations or samples. Qualify the installed peer through TASK-124.
<!-- SECTION:PLAN:END -->
