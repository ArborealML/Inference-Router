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
At 7555f29 the [Linux stock run](https://github.com/ArborealML/Inference-Router/actions/runs/46194929657) passed nine cases; four cold starts returned HTTP 200 and then waited for a ledger entry removed at retirement. [The fix](https://github.com/ArborealML/Inference-Router/commit/4f5ca69b98fcf4f1388106794580341d7d59449d) verifies the original issued socket and its removal at a higher ledger revision. All four passed on the peer. [Hosted CI](https://github.com/ArborealML/Inference-Router/actions/runs/46197807003) passed 2,860 regular tests and all 14 stock cases. The production matcher accepted both actual never-started Docker inspections and rejected their altered-capability controls.

Review confirmed the post-launch readiness window bounds each startup’s read-only observation of the same applied resident. Restart can reattach to that resident without a new Create, Start or inference ticket. Issued inference deadlines remain absolute under TASK-232. Protected kernel exclusion and installed admission remain open under this task and TASK-124; a device census alone cannot establish either.
<!-- SECTION:NOTES:END -->
