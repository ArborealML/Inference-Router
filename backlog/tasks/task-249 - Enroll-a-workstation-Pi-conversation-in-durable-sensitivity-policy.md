---
id: TASK-249
title: Enroll a workstation Pi conversation in durable sensitivity policy
status: Blocked
assignee:
  - '@gpt-6.2-astra'
created_date: '2026-11-29T10:40:00Z'
updated_date: '2026-11-29T14:30:00Z'
labels: []
milestone: m-19
dependencies:
  - TASK-251
priority: high
ordinal: 248000
---

## Description

<!-- SECTION:DESCRIPTION:BEGIN -->
The owner must authenticate the host installation and approve the selected group in TASK-251. The integrated binary, the checked installation command and the isolated Pi launcher are ready. After the command runs, verify the original conversation through its peer extension and resume the same conversation.
<!-- SECTION:DESCRIPTION:END -->

## Acceptance Criteria
<!-- AC:BEGIN -->
- [ ] #1 Before the first prompt, a genuine fresh stock Pi launch obtains a confirmed insensitive policy through the user launcher with no per-session hand configuration.
- [ ] #2 A resumed or derived conversation retains its group. An already-open legacy conversation can receive an explicit owner-bound migration without resetting an existing sensitive group.
- [ ] #3 Only the independently authenticated human may approve lowering, scoped to the exact group and revision. Agent escalation, stale approvals, ambiguous retries and restart preserve the effective policy.
- [ ] #4 A second extension observes off, on and approved off in a live enrolled session; protected local inference continues on its authorized destination and existing unrelated routing stays usable.
<!-- AC:END -->

## Implementation Plan

<!-- SECTION:PLAN:BEGIN -->
Connect the existing owned policy writer and scoped Pi transport to a workstation issuer. Keep the live scheduler and lifecycle owner. Enroll a positively verified private destination. Authenticate fresh launches, preserve lineage across resume, and migrate existing conversations only through explicit human authorization. Delegate human verification to the operating system. Demonstrate fresh off, user on/off, peer visibility, refusal of agent lowering and protected local inference before cutover. The deployment design is under independent review.
<!-- SECTION:PLAN:END -->

## Implementation Notes

<!-- SECTION:NOTES:BEGIN -->
The [integrated change](https://github.com/ArborealML/Inference-Router/pull/182) passed 45 focused server tests at ce4114c and produced a native executable. The installed Pi and peer extension passed isolated off/on/off, transcript continuity and tool checks. The installer passed seven fixture checks and the service manager validated all three generated units. The review confirmed independent authorization of effective lowering. TASK-252 and TASK-253 track history integrity and same-lease redelivery. Old experimental groups without provable initial enrollment fail closed and require operator re-enrollment. The target is a first installation. The exact command and rollback are in the private handoff.
<!-- SECTION:NOTES:END -->
