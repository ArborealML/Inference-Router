# Router delivery milestones

The program aims to serve private and direct commercial inference through one endpoint. Each milestone describes the evidence required to ship that capability.

## Hybrid inference delivery

[Program roadmap](m-16%20-%20independent-provider-hybrid-routing.md) groups the eight delivery outcomes below. Each task has one owning milestone. Shared prerequisites retain that owner. Task counts also include follow-up work. The first private-cluster release can qualify with fixed placement while measured fleet scoring remains open. A new build can qualify independent progress while diagnosis of an older deployment continues.

| Delivery milestone | Evidence of completion |
| --- | --- |
| [Independent provider progress](m-17%20-%20independent-provider-progress.md) | An eligible request starts on an available provider while another provider is blocked, in either direction. Both providers respect shared limits and deadlines. |
| [Standalone router and host manager](m-18%20-%20standalone-router-and-host-manager.md) | One queue and one physical authority per domain. Original requests bind to the verified instance; loss or cancellation cannot duplicate execution or release capacity early. |
| [Fixed-placement private cluster](m-6%20-%20cluster-routing-and-model-placement.md) | Either ingress reaches the sole writer. The primary retains its larger resident while the weaker peer serves Ternary Bonsai. Additional peer models and tuning follow. |
| [Private inference policy and Pi](m-19%20-%20private-inference-policy-and-pi.md) | The installed client and router keep sensitive inference private through every supported egress path, including compaction. |
| [Bounded metered inference](m-20%20-%20bounded-metered-inference.md) | Direct metered inference enforces rate, capacity and spend limits through disconnect and recovery. |
| [Subscription-aware inference](m-21%20-%20subscription-aware-inference.md) | Included capacity is shared and measured; possible paid overflow always has explicit, bounded authority. |
| [Hardware qualification and Tune](m-14%20-%20hardware-specific-inference-tuning.md) | Single-model and resumable catalog runs measure exact serving configurations on the target hardware. Operators can adopt the measured configurations. |
| [Demand-driven local allocation](m-22%20-%20demand-driven-local-allocation.md) | Measured demand changes context and concurrency independently while active work finishes safely. |

