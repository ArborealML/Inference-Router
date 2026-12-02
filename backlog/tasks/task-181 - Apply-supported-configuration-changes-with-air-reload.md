---
id: TASK-181
title: Apply supported configuration changes with air reload
status: Waiting
assignee:
  - '@gpt-6.2-astra'
created_date: '2026-11-25T00:25:00Z'
updated_date: '2026-12-02T11:38:00Z'
labels: []
milestone: m-8
dependencies: []
priority: high
ordinal: 173000
---

## Description

<!-- SECTION:DESCRIPTION:BEGIN -->
Expose the existing authenticated reload operation in the CLI for the running service configuration.
<!-- SECTION:DESCRIPTION:END -->

## Acceptance Criteria
<!-- AC:BEGIN -->
- [ ] #1 Apply a conditional reload with the current generation and protect the credential.
- [ ] #2 Report the resulting generation on success while admitted work continues.
- [ ] #3 Explain disabled reload, authentication failure, invalid changes, busy or stale generation, and restart-required changes. Leave restart explicit.
- [ ] #4 The reload credential is read from a file or the environment and never appears in argv, output or logs.
<!-- AC:END -->

## Implementation Plan

<!-- SECTION:PLAN:BEGIN -->
Use the existing CLI admin URL precedence. The server rereads its own startup file. Reuse concurrency's token-file and environment credential handling, accept one strong quoted ETag from GET and echo it unchanged in If-Match on a bodyless POST. Return the positive PascalCase Generation on success, including no-op. Disable redirects. Use safe diagnostic wording keyed by error code for bad framing, credentials, absent route, stale generation, busy state, restart required, invalid config and unavailable service. Keep retry and restart explicit. Document the verb in help, completion, README and SPEC. In a disposable server fixture, hold a stream across the actual CLI reload, verify a new request selects the new default and the original stream and ticket complete once. Verify malformed peer responses do not leak credentials.
<!-- SECTION:PLAN:END -->

## Implementation Notes

<!-- SECTION:NOTES:BEGIN -->
Wake: hosted qualification and integration of the [reload command](https://github.com/ArborealML/Inference-Router/pull/216). Thirty-seven focused tests passed, including real CLI generation readback, an admitted stream held across a changed default, unchanged generation on no-op, and correct diagnostics for oversized 401, 404 and 503 replies without reading the response body. The native CLI passed offline checks. Installation will use an integrated native binary.
<!-- SECTION:NOTES:END -->
