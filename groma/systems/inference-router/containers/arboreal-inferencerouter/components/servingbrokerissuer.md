---
type: C4 Component
title: Broker checkout issuer
status: stable
groma:
  id: servingbrokerissuer
  parent: arboreal-inferencerouter
  code:
    - scanner: csharp
      file: src/Arboreal.InferenceRouter/Engines/Lifecycle/ServingBrokerIssuer.cs
  group: Serving authority
description: Issues and retires broker-tracked uses for the current serving generation.
---
