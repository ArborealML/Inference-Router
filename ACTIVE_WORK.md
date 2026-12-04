# Active work

Start with the first ready item below. Work one item at a time. Use the linked Backlog task for the plan, assignee, status, and evidence. At each handoff, update that task. When the listed outcome is verified, remove the item here in the same board update. If the task has broader criteria, leave those open.

If an item must wait, record what will unblock it on the board and take the next ready item. DM the owner when a decision is needed. Use disposable sessions, drain active inference before a restart or model switch, and use fixtures for commercial traffic. The previous inference peer is outside this run. Using uncensored Qwen requires new explicit owner approval. Use the standard base model for Flash Next qualification. Other models remain authorized for applicable tests.

## Execution order

1. After the baseline establishes compatible hardware measurements and the owner approves a paired trial, compare actual completion times for the same reviewers under baseline and measured ordering. [Work item](<backlog/tasks/task-72 - Drain-the-waiting-queue-by-age-weighted-value-before-switching-without-ping-pong.md>).

The [first physical measurement](<backlog/tasks/task-275 - Measure-one-drained-physical-switch-and-return-through-ordinary-streaming-requests.md>) requires a separately approved drained window. The owner is exercising measured ordering with their own workflows. Keep automated live requests on hold and use only catalog, configuration, service identity and numeric timing metadata for verification. Inference contents are private.

Pi run settlement, cancellation and supersession now retire the matching scheduling preference. Seven Pi RPC cases, six HTTP/SSE checks and 88 focused scheduler cases passed. [Merged change](https://github.com/ArborealML/Inference-Router/pull/221).

Physical switch and first-useful-output timing passed 379 focused Release checks and Linux native qualification. [Merged measurements](https://github.com/ArborealML/Inference-Router/pull/222).

Measured ordering passed 210 focused Release checks. In the paired 400 ms tool-gap fixture, the last completion moved from 570 to 560 ms and the challenger waited 40 ms instead of 440 ms. Returning to the first model required another switch. Shadow preserved baseline outcomes. The configuration defaults to off. [Scheduling comparison](https://github.com/ArborealML/Inference-Router/pull/223).

## Morning handoff

The Linux CLI and running service matched the qualified native executable after a drain-first restart. The installed build reports source commit [042ff28b](https://github.com/ArborealML/Inference-Router/commit/042ff28ba67fb84c05f212d7d57f7b9feda8e74d). Its source tree matches the [integrated main revision](https://github.com/ArborealML/Inference-Router/commit/8993fab8cd6cf68745621b38e730edd358e02bef).

| Outcome | Verification |
| --- | --- |
| Ordinary requests can wait one hour in the queue. The protected fallback remains five minutes. | Deadline, cancellation and dispatch checks passed. [Queue deadline](https://github.com/ArborealML/Inference-Router/pull/212) |
| Private routing refused a commercial-only request before issuing a ticket. A trusted local placement streamed to completion. | Fresh Pi sessions and observed backend residency. [Private admission](https://github.com/ArborealML/Inference-Router/pull/209) |
| Standard Flash Next completed both tool continuations. | At 524288 tokens and one lane, both runs finished with a tool call followed by an ordinary stop. The continuations reused 3213 and 3215 tokens and processed 122 and 124 fresh tokens respectively. Both sent low reasoning and a 32768-token output limit. [Base-model measurements](https://github.com/ArborealML/Inference-Router/blob/main/backlog/tasks/task-265%20-%20Qualify-Flash-Next-response-completion-and-prefix-reuse-across-configured-variants.md) |
| A matching tool continuation gets its bounded scheduling opportunity. Unverified resident concurrency reads preserve the incumbent's lane count. | Verified FIFO ordering and an actual Pi number-format change that previously cost a return its place. Exact earlier live misses cannot be individually attributed. [Scheduling](https://github.com/ArborealML/Inference-Router/pull/211) · [Argument matching](https://github.com/ArborealML/Inference-Router/pull/214) |
| Pi reads reasoning presets and output ceilings from configuration. A withdrawn saved context restores to the configured default. | Installed extension tested with renamed placements and disposable sessions. A stale 32768-token ceiling became 262144 on the next request. [Capabilities](https://github.com/ArborealML/Inference-Router/pull/215) · [Saved context](https://github.com/ArborealML/Inference-Router/pull/217) |
| Shared-model routing uses each placement's own context limit. Commercial waits identify the limiting scope while independently eligible work proceeds. | Both catalog orders, one-send and refusal controls passed. Fixture limits covered provider, account, model and key; ticket and event agreed and the terminal displayed the blocker. [Shared routes](https://github.com/ArborealML/Inference-Router/pull/148) |
| Scoped commercial status and the terminal distinguish estimates, provider reports, settlement and outstanding liability. | Numbered navigation and selection verified with fixture traffic. All 14 isolated stock-executable checks passed. [Reporting](https://github.com/ArborealML/Inference-Router/pull/198) |
| The installed CLI applies supported changes with `air reload`. | A disposable service advanced from generation 1 to 2, stayed at 2 on a repeat, and refused invalid TOML. A separate held-stream test verified the original stream finished exactly once across the change. [Reload](https://github.com/ArborealML/Inference-Router/pull/216) |
| The release sample reads the fake engine’s nested context gauge. | With the original sample the router observed two slots and zero context. With the corrected sample the router observed 8192 tokens and dispatched the buffered, streaming and CLI requests. [Smoke correction](https://github.com/ArborealML/Inference-Router/pull/219) |
| The CLI identifies its build version and source commit. | Linux and Windows ran their packaged executables and checked the reported fixture version and source against the release rehearsal record. Both hosted archives were independently downloaded and verified. A public release tag was outside this run. [Build identity](https://github.com/ArborealML/Inference-Router/pull/218) · [Package rehearsal](https://github.com/ArborealML/Inference-Router/actions/runs/46880436653) |

Broader backlog work remains outside these outcomes. The next protected queue-history check is to reconnect an enrolled reader after settlement and replay the original wait with its scope intact. The next commercial enforcement check is to exercise all legacy and token-counting paths against the integrated guard. The next Pi migration check is to run the remaining auxiliary and child-session acceptance cases together.
