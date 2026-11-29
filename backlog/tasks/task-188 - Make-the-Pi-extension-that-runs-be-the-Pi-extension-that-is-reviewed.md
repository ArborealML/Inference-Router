---
id: TASK-188
title: Make the Pi extension that runs be the Pi extension that is reviewed
status: Preparing
assignee:
  - '@gpt-6.2-sol-release'
created_date: '2026-11-25T10:50:00Z'
updated_date: '2026-11-29T01:40:00Z'
labels: []
milestone: m-19
dependencies: []
priority: high
ordinal: 180000
---

## Description

<!-- SECTION:DESCRIPTION:BEGIN -->
The launcher selects an installed AIR entry for Pi and its subagents. The tracked installer embeds the catalog helper when producing that entry. Compare the installed bytes with the generated artifact from a specified commit. Reconcile the deployed behavior before rollout, then qualify a fresh isolated Pi session using the same launcher.
<!-- SECTION:DESCRIPTION:END -->

## Acceptance Criteria
<!-- AC:BEGIN -->
- [ ] #1 A fresh Pi session loads an entry byte-identical to the install artifact generated from a named repository commit.
- [ ] #2 The proof is a hash comparison shown in the task, not a file name.
- [ ] #3 The launcher installs from the tracked copy rather than a private tree.
<!-- AC:END -->

## Implementation Notes

<!-- SECTION:NOTES:BEGIN -->
The installed 40,499-byte entry matched its byte-exact reconstruction (SHA-256 885191605d54da2e9f2ff2459a2a664390c9b90b350267f9b24737095001a2e7). The 56,123-byte entry generated from 6565573 differs. A fresh comparison on the same 262144-token window found identical outgoing body limits in both bundles: DeepSeek 65536 and Qwen 32768. Main sent an exact four-lane name and the installed bundle sent a preferred name that AIR does not consume. TASK-184 removes both from ordinary Pi requests. Compare priority, session-local warnings and fresh launcher identity before replacing the installed artifact.
<!-- SECTION:NOTES:END -->
