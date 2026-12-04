---
id: TASK-277
title: >-
  Apply an explicit same-model context increase to the next tool continuation in
  Pi
status: In Progress
assignee:
  - '@gpt-6.2-sol-scheduling'
created_date: '2026-12-04T08:55:00Z'
updated_date: '2026-12-04T08:56:00Z'
labels: []
milestone: m-5
dependencies: []
references:
  - tools/pi-air/index.mjs
priority: high
ordinal: 276000
---

## Description

<!-- SECTION:DESCRIPTION:BEGIN -->
When a user raises the ordinary context window during tool work, the Pi picker reports the new minimum immediately while subsequent tool continuations keep sending the old one. Apply the increase at the next fresh main request after tool results.
<!-- SECTION:DESCRIPTION:END -->

## Acceptance Criteria
<!-- AC:BEGIN -->
- [ ] #1 A new post-tool request for the same model sends the increased minimum and uses the corresponding output budget. An already issued request and its retries retain their captured selection.
- [ ] #2 Model changes, decreases, independent child invocations and summaries retain their documented selection boundaries.
- [ ] #3 The command describes when the change takes effect. Focused Pi tests observe the numeric request headers and the packaged extension retains existing deployment capabilities.
<!-- AC:END -->

## Implementation Plan

<!-- SECTION:PLAN:BEGIN -->
Capture the user-selected increase for the same active model. Consume it at the next fresh main tool continuation, preserve the capture on retries and defer other model choices and smaller windows until the next user message. Distinguish selected, requested and observed windows in command feedback. Qualify with disposable Pi and a synthetic transport.
<!-- SECTION:PLAN:END -->

## Implementation Notes

<!-- SECTION:NOTES:BEGIN -->
The installed Pi extension reproduced the previous capture rule in a disposable loopback test. Independent plan review confirmed that the next main request consumes a fresh tool-result boundary even when no change is pending. This prevents a context command issued between attempts from changing a retry.
<!-- SECTION:NOTES:END -->
