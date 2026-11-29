---
id: TASK-250
title: 'Decision: Choose host access for tools in a protected workstation conversation'
status: Done
assignee:
  - '@gpt-6.2-astra'
created_date: '2026-11-29T11:23:00Z'
updated_date: '2026-11-29T14:08:00Z'
labels: []
milestone: m-19
dependencies: []
priority: high
ordinal: 249000
---

## Description

<!-- SECTION:DESCRIPTION:BEGIN -->
The owner directed the coordinator to proceed with the proposed isolated tool environment. Preserve the same conversation and the owner’s shell. Restrict the conversation tools’ access to host administration and to the independent approval channel.
<!-- SECTION:DESCRIPTION:END -->

## Acceptance Criteria
<!-- AC:BEGIN -->
- [x] #1 The owner chooses the agent tool scope for the protected session. The coordinator records how that scope affects the human-only approval boundary and proceeds with the applicable deployment.
<!-- AC:END -->

## Implementation Notes

<!-- SECTION:NOTES:BEGIN -->
The [implemented policy contract](https://github.com/ArborealML/Inference-Router/pull/177) requires independent human approval. Proceed with a confined launch and verify the live session separately.
<!-- SECTION:NOTES:END -->
