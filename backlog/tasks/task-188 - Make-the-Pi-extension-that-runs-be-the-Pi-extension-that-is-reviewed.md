---
id: TASK-188
title: Make the Pi extension that runs be the Pi extension that is reviewed
status: Done
assignee:
  - '@gpt-6.2-astra'
created_date: '2026-11-25T10:50:00Z'
updated_date: '2026-11-29T05:28:00Z'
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
- [x] #1 A fresh Pi session loads an entry byte-identical to the install artifact generated from a named repository commit.
- [x] #2 The proof is a hash comparison shown in the task, not a file name.
- [x] #3 The launcher installs from the tracked copy rather than a private tree.
<!-- AC:END -->

## Implementation Notes

<!-- SECTION:NOTES:BEGIN -->
Ran the [tracked installer](../../tools/pi-air/install.py) from commit cdd7894 (identical installer inputs at 3422212). The generated and installed entries each measured 69,437 bytes and SHA-256 3f15408741c83e01e2bc017a560656958ff6afb7f3a9b2107930fe2f3c27e0e8. The installed bootstrap matched the tracked helper at SHA-256 d9507ca26a558039f4990c5b8037879e07ff4d7b95e7eea8c4dcbc380a37fe58. File-open tracing confirmed that all six disposable stock and launcher processes read the installed entry. Both fresh processes selected the configured default; explicit overrides and restored sessions retained their model. A second controlled catalog selected either of two arbitrary IDs on both launchers by changing only native Pi settings. Neither startup nor selection issued inference.
<!-- SECTION:NOTES:END -->
