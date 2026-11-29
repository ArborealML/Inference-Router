---
id: TASK-240
title: Attribute upstream commercial costs to the Pi session
status: Waiting
assignee:
  - '@gpt-6.2-astra'
created_date: '2026-11-29T03:00:00Z'
updated_date: '2026-11-29T07:07:00Z'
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
The protected receipt integration wakes final qualification. Ordinary session accounting and model-specific rates are deployed. Pi session statistics distinguish provider-reported charges from estimates at configured rates.
<!-- SECTION:DESCRIPTION:END -->

## Acceptance Criteria
<!-- AC:BEGIN -->
- [x] #1 A priced stream and subsequent tool continuation appear once each in Pi session totals and survive reopen. Private requests sharing the model id do not acquire a commercial charge.
- [ ] #2 Configured provider evidence carries currency, units, source and attempt identity. Missing usage, retries, aborts or ambiguous charges cannot silently substitute zero, double count or settle actual spending from estimates.
- [ ] #3 An explicitly unmetered serving host produces zero incremental cost without a Pi warning. A metered host serving the same model still reports the charge or warns when attribution fails.
<!-- AC:END -->

## Implementation Plan

<!-- SECTION:PLAN:BEGIN -->
Keep protected and ordinary ticket cost reads bound to the original request. Let an operator declare metering once per serving host and apply it to the selected destination at dispatch. Preserve existing classifications when the setting is omitted and all spend controls on paid routes. Reject contradictions with configured accounting. Use the existing terminal receipt for authenticated zero attribution. Test shared models, missing and conflicting evidence, reload and Pi session persistence.
<!-- SECTION:PLAN:END -->

## Implementation Notes

<!-- SECTION:NOTES:BEGIN -->
The [ordinary cost implementation](https://github.com/ArborealML/Inference-Router/pull/161) is installed in the router and Pi. An isolated session reopened with the same $0.031 total across priced, private and unattributed turns. The installed extension and release executable produced estimates of 7,000 and 7,600 microUSD at two model tariffs on identical synthetic input, including 20,000 cached tokens. Both persisted with their source and selected route. The live service started with both tariffs, passed authenticated reload and preserved its full configured catalog. No production charge was incurred to verify the upgrade. Protected direct and forwarded receipt reads have separate native qualification in the [pending protected change](https://github.com/ArborealML/Inference-Router/pull/165).

The host metering plan is in independent review. Forward-only private hosts currently follow the hosted cost path and a missing charge appears unknown. The installed extension also reports unknown after an unavailable ordinary lookup or an inaccessible protected receipt.
<!-- SECTION:NOTES:END -->
