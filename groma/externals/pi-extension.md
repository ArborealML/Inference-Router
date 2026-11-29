---
type: C4 System
title: Pi extension
status: stable
groma:
  id: pi-extension
  technology: JavaScript for Pi
---

The in-repository extension runs in the Pi client process. It discovers resident and configured models, captures model and request settings at turn start, streams inference through Pi’s OpenAI adapter, and follows the original AIR ticket.

The opt-in numeric preview keeps the conversation ceiling for local transcript, compaction and output budgeting separate from an optional branch-and-model request floor. The extension checks the actual ingress catalog for numeric floor support before sending that floor. The router qualifies the request against its enrolled resident.

A peer extension can request a read-only sensitivity value on the Pi event bus. The bridge uses the saved session’s externally authorized HTTPS origin, group and read proof. It returns a fresh confirmed value and revision or unknown, and invalidates observations when the active session binding changes.

[Extension and numeric selection](../../tools/pi-air/index.mjs) · [Sensitivity bridge](../../tools/pi-air/sensitivity.mjs)

## Relationships

| Source | Target | Description | Technology |
| --- | --- | --- | --- |
| [pi-extension](pi-extension.md) | [src/Arboreal.InferenceRouter.Server/ServerApp.cs](../../src/Arboreal.InferenceRouter.Server/ServerApp.cs) | Discovers models and requests inference | OpenAI-compatible HTTP, SSE, admin HTTP |
| [pi-extension](pi-extension.md) | [src/Arboreal.InferenceRouter.Server/ServerApp.OwnedPolicy.cs](../../src/Arboreal.InferenceRouter.Server/ServerApp.OwnedPolicy.cs) | Reads scoped sensitivity | HTTPS with enrolled read proof |
