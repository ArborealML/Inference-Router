---
type: C4 Component
title: Host observer entry point
status: stable
groma:
  id: arboreal-inferencerouter-successorobserver-program
  parent: air-successor-observer
  code:
    - scanner: csharp
      file: src/Arboreal.InferenceRouter.SuccessorObserver/Program.cs
    - scanner: csharp
      file: src/Arboreal.InferenceRouter.SuccessorObserver/CommissionedServingRegistration.cs
      symbol: CommissionedServingRegistration
description: Starts a commissioned evidence or mutation-ingress role.
---

Reads the role's protected settings and serves its provisioned local endpoint. First-resident preparation and catalog projection are offline modes.
