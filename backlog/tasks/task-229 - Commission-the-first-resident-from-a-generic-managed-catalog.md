---
id: TASK-229
title: Commission the first resident from a generic managed catalog
status: Testing
assignee:
  - '@gpt-6.2-astra'
created_date: '2026-11-28T21:12:00Z'
updated_date: '2026-11-28T22:08:00Z'
labels: []
milestone: m-6
dependencies:
  - TASK-228
priority: high
ordinal: 228000
---

## Description

<!-- SECTION:DESCRIPTION:BEGIN -->
The complete peer catalog passes generic frozen-create enrollment. The same two approved AMD targets fail the supplied initial commissioning path because it requires an all-NVIDIA launch. A fresh physical domain needs a supported first-resident path before the existing protected manager can attach.
<!-- SECTION:DESCRIPTION:END -->

## Acceptance Criteria
<!-- AC:BEGIN -->
- [ ] #1 Select one exact engine, model and tier from an authenticated catalog of arbitrary cardinality. Accept only an independently approved first launch bound to the host, catalog head, physical devices, image and frozen create bytes.
- [ ] #2 On an empty, exclusively held host, prove one first launch, closed inference ingress, physical readiness, broker binding and subsequent manager attach. Foreign occupancy, changed devices, altered identity or stale authority permits zero effects.
- [ ] #3 Restart before and after acceptance, create and broker binding. Retain the exact outstanding operation, refuse ambiguity and prove no duplicate process or unapproved substitution.
- [ ] #4 Exercise shipped tools from clean operator inputs through the same startup entrypoint as the manager. Cover render-only, HIP, one and three members. Existing serialized initial plans, refusal rules and journals must read and recover identically.
<!-- AC:END -->

## Implementation Plan

<!-- SECTION:PLAN:BEGIN -->
Implement the reviewed first-launch stage through commissioned manager startup. Select one exact catalog key and install one initial operation in the independent head, held reservation and new format-2 journal. Preserve formats 0 and 1. Verify physical device identity, independently protected vacancy and closed ingress before effects. Promote the same head after applied revision five. Capture the actual process and listener before creating the closed broker and allowing normal attach. Exercise crash cuts, stale approvals, foreign occupancy and competing writers through the shipped executables. The peer cutover requires a recoverable incumbent and confirmed release of its device handles.
<!-- SECTION:PLAN:END -->

## Implementation Notes

<!-- SECTION:NOTES:BEGIN -->
The [candidate](https://github.com/ArborealML/Inference-Router/pull/130) at 7555f29 passed 249 focused cases. All four production Linux binaries published without warnings. The shipped native projector on the peer reproduced both measured Docker requests byte-for-byte and selected one Vulkan 8k resident. The [Linux CI run](https://github.com/ArborealML/Inference-Router/actions/runs/46194929657) passed nine stock cases. All four cold-start cases reached HTTP 200, then waited for a retired entry that the ledger removes. [The correction](https://github.com/ArborealML/Inference-Router/commit/4f5ca69b98fcf4f1388106794580341d7d59449d) observes issuance before release and verifies removal at the advanced head. All four corrected stock cases passed on the peer in an isolated namespace. The candidate also compares inherited Docker settings. Hosted checks and code review are pending. Installed occupancy and backend retirement require separate physical qualification.
<!-- SECTION:NOTES:END -->
