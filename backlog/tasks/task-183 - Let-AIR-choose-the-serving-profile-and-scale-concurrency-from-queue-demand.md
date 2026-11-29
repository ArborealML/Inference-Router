---
id: TASK-183
title: Let AIR choose the serving profile and scale concurrency from queue demand
status: In Progress
assignee:
  - '@gpt-6.2-sol-config'
created_date: '2026-11-25T07:49:00Z'
updated_date: '2026-11-29T00:46:00Z'
labels: []
milestone: m-22
dependencies:
  - TASK-203
references:
  - src/Arboreal.InferenceRouter/RouterCore.Admission.cs
  - src/Arboreal.InferenceRouter.Server/ProtectedIngressProtocol.cs
priority: high
ordinal: 175000
---

## Description

<!-- SECTION:DESCRIPTION:BEGIN -->
Add strict numeric context-floor and independent fit/admission reporting without breaking existing explicit named-profile semantics. Client names model and optional hard floor; AIR chooses suitable qualified recipe for numeric mode. Elective optimization is separate.
<!-- SECTION:DESCRIPTION:END -->

## Acceptance Criteria
<!-- AC:BEGIN -->
- [ ] #1 A fitting verified resident serves without relaunch; busy preferred route cannot hide other eligible ready alternatives.
- [ ] #2 Candidate floor is max(client minimum, rendered input plus enforced output/reasoning and reserve); reject malformed/repeated/overflow/conflicting fields and qualify exact or conservative counts.
- [ ] #3 Additive numeric API preserves documented explicit legacy profile semantics; ambiguous exact recipe refuses. No legacy header retirement before supported installed client migration.
- [ ] #4 Report context, physical lanes, admission target, active/reserved and available capacity separately; admission target does not reclaim physical KV allocation.
- [ ] #5 Busy compatible resident does not force context escalation; compare eligible alternatives or wait under independent policy.
- [ ] #6 Numeric-mode fixtures preserve existing recipe-bound conformance and never grant unqualified lanes; actual new launch enablement waits for the applicable host/conformance contracts.
- [ ] #7 SPEC §§5–7, 10, 14 pin fit and compatibility; capture fixtures exercise local-only count/tokenize without external disclosure.
- [ ] #8 Existing catalog/status/CLI/monitor distinguish required and allocated context, physical lanes, admission target and actual occupancy using shared bounded read models.
<!-- AC:END -->

## Implementation Plan

<!-- SECTION:PLAN:BEGIN -->
Add a separately advertised automatic context mode. Freeze the final request bytes and original ticket once. Check eligibility before counting, outside the queue lock and before occupying or stopping a backend. Bound work by the applicable host budget and original deadline. Prove input, output, continuation growth and slack. Apply the greater of that demand and any intentional minimum. Reuse a fitting resident; if busy, try independently eligible capacity or wait. Choose the smallest qualified tier when context is insufficient. Cross-tier counting requires separately qualified equivalence for the implementation, tokenizer, template and effective settings, followed by a fresh positive receipt on the selected worker. A cold route requires an authorized independent counter. Forward the identical bytes once. Keep named and explicit-only clients compatible. Qualify cancellation, retries, cold and busy cases, alternative candidates and denial before disclosure.
<!-- SECTION:PLAN:END -->

## Implementation Notes

<!-- SECTION:NOTES:BEGIN -->
The [explicit-floor preview](https://github.com/ArborealML/Inference-Router/pull/138) passed 115 focused router cases. Its opt-in meter covers only the qualified subset. Ordinary forced-tool and repeated-result requests exposed errors in the installed counter. The [native proof](https://github.com/ArborealML/project-maya/pull/3) matched measured generation on all three replays. Cross-recipe compatibility and cold counting require separate evidence. A model name or template alone cannot authorize either.
<!-- SECTION:NOTES:END -->
