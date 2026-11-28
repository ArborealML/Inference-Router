---
id: TASK-213
title: "Predict weighted shared subscription fit and paid overflow"
status: To Do
assignee:
  - '@gpt-6.2-astra'
created_date: '2026-11-27'
updated_date: '2026-11-28T11:08:00Z'
labels: []
milestone: m-21
dependencies:
  - TASK-210
  - TASK-211
  - TASK-212
priority: high
ordinal: 213000
---

## Description

<!-- SECTION:DESCRIPTION:BEGIN -->
Add typed subscription windows and fit prediction for DeepRelay using documented weighted input/output and weekly/monthly shared allowance, backstop and enabled fees. Included and paid can be dispositions of one account/request, not independent routes.
<!-- SECTION:DESCRIPTION:END -->

## Acceptance Criteria
<!-- AC:BEGIN -->
- [ ] #1 Reserve conservative weighted bounds across all applicable windows and simultaneous account routes; pre-request observations account for overlap without granting stale headroom.
- [ ] #2 Handle documented factor omission, fixed-point scaling, reset timestamps, missing versus zero and separate cached/reasoning/fee semantics.
- [ ] #3 Model-only preflight remains advisory and never reserves capacity or guarantees included-only operation.
- [ ] #4 Predicted included, actual included, metered, included-plus-fees and unknown are distinct; authoritative log correlation can settle evidence but does not deduplicate.
- [ ] #5 When predicted fit fails, select another permitted eligible route or wait/refuse. Paid overflow requires explicit permission and bounded exposure independent of queue priority.
- [ ] #6 Synthetic fixtures demonstrate reset/race/missing-log and out-of-order cases without paid requests. SPEC §§5–7, 10, 14 documents no-overage limitation.
- [ ] #7 When otherwise eligible routes are ready, prefer suitable included capacity per configured policy; paid fallthrough reserves its worst-case monetary exposure even when predicted included.
- [ ] #8 Weighted-window and worst-case monetary commitments share the same atomic attempt reservation; force included-fit race loss and verify permitted alternate, explicit overflow, or scoped denial without duplicate commitments.
<!-- AC:END -->

## Implementation Plan

<!-- SECTION:PLAN:BEGIN -->
Represent a subscription on its existing account. Declare supported window identities, resets, weighted input/output factors and fee treatment with checked fixed-point units. Retain missing, zero and unknown separately. Bind authoritative observations to the account and window generation. A model preflight can inform ranking only. Without verified no-overage enforcement, even a predicted included request needs authorization and a durable bound for every possible charge.

Use the shared route evaluator for preference and provisional fit. At exact reservation, recheck both weekly and monthly headroom against overlapping attempts across every alias. Put the weight vector and worst-case monetary exposure under the same durable attempt and writer fence as TASK-212. On a lost race before queue removal, evaluate another permitted route or wait. After possible submission, reconcile the original attempt. A disconnect, allowance reset or missing provider log cannot erase monetary liability. Attribute authoritative settlement once using its unique correlation and keep uncertainty explicit.

Run the ordinary dispatcher with controlled accounts, a gated first write and a manual clock. Cross two callers at the last included allowance, delay and reorder provider observations across a reset, restart with a possibly submitted attempt, and exercise permitted and forbidden paid overflow. Assert exact send count, disjoint reservations, private-provider progress, and separate predicted and observed dispositions. Expose bounded observations in existing status surfaces. Actual entitlements and enforcement are qualified separately.
<!-- SECTION:PLAN:END -->

## Implementation Notes

<!-- SECTION:NOTES:BEGIN -->
Independent review of the window and overflow plan was requested against the configured transport and scoped account limits. Metered delivery can qualify independently.
<!-- SECTION:NOTES:END -->
