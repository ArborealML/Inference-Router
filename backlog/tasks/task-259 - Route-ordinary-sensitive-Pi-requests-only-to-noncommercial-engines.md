---
id: TASK-259
title: Route sensitive Pi requests to trusted serving destinations
status: Done
assignee:
  - '@gpt-6.2-astra'
created_date: '2026-12-01T18:19:00Z'
updated_date: '2026-12-01T19:33:00Z'
labels: []
dependencies: []
priority: high
ordinal: 258000
---

## Description

<!-- SECTION:DESCRIPTION:BEGIN -->
Pi conveys whether the conversation is sensitive. AIR checks the trust configured for each candidate serving route.
<!-- SECTION:DESCRIPTION:END -->

## Acceptance Criteria
<!-- AC:BEGIN -->
- [x] #1 With sensitivity on, a trusted route serves and an untrusted route receives no prompt, including when both serve the same model.
- [x] #2 Retries, auxiliary calls and fallback obey the same trust check. With sensitivity off ordinary route selection remains available.
<!-- AC:END -->

## Implementation Plan

<!-- SECTION:PLAN:BEGIN -->
Resolve trust per engine with a model-specific override. Unmarked engines and models are untrusted. Apply the same rule in discovery, admission, retries and final sends. Ordinary Pi negotiates support before sending sensitive prompts.
<!-- SECTION:PLAN:END -->

## Implementation Notes

<!-- SECTION:NOTES:BEGIN -->
Merged in [PR 206](https://github.com/ArborealML/Inference-Router/pull/206) after all hosted checks and independent review passed. Commit 175f4b85 resolved the injected-handler fallback found on 4742872f. A fresh installed Pi session with sensitivity on received a local response. A commercial-only request received HTTP 403 before ticket admission using explicit model trust. TASK-261 tracks the wait seen with broader engine-level defaults.
<!-- SECTION:NOTES:END -->
