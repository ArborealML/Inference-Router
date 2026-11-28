---
id: TASK-171
title: Search bounded configurations and recommend a measured winner for one model
status: Testing
assignee:
  - '@gpt-6.2-sol-config'
created_date: '2026-11-22T09:21:00Z'
labels: []
milestone: m-14
dependencies:
  - TASK-170
references:
  - docs/hardware-tuning-design.md
ordinal: 166000
---

## Description

<!-- SECTION:DESCRIPTION:BEGIN -->
Use the one runner for progressive context/launch search. Preserve the earlier 262144 singleton TTFT experiment as a workload-specific objective; normal ladder search maximizes measured end-to-end aggregate completed-output throughput subject to stated service floors.
<!-- SECTION:DESCRIPTION:END -->

## Acceptance Criteria
<!-- AC:BEGIN -->
- [ ] #1 Ascend 64K, 96K, 128K, 196K, 256K, 512K, 768K, 1024K (K=1024); skip unsupported tiers with reason.
- [ ] #2 Test consecutive occupied concurrency from one; cap next supported tier by preceding measured optimum, not maximum stable. Unsupported tiers retain last valid cap; explicit exhaustive override widens search.
- [ ] #3 Record physical lanes separately; new physical recipes above the normal cap require visible override. Distinct effective recipes remain distinct.
- [ ] #4 Compare identical work at occupancy one/full and a partial point when cap exceeds two; retain passing points. Different near-window workloads are not comparable as identical work.
- [ ] #5 Record transition/cache cost and service floors; stop propagation on no passing optimum, identity drift, inconclusive instrumentation or unresolved settlement.
- [ ] #6 Report passed, failed, unsupported, inconclusive and untested separately; retain safely settled lower passing evidence. Recommendations never auto-apply.
- [ ] #7 Retain singleton long-prompt TTFT experiment and resource observations including disk reads, page faults and memory/GPU where available; insufficient context cannot win.
- [ ] #8 SPEC §11 and tuning design specify objective, cap, overrides and evidence; deterministic fixtures verify propagation and refusal.
- [ ] #9 Deterministic ties prefer lower occupied concurrency within service floors; fixture search uses synthetic runner results and does not require a live hardware trial.
<!-- AC:END -->

## Implementation Plan

<!-- SECTION:PLAN:BEGIN -->
Extend the existing run command and its injected admission and measurement interfaces. Preserve singleton output and the stock refusal when no device authority is enrolled. For each configured supported binary context tier enumerate distinct effective recipes and occupied concurrency from one through its cap. Hold the verified physical recipe across waves. The next supported tier inherits the preceding passing optimum. Missing tiers retain that cap. Stop on an attempted tier with no passing winner or unresolved release. Record the explicit exhaustive override.

Freeze an ordered corpus apart from recipe identity. Revalidate exact bodies, rendering, sampling, cache policy, deadline, output bound and usable window for each candidate. Record occupied concurrency separately from physical lanes. Keep near-window stress and the singleton long-prompt TTFT objective separate from matched-work rankings. Score the median of three complete waves using authoritative output over monotonic first-dispatch to last-terminal time. Measured service overlap establishes occupancy. A valid floor miss at one remains eligible for testing higher occupancies. Record warmup, service floors, cache/load costs, measured identity and settlement. Reject unequal work and incomplete waves. Break ties by lower occupancy then recipe identity.

Use the real CLI with a deterministic measurement adapter. Exercise optimum below maximum stable, skipped tiers, cap override, unequal work, missing instruments and held release. Emit advisory evidence only. TASK-154 owns measured hardware runs and TASK-216 owns explicit adoption.
<!-- SECTION:PLAN:END -->

## Implementation Notes

<!-- SECTION:NOTES:BEGIN -->
[Progressive search](https://github.com/ArborealML/Inference-Router/pull/115) passed 214 source tests including 21 progressive cases. Controlled observations selected two occupied lanes over three tied lanes and four slower lanes. The stock Native AOT executable refused before any backend connection without enrolled admission. The integrated CLI and its adjacent dispatch checks passed 51/51. Hosted CI and independent review cover the same candidate. Real performance on an installed device requires a production measurement provider.
<!-- SECTION:NOTES:END -->
