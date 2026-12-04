---
id: TASK-277
title: >-
  Apply an explicit same-model context increase to the next tool continuation in
  Pi
status: Done
assignee:
  - '@gpt-6.2-astra'
created_date: '2026-12-04T08:55:00Z'
updated_date: '2026-12-04T09:03:00Z'
labels: []
milestone: m-5
dependencies: []
references:
  - tools/pi-air/index.mjs
modified_files:
  - tools/pi-air/test_turn_selection.py
  - tools/pi-air/index.mjs
  - SPEC.md
  - README.md
  - tools/pi-air/README.md
priority: high
ordinal: 276000
---

## Description

<!-- SECTION:DESCRIPTION:BEGIN -->
When a user raises the ordinary context window during tool work, the Pi picker reports the new minimum immediately while subsequent tool continuations keep sending the old one. Apply the increase at the next fresh main request after tool results.
<!-- SECTION:DESCRIPTION:END -->

## Acceptance Criteria
<!-- AC:BEGIN -->
- [x] #1 A new post-tool request for the same model sends the increased minimum and uses the corresponding output budget. An already issued request and its retries retain their captured selection.
- [x] #2 Model changes, decreases, independent child invocations and summaries retain their documented selection boundaries.
- [x] #3 The command describes when the change takes effect. Focused Pi tests observe the numeric request headers and the packaged extension retains existing deployment capabilities.
<!-- AC:END -->

## Implementation Plan

<!-- SECTION:PLAN:BEGIN -->
Capture the user-selected increase for the same active model. Consume it at the next fresh main tool continuation, preserve the capture on retries and defer other model choices and smaller windows until the next user message. Distinguish selected, requested and observed windows in command feedback. Qualify with disposable Pi and a synthetic transport.
<!-- SECTION:PLAN:END -->

## Implementation Notes

<!-- SECTION:NOTES:BEGIN -->
The [Pi continuation fix at 0fbd7ff4](https://github.com/ArborealML/Inference-Router/commit/0fbd7ff4386597dd5f7fce836efe25100c728b59) passed independent review. The original extension sent 8192 tokens after selecting 131072. The corrected continuation requested 131072. Eleven standard bundle checks and thirteen installed-bundle checks passed using disposable fixtures. The installed bytes matched the qualified bundle.
<!-- SECTION:NOTES:END -->
