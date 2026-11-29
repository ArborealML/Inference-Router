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
The installed entry from the [reviewed Pi release](https://github.com/ArborealML/Inference-Router/pull/146) was 56,761 bytes with SHA-256 5b8e9c9e91ee3fb1cbe73a764220916083a119267c7d8913d35438e3dd538745. An isolated launcher using the generated extension retained output limits of 65536 and 32768. The subsequent [sensitivity command](https://github.com/ArborealML/Inference-Router/pull/150) generated the installed 57,844-byte entry with SHA-256 fc88e32f6a2db685c7db40df91e4368ee9b407b8f8bc7f91e32b38e419337cc4. Fresh stock and launcher processes discovered and invoked it. The private launcher helper remains in use.
<!-- SECTION:NOTES:END -->
