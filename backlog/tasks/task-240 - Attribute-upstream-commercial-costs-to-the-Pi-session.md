---
id: TASK-240
title: Attribute upstream commercial costs to the Pi session
status: Waiting
assignee:
  - '@gpt-6.2-astra'
created_date: '2026-11-29T03:00:00Z'
updated_date: '2026-11-29T04:40:00Z'
labels: []
milestone: m-20
dependencies: []
priority: high
ordinal: 239000
---

## Description

<!-- SECTION:DESCRIPTION:BEGIN -->
The protected receipt merge or the shared-model routing fix wakes the next qualification step. Pi session statistics attribute each charge to the selected route and request. They distinguish reported charges from estimates at configured rates.
<!-- SECTION:DESCRIPTION:END -->

## Acceptance Criteria
<!-- AC:BEGIN -->
- [x] #1 A priced stream and subsequent tool continuation appear once each in Pi session totals and survive reopen. Private requests sharing the model id do not acquire a commercial charge.
- [ ] #2 Configured provider evidence carries currency, units, source and attempt identity. Missing usage, retries, aborts or ambiguous charges cannot silently substitute zero, double count or settle actual spending from estimates.
<!-- AC:END -->

## Implementation Plan

<!-- SECTION:PLAN:BEGIN -->
Trace the session statistics entry and provider-selected ticket. Qualify a configurable charge mapping and usage-based estimates with priced fake providers. Use terminal usage, including cached input, and compare two completed requests to the persisted Pi session total.
<!-- SECTION:PLAN:END -->

## Implementation Notes

<!-- SECTION:NOTES:BEGIN -->
The [ordinary cost implementation](https://github.com/ArborealML/Inference-Router/pull/161) landed. The installed Pi client matched the reviewed pre-upgrade artifact byte for byte. Its replacement passed a disposable session test that reopened with the same $0.031 total across priced, local and unattributed turns. Against the merged AIR executable, two distinct model tariffs yielded 7,000 and 7,600 microUSD from identical synthetic token counts, including 20,000 cached input tokens. Both estimates persisted with their source and route. The server tariffs passed full configuration validation and await deployment. Protected direct and forwarded receipt reads have separate native qualification in the [pending protected change](https://github.com/ArborealML/Inference-Router/pull/165). No paid inference was used for this qualification.
<!-- SECTION:NOTES:END -->
