---
id: TASK-226
title: Recover authenticated subscription evidence across writer restart
status: To Do
assignee:
  - '@gpt-6.2-astra'
created_date: '2026-11-28T19:03:00Z'
updated_date: '2026-11-28T19:20:00Z'
labels: []
milestone: m-21
dependencies:
  - TASK-213
priority: high
ordinal: 225000
---

## Description

<!-- SECTION:DESCRIPTION:BEGIN -->
Qualify progressive and conflicting meter evidence across restart of the shipped protected writer and a separately authenticated authority. Preserve the account fence and maximum exposure until a verified resolution. Specify how a contradictory pending receipt is handled operationally.
<!-- SECTION:DESCRIPTION:END -->

## Acceptance Criteria
<!-- AC:BEGIN -->
- [ ] #1 Restart after a protected account update reaches its external head and before acknowledgment. Reconnect through the real authority protocol. Reordered same-epoch partials converge to the greatest lower bound; no original is sent twice.
- [ ] #2 Two positive partial epochs followed by a contradictory complete receipt retain the last confirmed head, fence the affected account and produce zero extra provider POSTs across a second reopen. Independent authorized work still progresses.
- [ ] #3 Exercise aggregate lower bounds above the quote, a third partial epoch and conflicting complete receipts. Verify unknown exposure never returns usable allowance and the refusal is observable without exposing raw receipts.
- [ ] #4 Document and test the supported operator disposition for poisoned ingress, including what remains fenced and how unrelated accounts proceed. Any retraction requires independent authenticated authority and preserves prior evidence; silently clearing the fence fails acceptance.
- [ ] #5 After the stream acknowledgment, inject failure before account commit and after commit before application acknowledgment. A bounded retry or fenced reconnect resolves the exact update, preserves both liabilities and never repeats a provider request.
- [ ] #6 On one authenticated authority session, hold a subscription update while renewing a manager grant. Private work progresses, paid first-write stays fenced, and a writer restart preserves the outcome and both original identities.
<!-- AC:END -->

## Implementation Notes

<!-- SECTION:NOTES:BEGIN -->
The combined writer review at 4c96ebc identified two cases outside the existing stock witness. ReceiveSubscriptionsAsync consumes an update after a recoverable application error while the external fence remains pending. The mixed manager and metered scenario enrolls no subscription. Exercise both boundaries in the shipped process.
<!-- SECTION:NOTES:END -->
