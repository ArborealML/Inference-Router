---
id: TASK-200
title: Stop a non-streaming request to a remote engine from hanging with no answer
status: Waiting
assignee:
  - '@gpt-6.2-astra'
created_date: '2026-11-26T11:53:00Z'
updated_date: '2026-11-29T04:52:00Z'
labels:
  - wire
  - lifecycle
milestone: m-12
dependencies: []
priority: high
ordinal: 192000
---

## Description

<!-- SECTION:DESCRIPTION:BEGIN -->
An authorized capture of the affected provider’s buffered response wakes diagnosis. The original client ended after 35 seconds without receiving bytes. A streamed request succeeded. The historical trace did not distinguish waiting for upstream headers from waiting for the complete body.
<!-- SECTION:DESCRIPTION:END -->

## Acceptance Criteria
<!-- AC:BEGIN -->
- [x] #1 A non-streaming completion request to a configured remote OpenAI-compatible engine returns its body, inside the configured response timeout, from a fake upstream that answers once and keeps the connection open.
- [ ] #2 The handoff names the await that never completed, by file and line, and what about the remote response shape made it hang.
- [x] #3 A fake upstream that accepts the request and then sends nothing settles with the existing named timeout reason instead of hanging, and the refusal shape on the wire is unchanged.
- [x] #4 Streaming requests to the same engine are unaffected: the existing stream pins stay green.
<!-- AC:END -->

## Implementation Notes

<!-- SECTION:NOTES:BEGIN -->
The [deployed release](https://github.com/ArborealML/Inference-Router/pull/161) completed six loopback HTTP/1.1 cases with one upstream POST each. With an 800 ms response deadline and the backend connection held open, Content-Length returned 97 bytes in 42 ms, chunked returned the same bytes in 1 ms, and SSE completed in 1 ms. No headers, an incomplete declared body, and a complete JSON object without framing or EOF each produced HTTP 504 engine_timeout in 800–801 ms. The original report recorded 712 bytes in 9 seconds on a local control. The configured timeout for the original request and its upstream wire framing were not captured. In [RouterCore](../../src/Arboreal.InferenceRouter/RouterCore.cs), SendAsync waits for headers and the buffered ReadAsByteArrayAsync waits for the HTTP message end. Capture those boundaries and the actual deadline before changing either await.
<!-- SECTION:NOTES:END -->
