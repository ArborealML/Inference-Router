---
id: m-6
title: "Cluster routing and model placement"
---

## Description

Publish one client-facing endpoint. Each authorized ingress forwards requests to the same authoritative router and queue. A managed peer loads the model under its own physical authority. First qualify static configured placement, independently progressing resource domains, and refusal/partition/restart/ambiguous acceptance. Do not wait for measured placement or autonomous tuning. SPEC §12.

The first deployment uses two Linux hosts and one client-facing AIR endpoint. Keep larger models on the primary. Bring the weaker peer into service first with Ternary Bonsai at its measured 8,192-token single-slot profile. Add smaller models and tune their profiles later. A later Windows peer with one RTX 3090 and 64 GiB RAM shares a GPU between native Strata and WSL2 HyperQwen. [Windows and WSL2 host management](../tasks/task-221%20-%20Manage-Windows-native-and-WSL2-engines-on-one-physical-GPU-host.md) tracks that later qualification. Linux acceptance depends on the shared manager contract and the Linux runtime evidence. It can finish before Windows qualification.

For acceptance, hold a primary stream while the existing peer model answers through either protected ingress. Verify the original ticket completes on the intended worker and the primary stays resident. Qualify managed activation and recovery separately on a known working peer recipe. Express host preferences through configuration so other hosts and models can use the same path. The peer owns local activation and reports observed readiness separately from its catalog. Make the fallback policy explicit when the peer is unavailable.

TASK-203/204 establish independent dispatch and identity. TASK-206 provides the in-process manager/issuer seam; TASK-25's assignee owns the paired production integration witness with TASK-118's sender, consumed by TASK-110; TASK-190/195/197/198 establish exact transition/recipe and recovery contracts, TASK-77 adds equivalent authenticated peer roles. TASK-122 builds fixed placement/forwarding; TASK-124 qualifies actual simultaneous streams, both Qwen models on the peer and retained primary DeepSeek, refusal/restart and explicit fallback. TASK-51 supplies finite default expiry before live rollout. TASK-219 provenance diagnosis is parallel, not a mandatory reproduction gate for a clean new build. TASK-123 offline measured scoring may overlap; enable adaptive placement after fixed placement and TASK-72 fairness are qualified. Existing forwarding and same-host evidence do not establish managed cluster qualification.

External infrastructure supplies exclusive host resource access, singleton writer, protected ingress, credential protection and cutover/rollback. A private-only release may qualify without full agent policy or commercial integration; no reachable unguarded commercial or unclassified sender is allowed in owned-policy mode. AIR manages inference within that boundary, not general host provisioning or sandboxing.
