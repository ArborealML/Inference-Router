---
id: TASK-254
title: >-
  Qualify independently authorized resource limits for each managed Docker
  worker
status: Preparing
assignee:
  - '@gpt-6.2-sol-scheduling'
created_date: '2026-11-29T17:04:00Z'
updated_date: '2026-11-29T17:06:00Z'
labels: []
milestone: m-6
dependencies: []
priority: high
ordinal: 253000
---

## Description

<!-- SECTION:DESCRIPTION:BEGIN -->
The current observer requires the worker and its governing cgroup to have identical device and network filters. A normal nonprivileged Docker worker inherits the governing limits and installs an additional device filter. Establish its exact allowed filter chain before the application gains execution, with the existing independent authority and physical-retirement contract.
<!-- SECTION:DESCRIPTION:END -->

## Acceptance Criteria
<!-- AC:BEGIN -->
- [ ] #1 In an isolated guest, a real Docker launch holds before application execution until an independently approved construction transaction validates the exact worker leaf, process identity and effective device and network chains.
- [ ] #2 Independently enforce mutation exclusion through physical retirement. Reject stale enrollment, additional or missing filters, wrong worker, migration and lost custody. An unresolved use stays occupied.
- [ ] #3 The existing identical-filter path, original approved first-resident operation and conservative refusal remain valid. No physical host permissions change during offline qualification.
<!-- AC:END -->

## Implementation Plan

<!-- SECTION:PLAN:BEGIN -->
Begin with the real create-to-start boundary. Identify the stock Docker-to-OCI hook insertion point, who controls it and how the protected construction transaction excludes independent writes before the application runs. Compare with existing observer, supervisor and enrollment entry points and demonstrate a disposable CPU launch held through verified release and retirement. Add the smallest opt-in exact member evidence only after proving that ordering. Reuse retained approval and journal rules; confirm live installation authority separately.
<!-- SECTION:PLAN:END -->

## Implementation Notes

<!-- SECTION:NOTES:BEGIN -->
Independent design review confirmed that Docker allocates the final worker cgroup and OCI device filter during start. Fixing only the observer would trust that result after application execution had already begun. The implementer is preparing the smallest runnable offline pre-execution qualification. Deployment would need separate authority if host permissions or custody change.
<!-- SECTION:NOTES:END -->
