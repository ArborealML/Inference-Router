---
id: TASK-240
title: Attribute upstream commercial costs to the Pi session
status: Preparing
assignee:
  - '@gpt-6.2-astra'
created_date: '2026-11-29T03:00:00Z'
labels: []
milestone: m-20
dependencies: []
priority: high
ordinal: 239000
---

## Description

<!-- SECTION:DESCRIPTION:BEGIN -->
Pi session statistics must reflect commercial inference associated with the selected provider and request. Distinguish a reported charge from a calculation at published token rates. Local inference has no hosted charge.
<!-- SECTION:DESCRIPTION:END -->

## Acceptance Criteria
<!-- AC:BEGIN -->
- [ ] #1 A priced stream and subsequent tool continuation appear once each in Pi session totals and survive reopen. Private requests sharing the model id do not acquire a commercial charge.
- [ ] #2 Configured provider evidence carries currency, units, source and attempt identity. Missing usage, retries, aborts or ambiguous charges cannot silently substitute zero, double count or settle actual spending from estimates.
<!-- AC:END -->

## Implementation Plan

<!-- SECTION:PLAN:BEGIN -->
Trace the session statistics entry and provider-selected ticket. Qualify a configurable charge mapping and usage-based estimates with priced fake providers. Use terminal usage, including cached input, and compare two completed requests to the persisted Pi session total.
<!-- SECTION:PLAN:END -->
