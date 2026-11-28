---
id: TASK-228
title: Represent render-node-only GPU access in managed Docker recipes
status: Ready for Review
assignee:
  - '@gpt-6.2-astra'
created_date: '2026-11-28T20:49:00Z'
labels: []
milestone: m-6
dependencies: []
priority: high
ordinal: 227000
---

## Description

<!-- SECTION:DESCRIPTION:BEGIN -->
Review the candidate that lets the managed catalog describe the verified Vulkan launch. The installed AIR config validator accepts the HIP recipe with a compute device and DRM render node but rejects the working Vulkan recipe containing only the render node. Preserve the narrower physical grant through enrollment.
<!-- SECTION:DESCRIPTION:END -->

## Acceptance Criteria
<!-- AC:BEGIN -->
- [ ] #1 TOML and JSON can declare a nonempty set of canonical DRM render nodes without the HIP compute device. Existing valid HIP and NVIDIA forms retain their exact projection.
- [ ] #2 Reject a standalone compute device, an empty list, duplicates, noncanonical or unrelated device paths and simultaneous NVIDIA and raw-device declarations before any daemon operation.
- [ ] #3 Verify the proposed container device mappings, their plan identity and exact readback. An added or missing device cannot satisfy the approved recipe. The shipped CLI validates the peer-shaped configuration offline.
<!-- AC:END -->

## Implementation Plan

<!-- SECTION:PLAN:BEGIN -->
Inspect the shared device parser, projection digest and runtime comparison for raw device mappings. Keep one explicit path list. Accept only distinct canonical render nodes with optional HIP compute device. Update SPEC and the existing projection fixtures. Exercise loaded configuration and emitted Docker create settings, including malformed inputs and differing approved device sets. Re-run the same installed-config controls with a published binary. Review of e44ae49 confirmed generic enrollment compares both the plan digest and frozen create intent. Preserve declared order, existing numeric grammar and both NVIDIA exclusion checks. Verify mapping path and permission drift on adoption. Keep the older NVIDIA pair topology restricted. Physical device enforcement needs its own host evidence. Manager commissioning and both-host routing remain part of the peer deployment task.
<!-- SECTION:PLAN:END -->

## Implementation Notes

<!-- SECTION:NOTES:BEGIN -->
[Render-node support](https://github.com/ArborealML/Inference-Router/pull/128) passed 556 focused Release tests and Native AOT publication. The pinned CLI accepted both complete peer configurations and their individual engine inputs in TOML and JSON on the real host. The original reader refused the Vulkan list. Negative controls refused empty, duplicate, unrelated and compute-only grants. Independent review and hosted CI precede integration.
<!-- SECTION:NOTES:END -->
