---
id: TASK-232
title: Configure managed operation timeouts per host
status: Preparing
assignee:
  - '@gpt-6.2-astra'
created_date: '2026-11-28T22:21:00Z'
labels: []
milestone: m-18
dependencies: []
priority: high
ordinal: 231000
---

## Description

<!-- SECTION:DESCRIPTION:BEGIN -->
The owner requires an operator setting on each managed host for activation and inference. The writer currently imposes a fixed two-minute operation deadline on both model activation and inference. The standalone manager cancels in-flight work when that deadline expires. On the measured peer the 27B backend took about 268 seconds from input preparation to a ready roster. The Flash backend took 272.5 seconds from a ready roster to its original completed response. The same requests can exceed the manager cap even when their configured budgets and original ticket permit them.
<!-- SECTION:DESCRIPTION:END -->

## Acceptance Criteria
<!-- AC:BEGIN -->
- [ ] #1 A valid slow activation or dispatch can finish within its approved configuration and original writer deadline, including through forwarded ingress. The short transport setup timeouts remain separately bounded.
- [ ] #2 The selected host’s configured operation timeout and any earlier caller or ticket deadline apply. Recovery and retries cannot extend the original deadline, repeat physical work or free an unresolved use.
- [ ] #3 Exercise activation and dispatch on both sides of the former two-minute boundary with controlled time. On the installed peer record readiness, first output and terminal times for the two original Qwen requests.
- [ ] #4 Load two distinct host budgets from operator configuration. Changing one host changes only its activation, inference and Tune limits. Support values above five minutes without a hidden global cap. Document units, default and an example.
<!-- AC:END -->

## Implementation Plan

<!-- SECTION:PLAN:BEGIN -->
Expose the managed operation timeout in each host’s configuration. Use the established host identity to project a single configured duration to the writer endpoint and manager validation. Do not require editing generated bootstrap files separately. Validate positive representable durations and keep existing configurations readable with a documented default. Remove the hard two-minute writer budget and the global five-minute manager rejection. Bound each new offer by its selected host budget and original ingress deadline. Preserve signed offers across recovery and configuration changes.

Preserve the original ingress cutoff in Tune and bind the selected host policy in its digest. Keep queue expiry, startup, first stream body byte or completed nonstream response, and idle limits distinct. Control and upload stay bounded. Test two simultaneous hosts, independently varied budgets below and above five minutes, a shorter caller deadline, recovery and zero duplicate operations or samples. Document a copyable two-host configuration; verify slow original requests through TASK-124.
<!-- SECTION:PLAN:END -->
