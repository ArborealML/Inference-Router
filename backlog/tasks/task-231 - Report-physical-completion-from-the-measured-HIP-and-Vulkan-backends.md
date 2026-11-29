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
The [candidate](https://github.com/ArborealML/Inference-Router/pull/132) joins producer completion, accepted socket closure and durable retirement. Controlled stock processes passed both release orders and cancellation. One post-retirement manager restart failed intermittently; four diagnostic repeats passed. Cause remains open.

The physical buffered trial used the rebuilt Vulkan 27B worker, a private loopback network and the shipped broker with test-owned authority. Two requests served in order; process DRM readback showed 6.06 GiB resident. Backend logs recorded one 8,192-token slot and two application tasks. The Vulkan streaming run reached the first native task but timed out before the first response prefix. The HIP worker refused startup after its default suffix drafter expanded the configured two-token verification window to four. The adapter checked the expanded value against two. These failures leave physical streaming, held work, installed authority and cross-host progress open.
<!-- SECTION:NOTES:END -->
