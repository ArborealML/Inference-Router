---
id: TASK-231
title: Report physical completion from the measured HIP and Vulkan backends
status: In Progress
assignee:
  - '@gpt-6.2-sol-config'
created_date: '2026-11-28T21:55:00Z'
updated_date: '2026-11-28T22:08:00Z'
labels: []
milestone: m-6
dependencies: []
priority: high
ordinal: 230000
---

## Description

<!-- SECTION:DESCRIPTION:BEGIN -->
Implement backend release reporting for the measured serial HIP worker and threaded Vulkan server. The two peer engines already stream physical responses. Managed serving must associate the accepted HTTP connection with every native use before retiring it.
<!-- SECTION:DESCRIPTION:END -->

## Acceptance Criteria
<!-- AC:BEGIN -->
- [ ] #1 Use the existing protected broker for roster, state and application requests. Bind each original use to the exact accepted descriptor, handler, worker, backend artifacts and native task or generation legs.
- [ ] #2 In both backends, hold a native release after visible output or a cancelled client. The same physical domain stays fenced until the original work has ended, including queued, in-flight and asynchronously issued device operations.
- [ ] #3 A changed source, cross-request completion, lost acknowledgment, reused descriptor or unsupported launch cannot retire another use. Ensure ordinary backend operation remains available outside the commissioned integration.
- [ ] #4 Build pinned adapters and exercise real readiness, streaming and cancellation on each measured backend. Confirm one durable retirement, no replay and independent provider progress. Retain exact host and artifact receipts.
<!-- AC:END -->

## Implementation Plan

<!-- SECTION:PLAN:BEGIN -->
Reuse the existing native terminal protocol and connection-per-use relay. Preserve the measured models, flags and device mappings. Capture the worker generation before dispatch. Distinguish handler return, native slot release and completed GPU work. Check concurrent task queues, cancellation before dispatch, outstanding device work, worker exit and socket lifetime. Protect the shared implementation libraries as well as the launcher. Use isolated source and output trees during preparation. Integrate only after the reviewed native hooks and physical evidence agree.
<!-- SECTION:PLAN:END -->

## Implementation Notes

<!-- SECTION:NOTES:BEGIN -->
Plan review found the serial HIP worker can enqueue after visible output. Join all producers before checked device synchronization. The Vulkan scheduler must retain cancelled and popped task identities through slot cleanup and checked completion on each participating device. Register dispatched legs before forwarding and seal their set before reporting release. The incumbent stays in place until physical qualification. Both unmodified backends rebuilt independently from isolated sources. The derived HIP worker arguments match the measured launch.
<!-- SECTION:NOTES:END -->
