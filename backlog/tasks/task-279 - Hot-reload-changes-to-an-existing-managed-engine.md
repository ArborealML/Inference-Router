---
id: TASK-279
title: Hot reload changes to an existing managed engine
status: To Do
assignee:
  - '@gpt-6.2-astra'
created_date: '2026-12-06T00:14:00Z'
labels: []
milestone: m-5
dependencies: []
references:
  - src/Arboreal.InferenceRouter/Config/ReloadConfiguration.cs
priority: high
ordinal: 278000
---

## Description

<!-- SECTION:DESCRIPTION:BEGIN -->
Handle validated changes to retained engine recipes and lifecycle ownership in air reload. Today restoring the same Qwen 4 engine from external to AIR-managed requires restarting the router. Deferred pending a later implementation pass.
<!-- SECTION:DESCRIPTION:END -->

## Acceptance Criteria
<!-- AC:BEGIN -->
- [ ] #1 An idle external-to-managed engine replacement and edits to managed serving profiles publish the new generation without a process restart or a change of engine identity.
- [ ] #2 Active work drains safely and queued work is revalidated. Invalid configuration or failed preparation leaves the previous generation usable.
<!-- AC:END -->