An eligible private request can proceed while a second provider is blocked. Controlled account tests also exercised shared rate limits and independent accounts. The router owns the queue and placement. A separate host manager owns the verified worker and retains physical occupancy through downstream disconnect. [Independent progress](https://github.com/ArborealML/Inference-Router/pull/101) · [Account limits](https://github.com/ArborealML/Inference-Router/pull/106) · [Standalone manager](https://github.com/ArborealML/Inference-Router/pull/107)

Either protected ingress can now reach one running writer. Hosted Linux processes verified original request bytes at the managed worker, separate downstream delivery and physical retirement, and a five-second forwarded deadline with zero backend requests and reclaimed queue capacity. Ordinary requests default to a one-hour queue deadline. Protected requests retain a five-minute fallback and honor earlier signed deadlines. Writer restart recovery also passed for direct and forwarded originals across eight isolated Linux process scenarios. The primary’s normal endpoint now streams Ternary Bonsai from the peer. The installed two-manager run through both protected ingresses remains open. [Writer recovery](https://github.com/ArborealML/Inference-Router/pull/114) [Protected ingress](https://github.com/ArborealML/Inference-Router/pull/109) · [Hosted process qualification](https://github.com/ArborealML/Inference-Router/actions/runs/46169221859) · [Ordinary queue deadline](https://github.com/ArborealML/Inference-Router/pull/212)

Protected commercial serving uses an enrolled HTTPS provider, a durable spending reservation and a current caller grant. The executable qualified with a controlled HTTPS peer. Weighted subscription allowance and worst-case spending now share one durable attempt. Hosted process tests qualified managed private and controlled HTTPS provider requests on the same shipped writer. Installed Pi privacy, live billing and subscription qualification remain open. [Combined writer](https://github.com/ArborealML/Inference-Router/pull/122) [Subscription accounting](https://github.com/ArborealML/Inference-Router/pull/118) [Private sensitivity](https://github.com/ArborealML/Inference-Router/pull/102) · [Durable spend](https://github.com/ArborealML/Inference-Router/pull/108) · [Commercial serving](https://github.com/ArborealML/Inference-Router/pull/110)

## Earlier Pi and local-switch evidence

**Pi on a running router is complete (6/6).** The deployed router served streamed Qwen and Swift turns in the same Pi session across an operator-managed selector change. Model discovery and the pinned client agreed on Qwen’s 256,000-token window. [PR #8](https://github.com/ArborealML/Inference-Router/pull/8) qualified the remaining admission check when a serving window shrinks during selection. [PR #33](https://github.com/ArborealML/Inference-Router/pull/33) completed CLI prompt parsing for both verbs, including stdin when only options are supplied.

**Local queue-driven switching passed live and shipped.** Qwen completed before the original queued DeepSeek request drove the resident change and streamed. Docker, the backend and native GPU-process observations confirmed residency. Named resource groups support N clients and N configured engines. Authenticated idle catalog reload also shipped. Exclusive control across independent processes on a shared host remains open. [Live evidence](../../docs/local-model-switching.md#verification) · [Merged implementation](https://github.com/ArborealML/Inference-Router/pull/75)

## Earlier delivery milestones

Stream integrity, switch safety and bounded admission can advance in parallel. Each later milestone depends on the specific tasks listed below.

| Outcome | What must work |
| --- | --- |
| [Pi on a running router](m-0%20-%20pi-on-a-running-router.md) | Select a verified model in pi, discover its effective context, and finish a streamed turn through the deployed router. Qualify the second model in the picker. |
| [Completion stream integrity](m-1%20-%20completion-stream-integrity.md) | Preserve upstream frames across arbitrary splits. A stalled stream releases capacity and reports a bounded error. |
| [Reliable switch and shutdown state](m-2%20-%20reliable-switch-and-shutdown-state.md) | Superseded probes cannot authorize work. Shutdown settles waiters with one cause, including under deliberately reproduced races. |
| [Bounded queue admission](m-3%20-%20bounded-queue-admission.md) | Refuse impossible work promptly and give queued work bounded memory, time and refusal events. |
| [Native model swap through Pi](m-4%20-%20native-model-swap-through-pi.md) | Match the local selector configurations, drain the incumbent and prove exact target readiness. Observe the resident change between real pi turns on A and B. |
| [Measured model scheduling](m-5%20-%20measured-model-scheduling.md) | Measured costs change placement decisions. Serve the eight B requests, then A, while bounding wait under continuing arrivals. Measure lock changes after the pi swap proof. |
| [Cluster routing and model placement](m-6%20-%20cluster-routing-and-model-placement.md) | Either ingress admits against one fleet queue. A managed peer activates the selected model and completes inference. The host can refuse unsafe placement. |

## Parallel work

| Outcome | What must work |
| --- | --- |
| [Pi ticket tracking and outage recovery](m-7%20-%20pi-ticket-tracking-and-outage-recovery.md) | Follow and cancel a queued ticket, consume a valid readiness reservation, and wait through a bounded outage in the local proxy. |
| [Configuration reload during inference](m-8%20-%20configuration-reload-during-inference.md) | Apply a validated configuration generation while active work keeps its claimed configuration. An invalid change leaves the current generation serving. |
| [Verifiable public release](m-9%20-%20verifiable-public-release.md) | Verify the canary, then publish and identify the stable Linux and Windows binaries with downloadable evidence. |
| [Repository and architecture checks](m-10%20-%20repository-and-architecture-checks.md) | Pin the lifecycle map, Git identities, board validation and coordinator handoffs with reproducible checks. |
| [Hardware-specific inference tuning](m-14%20-%20hardware-specific-inference-tuning.md) | Measure one model, search verified configurations under workload constraints, then repeat across the configured catalog with resumable runs and per-model recommendations. |

## Follow-on work

| Outcome | What must work |
| --- | --- |
| [AIR terminal serving monitor](m-15%20-%20air-terminal-serving-monitor.md) | Follow engines, queues and a selected Pi ticket through a model switch with `air top`. |
| [Operator live view](m-11%20-%20operator-live-view.md) | Bootstrap a bounded status view and follow ticket progress with the replayable event feed. |
| [Inference API qualification](m-12%20-%20inference-api-qualification.md) | Qualify adapter choices against actual client behavior, including a real tool round before introducing a Responses surface. |

## Single-host comparison and fixes

The [single-host robustness baseline](m-13%20-%20single-host-robustness-baseline.md) records the comparison with NVIDIA Personal AI Router and the readiness, transport and error-handling fixes that shipped. SPEC §14.1 tracks the remaining parity gaps. The earlier v0.9 cohort contained tasks 1 and 15. The v0.10 cohort contained tasks 10, 12 and 13. Their primary milestones now reflect what shipped, so each completed task contributes once.

Five archived records retain their outcome assignments for reference. The board excludes archived records from its completion counts.

## Dependencies that determine the order

- **Local switching** already has a live queue-driven proof on one host. Standalone host-management acceptance adds exact production admission, exclusive resource ownership and physical recovery; those obligations carry forward into private clustering.
- **Batch scheduling** consumes bounded queue waits (51) and measured activation and shutdown times (71). The lock cleanup (113) starts after the pi swap (112), with the same workload available for comparison.
- **The cluster** needs separate transport and lifecycle authority (77), a host capable of refusing unsafe work (110), and fleet-wide admission, cost and fairness (78, 71, 72). One ingress has already reached a resident model on another host. The first remaining proof uses one authoritative writer, either ingress forwarding to it, static placement, independent dispatch and managed peer activation (203, 204, 206, 77, 122, 124). Later measured placement (123) may develop against fixtures; live adaptive enablement follows fixed-placement and fairness qualification. Use protected ingress for that test. Production exposure also needs the security controls in SPEC §14.1.
- **Reload** can be designed alongside clustering. Its immutable configuration generations must agree with exact-target verification. A fixed configuration suffices for the initial native swap and two-host proof.
- **Release, tooling and UI** have independent deliverables. The retained canary provides evidence for the stable release gate. The release badge waits for the stable release. Operator views consume bounded, replayable observations.

The [SPEC](../../SPEC.md) describes the interfaces and acceptance bar. Its historical roadmap predates the native switching decision and the active fleet tasks. The milestone descriptions cite the relevant sections, and each task retains its own prerequisites and acceptance criteria.

## Reading older board snapshots

The board sorts milestones by numeric ID. Commit `54d329c` reordered the IDs and assigned historical work to its delivery outcome. For a snapshot before that commit, use the following crosswalk. The task IDs stayed stable.

| Earlier ID | Current ID | Outcome |
| --- | --- | --- |
| m-1 | m-3 | [Bounded queue admission](m-3%20-%20bounded-queue-admission.md) |
| m-2 | m-1 | [Completion stream integrity](m-1%20-%20completion-stream-integrity.md) |
| m-3 | m-2 | [Reliable switch and shutdown state](m-2%20-%20reliable-switch-and-shutdown-state.md) |
| m-6 | m-7 | [Pi ticket tracking and outage recovery](m-7%20-%20pi-ticket-tracking-and-outage-recovery.md) |
| m-7 | m-8 | [Configuration reload during inference](m-8%20-%20configuration-reload-during-inference.md) |
| m-8 | m-6 | [Cluster routing and model placement](m-6%20-%20cluster-routing-and-model-placement.md) |
| m-10 | m-11 | [Operator live view](m-11%20-%20operator-live-view.md) |
| m-11 | m-12 | [Inference API qualification](m-12%20-%20inference-api-qualification.md) |
| m-12 | m-10 | [Repository and architecture checks](m-10%20-%20repository-and-architecture-checks.md) |

The progress display counts tasks whose status is Done. A milestone reassignment also updates the task’s edit timestamp. For a completion date, use the commit that changed its status to Done.
