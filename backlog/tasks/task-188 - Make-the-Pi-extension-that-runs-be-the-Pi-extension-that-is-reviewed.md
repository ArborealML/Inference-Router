---
id: TASK-188
title: Make the Pi extension that runs be the Pi extension that is reviewed
status: To Do
assignee:
  - '@claire'
created_date: '2026-11-25T10:50:00Z'
updated_date: '2026-11-28T23:57:00Z'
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
At eaa31f6 the generated entry was 36,193 bytes, SHA-256 9a9285b64b08c96dd0742a88f91c752f48b7fd3874f014bb109f59ff1f57e134. The on-disk launcher target was 40,499 bytes, SHA-256 885191605d54da2e9f2ff2459a2a664390c9b90b350267f9b24737095001a2e7. None of the 26 distinct entry bundles reconstructed from reachable AIR revisions matched. The installed entry also changes thread metadata, priority, output limits and near-window warnings. Qualify these behaviors when reconciling the copies. Two fresh Pi RPC tests passed using the generated bundle. Both failed with a copy of the installed entry because it omitted the exact profile header. The tests exercised a held tool with queued follow-up and manual compaction against a loopback router. The production launch remains unverified.

The current installed entry was reconstructed as two editable source files. Running the tracked assembler on them reproduced all 40,499 bytes and the recorded 88519160 digest. A fresh isolated Pi process confirmed preferred four-lane profile, 262144-token floor, high priority and 65536-token DeepSeek output. Tracked main sent an exact four-lane profile and capped output at 8192 on the same fixture. Preserve installed behavior when reconciling the sources.
<!-- SECTION:NOTES:END -->
