---
type: C4 Component
title: Shell completion
status: stable
groma:
  id: shellcompletion
  parent: air-cli
  code:
    - scanner: csharp
      file: src/Arboreal.InferenceRouter.Cli/ShellCompletion.cs
description: Supplies shell candidates for commands, engines and models.
---

Reads the applied catalog when available and can use local configuration for offline candidates.
