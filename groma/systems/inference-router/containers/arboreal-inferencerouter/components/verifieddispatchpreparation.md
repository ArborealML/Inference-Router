---
type: C4 Component
title: Exact dispatch preparation
status: stable
groma:
  id: verifieddispatchpreparation
  parent: arboreal-inferencerouter
  code:
    - scanner: csharp
      file: src/Arboreal.InferenceRouter/Scheduling/VerifiedDispatchPreparation.cs
    - scanner: csharp
      file: src/Arboreal.InferenceRouter/Scheduling/VerifiedDispatchEnvelope.cs
    - scanner: csharp
      file: src/Arboreal.InferenceRouter/Scheduling/VerifiedDispatchTarget.cs
  group: Host execution and recovery
description: Binds the target, body, credentials and offered ticket before certified send.
---

Checks recipe and route identity, prepares the rewritten bytes, and requests a checkout from the matching local or remote issuer.
