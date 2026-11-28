---
id: m-20
title: "Bounded metered inference"
---

## Description

Route directly to an authorized metered provider using the shared configuration-defined transport. Verify exact model and semantic outcome, scoped concurrency and rate limits, economic ranking independent of queue priority, final policy authorization and durable bounded spend. Force competing reservations, disconnect, restart, and missing usage. Qualify Isoquant with account-specific authorization; keep liability until authoritative reconciliation. The shared commercial guard also serves subscription routing.

[Configured direct transport](https://github.com/ArborealML/Inference-Router/pull/105) shipped with two inert provider examples. A single Native AOT binary served both controlled routes and verified the model before releasing output. [Scoped capacity and rate backoff](https://github.com/ArborealML/Inference-Router/pull/106) also shipped on the controlled path. [Durable spend accounting](https://github.com/ArborealML/Inference-Router/pull/108) merged. Tests cover shared budget races, revocation before send, ambiguous charges and rate restrictions across restart. The [protected commercial serving role](https://github.com/ArborealML/Inference-Router/pull/110) shipped. A Native AOT process served two enrolled HTTPS aliases and refused a revoked credential before sending HTTP. Independent authority recovery, actual account entitlement and controlled paid qualification remain open.
