---
type: C4 Component
title: Protected Docker mutation ingress
status: stable
groma:
  id: successoringressendpoint
  parent: arboreal-inferencerouter
  code:
    - scanner: csharp
      file: src/Arboreal.InferenceRouter/Engines/Lifecycle/SuccessorIngressEndpoint.cs
      symbol: SuccessorIngressEndpoint
    - scanner: csharp
      file: src/Arboreal.InferenceRouter/Engines/Lifecycle/ProtectedSuccessorDaemonAudit.cs
    - scanner: csharp
      file: src/Arboreal.InferenceRouter/Engines/Lifecycle/ProtectedSuccessorPhysicalPublisher.cs
  group: Commissioning and evidence
description: Checks and durably reserves approved daemon effects before issuing exact requests.
---
