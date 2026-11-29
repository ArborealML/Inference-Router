---
id: TASK-240
title: Attribute upstream commercial costs to the Pi session
status: Done
assignee:
  - '@gpt-6.2-astra'
created_date: '2026-11-29T03:00:00Z'
updated_date: '2026-11-29T15:26:00Z'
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
Integrate the protected ticket cost lookup with the current Pi transport. Attribute the terminal commercial charge to the supplying attempt and persist it in the originating session. Preserve the configured metering behavior for private and remote hosts.
<!-- SECTION:DESCRIPTION:END -->

## Acceptance Criteria
<!-- AC:BEGIN -->
- [x] #1 A priced stream and subsequent tool continuation appear once each in Pi session totals and survive reopen. Private requests sharing the model id do not acquire a commercial charge.
- [x] #2 Configured provider evidence carries currency, units, source and attempt identity. Missing usage, retries, aborts or ambiguous charges cannot silently substitute zero, double count or settle actual spending from estimates.
- [x] #3 An explicitly unmetered serving host produces zero incremental cost without a Pi warning. A metered host serving the same model still reports the charge or warns when attribution fails.
<!-- AC:END -->

## Implementation Plan

<!-- SECTION:PLAN:BEGIN -->
Declare metering for each serving host and resolve it on the selected engine. Preserve existing classification when omitted. Reuse the existing terminal ticket receipt for unmetered zero. A missing or unauthorized receipt remains unknown. Reject paid configuration conflicts and unsafe retained-policy reloads. Test shared-model routing, explicit metered local, unmetered remote, legacy behavior and session persistence.
<!-- SECTION:PLAN:END -->

## Implementation Notes

<!-- SECTION:NOTES:BEGIN -->
[Ordinary ticket costs](https://github.com/ArborealML/Inference-Router/pull/161), [per-host metering](https://github.com/ArborealML/Inference-Router/pull/175) and [protected Pi receipts](https://github.com/ArborealML/Inference-Router/pull/184) landed. Protected lookup uses the bound read credential and validates the group, route, attempt and receipt. Uncertain dispatches remain unpriced. Reopening preserves known and estimated amounts and the unpriced count.

Independent review found a router restart could reissue a ticket ID. Persisted invocation identities distinguish independent calls and deduplicate copied receipts. At a9cee66 the coordinator ran two protected stock Pi cases and the ordinary interactive cost case. A forced collision kept both charges, and the header-loss and cancellation controls retained their unknowns after reopen. The complete hosted gates passed. The exercise used disposable providers.
<!-- SECTION:NOTES:END -->
