---
type: C4 Component
title: Private upstream transport
status: stable
groma:
  id: ownedprivatetransport
  parent: arboreal-inferencerouter
  code:
    - scanner: csharp
      file: src/Arboreal.InferenceRouter/Engines/OwnedPrivateTransport.cs
  group: Request admission and policy
description: Restricts authorized private traffic to explicitly enrolled destinations.
---
