---
id: TASK-210
title: Configure commercial chat providers in the existing AOT transport
status: In Progress
assignee:
  - '@gpt-6.2-sol-config'
created_date: '2026-11-27'
updated_date: '2026-11-28T16:21:00Z'
labels: []
milestone: m-20
dependencies:
  - TASK-187
priority: high
ordinal: 210000
---

## Description

<!-- SECTION:DESCRIPTION:BEGIN -->
Implement configuration-defined direct OpenAI Chat Completions providers using the existing HTTP relay and semantic observer. Start with Isoquant and DeepRelay. Use controlled direct transport to qualify identity and usage. Live metered inference requires the separately verified spend guard.
<!-- SECTION:DESCRIPTION:END -->

## Acceptance Criteria
<!-- AC:BEGIN -->
- [x] #1 Two disabled-by-default example provider definitions load through the same AOT binary with configured origin, credential reference, model mapping, capabilities, price and cap.
- [x] #2 Explicit model equivalence and required parameter semantics are checked; backup substitution is disabled where required and actual served identity is verified.
- [ ] #3 Standard usage and errors need no mappings; typed header/JSON scalar, units, timestamp and finite code overrides cover demonstrated cases only.
- [ ] #4 Credentials stay outside definitions/logs, redirects disabled by default, outbound headers allowlisted; validated reload freezes admitted configuration and revalidates revocations.
- [x] #5 Observe terminal usage, actual model, error versus sentinel and first semantic output separately; byte relay and legacy completions remain compatible.
- [x] #6 Tests cover malformed mapping, missing/invalid/zero, overflow, bounds and same-binary smoke; SPEC §§5–7, 9–10, 14 and README distinguish implemented from planned.
- [ ] #7 Transport classifies every owned-policy/hybrid destination, including legacy remote and count/tokenize; refuse unknown trust. Commercial sends require bound authorization; private sends require positive trust and current policy. Capture fixtures use fake permits.
- [ ] #8 Missing or wrong authoritative identity withholds semantic output. A later identity conflict ends further output, records partial failure, retains liability and forbids replay. Unsupported protocols refuse strict routing.
- [ ] #9 Controlled clock bounds first meaningful output and strict identity verification even with keepalives; wrong/unknown identity refuses before semantic relay and retains unsettled exposure.
- [ ] #10 One protected writer serves private manager-backed and permitted metered requests from the same queue through either ingress. Private-only startup works independently.
<!-- AC:END -->

## Implementation Plan

<!-- SECTION:PLAN:BEGIN -->
Keep the shipped provider decoder, identity-checked buffered/SSE relay and bounded response handling. Use the same transport for configured origins. Startup, reload, polling, discovery and counting cannot read credentials or contact disabled providers.

Finish the shipping serve entry point after the durable guard. Bind external singleton, principal and root scope, approved origins, current credentials, tariff and maximum spend to the same router that owns the queue. Reuse the owned private policy, verified first-write transport, scoped admission and durable attempt journal. External deployment supplies identities and authority. A TOML flag alone grants nothing. Keep scoped revocation effective across reload and recovery. Reject redirects, ambient credentials, unauthorized backups and unclassified legacy or auxiliary egress. Keep private thread metadata off commercial requests.

Run the published Native AOT executable as a fresh process with an independent HTTPS capture provider and private backend. Use the ordinary inference endpoint, operator enrollment inputs and restart path. Exercise private-sensitive refusal, authorized public dispatch, revoked credentials, disable/rollback, two configured aliases, durable recovery and concurrent private progress. Count capture requests and check exact model, bytes, ticket and liability. Then compose the protected writer, forwarder and remote manager with that same authority. Hold the commercial reservation while a private request reaches its manager socket. Verify scope, ticket ownership and one destination POST each through either ingress. TASK-214/215 own live qualification.
<!-- SECTION:PLAN:END -->

## Implementation Notes

<!-- SECTION:NOTES:BEGIN -->
[Direct transport](https://github.com/ArborealML/Inference-Router/pull/105) merged. [CI](https://github.com/ArborealML/Inference-Router/actions/runs/46157595265) passed 2,566 ordinary tests and both executable cases after the terminal relay fix. Two configured providers served over loopback from one Native AOT binary. Review at eaa31f6 requires destination classification before key access or probes, strict TLS, and separate handshake and HTTP counts. Reuse the writer-side caller verifier from TASK-122. Fence revocation, late writes and rollback externally. Real account qualification belongs to TASK-214/215.
<!-- SECTION:NOTES:END -->
