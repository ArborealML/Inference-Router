---
id: TASK-227
title: >-
  Decision: Stage the first peer checkpoint and reserve an optional GPU fit
  window
status: Done
assignee:
  - '@claire'
created_date: '2026-11-28T19:15:00Z'
updated_date: '2026-11-28T19:33:00Z'
labels: []
milestone: m-6
dependencies: []
ordinal: 226000
---

## Description

<!-- SECTION:DESCRIPTION:BEGIN -->
The owner authorized inspection, checkpoint staging and the necessary peer qualification runs. The coordinator followed the inference setup to the model directory and checked the protected archive. Hardware results belong to the physical qualification task.
<!-- SECTION:DESCRIPTION:END -->

## Acceptance Criteria
<!-- AC:BEGIN -->
- [x] #1 Record the completed peer inventory, including whether both exact catalog payloads are available.
- [x] #2 Record whether to transfer the 27B checkpoint or defer. Any later idle GPU test requires an approved window, compatible verified payload and recipe, the existing lock and a thirty-minute limit.
<!-- AC:END -->

## Implementation Notes

<!-- SECTION:NOTES:BEGIN -->
The operator authorized access to the peer and the necessary qualification runs. The coordinator read both model stores over SSH and started staging the configured 27B checkpoint, Flash Next IQ3_S and its pack. The peer’s older Flash Next second shard has the same recorded SHA-256 as the target and can be reused after full verification. The transfer and bounded fit work are owned by [physical cluster qualification](../milestones/README.md). This decision closes authorization only.

The permission scope and two-ingress witness are recorded in [the qualification board change](https://github.com/ArborealML/Inference-Router/pull/123).
<!-- SECTION:NOTES:END -->
