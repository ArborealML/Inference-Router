---
id: TASK-183
title: Let AIR choose the serving profile and scale concurrency from queue demand
status: In Progress
assignee:
  - '@gpt-6.2-sol-config'
created_date: '2026-11-25T07:49:00Z'
updated_date: '2026-11-29T01:27:00Z'
labels: []
milestone: m-22
dependencies:
  - TASK-203
references:
  - src/Arboreal.InferenceRouter/RouterCore.Admission.cs
  - src/Arboreal.InferenceRouter.Server/ProtectedIngressProtocol.cs
priority: high
ordinal: 175000
---

## Description

<!-- SECTION:DESCRIPTION:BEGIN -->
Add strict numeric context-floor and independent fit/admission reporting without breaking existing explicit named-profile semantics. Client names model and optional hard floor; AIR chooses suitable qualified recipe for numeric mode. Elective optimization is separate.
<!-- SECTION:DESCRIPTION:END -->

## Acceptance Criteria
<!-- AC:BEGIN -->
- [ ] #1 A fitting verified resident serves without relaunch; busy preferred route cannot hide other eligible ready alternatives.
- [ ] #2 Candidate floor is max(client minimum, rendered input plus enforced output/reasoning and reserve); reject malformed/repeated/overflow/conflicting fields and qualify exact or conservative counts.
- [ ] #3 Additive numeric API preserves documented explicit legacy profile semantics; ambiguous exact recipe refuses. No legacy header retirement before supported installed client migration.
- [ ] #4 Report context, physical lanes, admission target, active/reserved and available capacity separately; admission target does not reclaim physical KV allocation.
- [ ] #5 Busy compatible resident does not force context escalation; compare eligible alternatives or wait under independent policy.
- [ ] #6 Numeric-mode fixtures preserve existing recipe-bound conformance and never grant unqualified lanes; actual new launch enablement waits for the applicable host/conformance contracts.
- [ ] #7 SPEC §§5–7, 10, 14 pin fit and compatibility; capture fixtures exercise local-only count/tokenize without external disclosure.
- [ ] #8 Existing catalog/status/CLI/monitor distinguish required and allocated context, physical lanes, admission target and actual occupancy using shared bounded read models.
<!-- AC:END -->

## Implementation Plan

<!-- SECTION:PLAN:BEGIN -->
Add an independently advertised automatic protocol and an explicit version on requests with a positive minimum. Keep v1 discovery and old clients functional. Pi treats its ceiling as a local conversation and compaction setting. Freeze the authorized canonical request once. Measure directly on the original queued ticket before marking a drain, reserving a slot or stopping a backend. Run I/O outside queue locks under the earlier original deadline and host budget. Enforce policy before disclosure. Publish only to the same ticket, projection, settings and generation. Exclude unmeasured tickets from competition for capacity. Keep per-route demand and require the greater of the intentional floor and measured input, output, guard growth and slack. Reuse a fitting resident; compare independently qualified warm alternatives or wait when busy. Select the smallest fitting qualified tier with stable ties. Cross-tier measurement requires a verified compatibility identity covering implementation, tokenizer, template and every fit-affecting setting. A fully cold model requires an authorized independent counter. Recheck receipt arithmetic, digest and current worker, forward identical bytes once, and preserve typed refusal, cancellation and bounded streaming. Qualify busy alternatives, unrelated route proofs, cold start, timeout and policy changes.
<!-- SECTION:PLAN:END -->

## Implementation Notes

<!-- SECTION:NOTES:BEGIN -->
The [explicit minimum](https://github.com/ArborealML/Inference-Router/pull/138) and the [Maya native planner](https://github.com/ArborealML/project-maya/pull/3) landed. The [automatic warm route](https://github.com/ArborealML/Inference-Router/pull/144) passed 98 focused Release tests and Native AOT with zero warnings. Buffered and streamed requests through the compiled server and real Maya fit handler each sent one authenticated application POST. Generation used a scripted worker. Cold measurement, equivalent recipe proof and installed qualification remain open.
<!-- SECTION:NOTES:END -->
