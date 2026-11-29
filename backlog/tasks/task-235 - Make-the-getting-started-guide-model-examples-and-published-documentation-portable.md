---
id: TASK-235
title: >-
  Make the getting-started guide, model examples and published documentation
  portable
status: Done
assignee:
  - '@gpt-6.2-sol-release'
created_date: '2026-11-29T01:18:00Z'
updated_date: '2026-11-29T02:14:00Z'
labels: []
milestone: m-9
dependencies: []
priority: high
type: docs
ordinal: 234000
---

## Description

<!-- SECTION:DESCRIPTION:BEGIN -->
Write onboarding for a fresh checkout and audit tracked docs and samples for private deployment details. Preserve the real capabilities and limits of the shipped router and Pi extension.
<!-- SECTION:DESCRIPTION:END -->

## Acceptance Criteria
<!-- AC:BEGIN -->
- [x] #1 README explains the repository’s own setup, forwarding and management paths with working commands and links.
- [x] #2 Portable suggested-model examples load through the shipped configuration validator and identify the settings an operator must supply.
- [x] #3 The audit removes machine or cluster identities, private paths, credentials and external launcher dependencies from public guidance, with only documented portable placeholders and synthetic fixtures remaining.
<!-- AC:END -->

## Implementation Plan

<!-- SECTION:PLAN:BEGIN -->
Document a clean checkout with the shipped CLI, a two-model configuration and directly loadable Pi extension. Verify sample calls against isolated backends, validate the samples offline and check links and private identifiers across tracked docs.
<!-- SECTION:PLAN:END -->

## Implementation Notes

<!-- SECTION:NOTES:BEGIN -->
The [published guide and model examples](https://github.com/ArborealML/Inference-Router/pull/142) landed. The corrected revision exercised the documented Pi invocation with a fresh isolated session, loaded all nine examples, and passed the link and portable-identifier checks. Independent review identified and corrected the sample port, missing local client config and broken anchor.
<!-- SECTION:NOTES:END -->
