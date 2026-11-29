---
type: C4 Component
title: Enrolled HTTPS chat
status: stable
groma:
  id: enrolleddirectchat
  parent: arboreal-inferencerouter
  code:
    - scanner: csharp
      file: src/Arboreal.InferenceRouter/Commercial/EnrolledDirectChat.cs
  group: Metered provider admission
description: Restricts metered sends to approved destinations and credential authority.
---

## Relationships

| Source | Target | Description | Technology |
| --- | --- | --- | --- |
| [src/Arboreal.InferenceRouter/Commercial/EnrolledDirectChat.cs](../../../../../../src/Arboreal.InferenceRouter/Commercial/EnrolledDirectChat.cs) | [enrolled-commercial-providers](../../../../../externals/enrolled-commercial-providers.md) | Sends authorized metered chat | Enrolled HTTPS |
| [src/Arboreal.InferenceRouter/Commercial/EnrolledDirectChat.cs](../../../../../../src/Arboreal.InferenceRouter/Commercial/EnrolledDirectChat.cs) | [src/Arboreal.InferenceRouter/Engines/ControlledDirectChat.cs](../../../../../../src/Arboreal.InferenceRouter/Engines/ControlledDirectChat.cs) | Shares prepared send path | Common dispatch implementation |
