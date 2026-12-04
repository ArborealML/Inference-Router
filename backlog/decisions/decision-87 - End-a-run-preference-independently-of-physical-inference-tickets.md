---
id: decision-87
title: End a run preference independently of physical inference tickets
date: '2026-12-04T02:51:00Z'
status: accepted
---
## Context

An individual inference stream can finish while the agent is still running tools. A later ordinary reply, queued follow-up, or user cancellation can end the reason for preserving residency.

## Decision

Release physical capacity at the existing cleanup boundary. A participating client identifies its run and ends its own scheduling preference on settlement, cancellation or replacement by a fresh prompt. The end wakes dispatch immediately. Missing notifications follow bounded ordinary contention and fairness rules.

Measure switching and useful work for each shared hardware group. Compare resident-first and alternate-first scheduling using compatible observations, with overdue eligible work taking precedence. A live comparison of reviewer completion times precedes any default activation of a cost-aware policy.

## Consequences

Run state is optional and scoped to its originating thread. Partial observations, failed transitions and unknown cache reuse remain distinguishable. A scheduler recommendation cannot interrupt an active inference request.
