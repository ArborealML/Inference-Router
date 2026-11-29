---
id: TASK-240
title: Attribute upstream commercial costs to the Pi session
status: Waiting
assignee:
  - '@gpt-6.2-astra'
created_date: '2026-11-29T03:00:00Z'
updated_date: '2026-11-29T07:58:00Z'
labels: []
milestone: m-20
dependencies: []
references:
  - src/Arboreal.InferenceRouter/RouterCore.InferenceCost.cs
  - tools/pi-air/index.mjs
priority: high
ordinal: 239000
---

## Description

<!-- SECTION:DESCRIPTION:BEGIN -->
Protected receipt integration wakes final qualification. Ordinary session accounting, model-specific rates and explicit host metering have landed. Pi distinguishes reported charges, estimates, unmetered zero and unknown cost.
<!-- SECTION:DESCRIPTION:END -->

## Acceptance Criteria
<!-- AC:BEGIN -->
- [x] #1 A priced stream and subsequent tool continuation appear once each in Pi session totals and survive reopen. Private requests sharing the model id do not acquire a commercial charge.
- [ ] #2 Configured provider evidence carries currency, units, source and attempt identity. Missing usage, retries, aborts or ambiguous charges cannot silently substitute zero, double count or settle actual spending from estimates.
- [x] #3 An explicitly unmetered serving host produces zero incremental cost without a Pi warning. A metered host serving the same model still reports the charge or warns when attribution fails.
<!-- AC:END -->

## Implementation Plan

<!-- SECTION:PLAN:BEGIN -->
Declare metering for each serving host and resolve it on the selected engine. Preserve existing classification when omitted. Reuse the existing terminal ticket receipt for unmetered zero. A missing or unauthorized receipt remains unknown. Reject paid configuration conflicts and unsafe retained-policy reloads. Test shared-model routing, explicit metered local, unmetered remote, legacy behavior and session persistence.
<!-- SECTION:PLAN:END -->

## Implementation Notes

<!-- SECTION:NOTES:BEGIN -->
The [ordinary cost implementation](https://github.com/ArborealML/Inference-Router/pull/161) attributes terminal usage and charge evidence on the selected route. The [host metering change](https://github.com/ArborealML/Inference-Router/pull/175) passed 35 focused Release cases, hosted CI and a native interactive Pi check: one model produced verified zero and no warning on an unmetered host, then unknown and a warning on a metered host with no price evidence. Independent review found an earlier never-sent reservation could hide a legitimate zero; the corrected fixture verified the exception, conflicting evidence and the persisted session total after reopen. The [protected receipt change](https://github.com/ArborealML/Inference-Router/pull/165) remains separate.
<!-- SECTION:NOTES:END -->
