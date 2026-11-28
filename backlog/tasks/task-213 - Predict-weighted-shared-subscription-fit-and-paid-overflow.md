---
id: TASK-213
title: Predict weighted shared subscription fit and paid overflow
status: Done
assignee:
  - '@gpt-6.2-astra'
created_date: '2026-11-27'
updated_date: '2026-11-28T19:04:45Z'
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
- [x] #1 Reserve conservative weighted bounds across all applicable windows and simultaneous account routes; pre-request observations account for overlap without granting stale headroom.
- [x] #2 Handle documented factor omission, fixed-point scaling, reset timestamps, missing versus zero and separate cached/reasoning/fee semantics.
- [x] #3 Model-only preflight remains advisory and never reserves capacity or guarantees included-only operation.
- [x] #4 Predicted included, actual included, metered, included-plus-fees and unknown are distinct; authoritative log correlation can settle evidence but does not deduplicate.
- [x] #5 When predicted fit fails, select another permitted eligible route or wait/refuse. Paid overflow requires explicit permission and bounded exposure independent of queue priority.
- [x] #6 Synthetic fixtures demonstrate reset/race/missing-log and out-of-order cases without paid requests. SPEC §§5–7, 10, 14 documents no-overage limitation.
- [x] #7 When otherwise eligible routes are ready, prefer suitable included capacity per configured policy; paid fallthrough reserves its worst-case monetary exposure even when predicted included.
- [x] #8 Weighted-window and worst-case monetary commitments share the same atomic attempt reservation; force included-fit race loss and verify permitted alternate, explicit overflow, or scoped denial without duplicate commitments.
<!-- AC:END -->

## Implementation Plan

<!-- SECTION:PLAN:BEGIN -->
Track weekly and monthly weighted input and output independently, plus the billing-period list-price backstop. Bind observations to account, window epoch and coverage. DeepRelay headers describe request-start capacity. Subtract every unrepresented commitment, including the reporting request and completed work absent from the observation. Count cached input and reasoning under the appropriate meter. Preserve zero, omission, invalidity and unknown coverage. A weekly reset cannot refill a monthly window. [Provider meters](https://deeprelay.ai/docs/cli/deeprelay_billing_subscription) · [Quota and fallback](https://deeprelay.ai/docs/guides/serverless-inference)

Rank permitted routes with current provisional fit. Freeze projected bytes, tariff and factors, round conservative bounds upward and reserve all applicable windows and monetary exposure on one durable attempt outside queue locks. Before dequeue, recheck order, policy, cancellation, configuration and epochs. A lost reservation tries an eligible alternate. Persist a proven-unsent release before returning credit. Leave possible submissions fenced until reconciliation. Predicted inclusion requires a bound on the full possible payment unless upstream no-overage is verified. Retain unproved fees after token settlement.

Exercise concurrent aliases at the last allowance, held publication, independent private progress, resets between preparation and send, reordered observations, late fees and restart. Assert exact sends and per-component settlements. Apply correlated evidence once, preserve conflicts and reject aggregated logs as proof of individual settlement. Expose separate predicted and observed dispositions. The real account release verifies the provider evidence and entitlement.
<!-- SECTION:PLAN:END -->

## Implementation Notes

<!-- SECTION:NOTES:BEGIN -->
[Subscription routing](https://github.com/ArborealML/Inference-Router/pull/118) landed at 4803b7c. Five window commitments and bounded spend share one attempt. Six route orderings, exact-take races, reset and reorder tests exercise eligible alternatives and conservative exposure. A protected HTTPS check tightened quota after TLS and observed zero provider requests and durable NeverSent.

Review of 7ba5ea6 confirmed monotone partial attribution, conservative cross-period exposure, mandatory writer eligibility and refusal after plan identity changes. Focused tests passed 205/205 plus one published executable case. [Hosted qualification](https://github.com/ArborealML/Inference-Router/actions/runs/46178046584) passed 2,736 standard tests and all eight isolated cases. TASK-226 retains authenticated progressive restart and contradictory-ingress handling. TASK-215 owns actual entitlement and billing.
<!-- SECTION:NOTES:END -->
