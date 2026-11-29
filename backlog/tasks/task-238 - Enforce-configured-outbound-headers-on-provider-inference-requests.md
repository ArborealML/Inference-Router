---
id: TASK-238
title: Enforce configured outbound headers on provider inference requests
status: Ready for Review
assignee:
  - '@gpt-6.2-astra'
created_date: '2026-11-29T02:23:00Z'
labels: []
milestone: m-20
dependencies: []
references:
  - src/Arboreal.InferenceRouter/Engines/EngineRuntime.cs
priority: high
ordinal: 237000
---

## Description

<!-- SECTION:DESCRIPTION:BEGIN -->
Operators need to require a provider-specific inference policy on every generation without changing clients. Apply the same configuration mechanism to hosted OpenAI-compatible routes and enrolled commercial chat providers.
<!-- SECTION:DESCRIPTION:END -->

## Acceptance Criteria
<!-- AC:BEGIN -->
- [ ] #1 TOML and JSON specify a provider-scoped map. Both buffered and streamed inference send exactly one configured value even when the caller omits it or supplies a case-variant conflicting header.
- [ ] #2 Another provider, a redirect destination, discovery and admin probes receive none of the configured inference headers. Credentials, protocol framing and router control fields retain their dedicated handling.
- [ ] #3 Invalid names, ambiguous duplicates, disallowed headers and unsafe values are rejected at startup and authenticated reload. Protected enrollment and admitted attempts bind the chosen provider configuration.
- [ ] #4 A disabled sample and the README show how to require zero-data-retention through a header. A real HTTP capture verifies the configured value across the public inference entry on both transport paths.
<!-- AC:END -->

## Implementation Plan

<!-- SECTION:PLAN:BEGIN -->
Trace the OpenAI-compatible generation request builder and the enrolled commercial envelope. Validate and freeze a bounded case-insensitive operator map once, apply it only at the chosen origin before the protected request is sealed, and disable redirects for routes carrying the requirement. Qualify with separate captured provider and redirect endpoints, including streaming and caller override attempts.
<!-- SECTION:PLAN:END -->

## Implementation Notes

<!-- SECTION:NOTES:BEGIN -->
The [header implementation](https://github.com/ArborealML/Inference-Router/pull/149) passed 21 focused checks. The installed native executable, pointed at an isolated provider, sent the configured header exactly once on both models for buffered and streaming calls despite a conflicting caller value. Discovery omitted it.
<!-- SECTION:NOTES:END -->
