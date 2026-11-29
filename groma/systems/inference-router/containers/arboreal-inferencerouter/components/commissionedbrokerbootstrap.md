---
type: C4 Component
title: Broker startup
status: stable
groma:
  id: commissionedbrokerbootstrap
  parent: arboreal-inferencerouter
  code:
    - scanner: csharp
      file: src/Arboreal.InferenceRouter/Engines/Lifecycle/CommissionedBrokerBootstrap.cs
    - scanner: csharp
      file: src/Arboreal.InferenceRouter/Engines/Lifecycle/CommissionedServingStartupPort.cs
      symbol: CommissionedServingStartupPort
  group: Serving authority
description: Corroborates the initial serving generation before opening commissioned admission.
---
