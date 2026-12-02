---
id: TASK-248
title: Configure Pi model limits and engine dialects without matching names
status: In Progress
assignee:
  - '@gpt-6.2-sol-config'
created_date: '2026-11-29T05:29:00Z'
updated_date: '2026-12-02T10:46:00Z'
labels: []
milestone: m-19
dependencies: []
references:
  - tools/pi-air/catalog.mjs
  - tools/pi-air/pi_air_launcher.py
priority: high
ordinal: 247000
---

## Description

<!-- SECTION:DESCRIPTION:BEGIN -->
The default Pi model is now a native user preference. Generation still derives some output limits from model-name prefixes and assumes a wire dialect for several engine names. Move those deployment choices to configuration, preserving the verified settings for existing models and the ordinary provider protocol for unclassified entries.
<!-- SECTION:DESCRIPTION:END -->

## Acceptance Criteria
<!-- AC:BEGIN -->
- [ ] #1 Renaming a configured model or engine preserves its output ceiling, supported reasoning controls and serialized request when its declared capabilities remain the same.
- [ ] #2 The launcher reserve, Pi registry, prompt-fit check and outgoing request use the configured output limit, bounded by the selected context and any smaller caller limit.
- [ ] #3 Shipped configuration examples and an installation migration preserve existing behavior; an arbitrary new model can be configured without source edits.
<!-- AC:END -->

## Implementation Plan

<!-- SECTION:PLAN:BEGIN -->
Resolve reasoning presets and output ceilings from the configured concrete placement. Intersect supported controls and use the conservative cap for shared aliases. Apply the resolved cap at launcher reserve, Pi model registry, fit and serialization, including after caller hooks. Qualify model renames, explicit lower caps and migration on a disposable configuration copy.
<!-- SECTION:PLAN:END -->

## Implementation Notes

<!-- SECTION:NOTES:BEGIN -->
Eight deployment-specific engine dialects are now explicit in the installed capability configuration. Before and after migration, every one of the 13 registered models had identical projected Pi metadata and wire capabilities. The selected model already comes from native Pi settings. The template reasoning lists and output ceilings still need a source change to become fully configurable.
<!-- SECTION:NOTES:END -->
