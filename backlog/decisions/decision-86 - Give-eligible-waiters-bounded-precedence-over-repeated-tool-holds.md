---
id: decision-86
title: Give eligible waiters bounded precedence over repeated tool holds
date: '2026-12-02T22:19:00Z'
status: accepted
---

## Context

With several threads sharing a lane, a brief tool call can cost the returning thread another trip through the queue. A fixed grace period also treats a long parent inference as a reason to give up the lane before the tool starts.

## Decision

The built-in scheduler gives the original ticket precedence for the next conflicting grant or legal drain once it has waited two minutes by default. Eligible overdue tickets compete in original enqueue order. Independent lanes remain usable. Existing operations finish normally.

For an eligible tool return on the last compatible lane, start a 500 ms interval when there is runnable competition. The first roll has an 80% chance to keep the lane. For rolls two through five, blend one quarter further per tick toward the returning thread’s share of the two contenders’ weights. Recalculate that share using priority and waiting time at each roll. After tick five, use that share directly. An overdue eligible competitor takes precedence. Parent inference duration does not consume the tool’s opportunity.

## Consequences

Check elapsed time and random draws independently. An early tool result can resume immediately. A long-running request can still occupy a lane past two minutes. The waiting guarantee applies at the next eligible admission.
