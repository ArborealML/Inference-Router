---
type: C4 System
title: Arboreal Inference Router
status: stable
groma:
  id: inference-router
description: Routes OpenAI-compatible inference to configured backends.
---

**Router and writer.** Owns the original ticket through admission, queueing, placement and reply. Protected ingress can relay scoped requests. See the **Router API and writer** group on the [AIR server](containers/air-server/container.md) map.

**Per-host manager.** Owns physical lifecycle and exact backend admission on one enrolled host. Combined serving co-locates both owners. See **Host manager execution** or follow [per-host dispatch](../../flows/dispatch-through-a-per-host-manager.md).

**Backends and providers.** Inference runs on external or managed engines. Docker and delegated selectors handle local switches. Commercial routes use distinct provider enrollment.

The [shared router library](containers/arboreal-inferencerouter/container.md) map groups **Request admission and policy**, **Queue and placement**, and **Backend interfaces and lifecycle**. Open [AIR command line](containers/air-cli/container.md) for **Tune workloads and evidence**.

[Pi extension](../../externals/pi-extension.md) covers context selection and sensitivity. [Observer](containers/air-successor-observer/container.md) and [head service](containers/air-operation-head/container.md) cover independent evidence and recovery. AIR’s .NET processes use Native AOT with source-generated JSON and TOML. [Architecture and serving contracts](../../../SPEC.md#4-architecture)

- **Request admission and policy** and **Queue and placement** in the [shared router library](containers/arboreal-inferencerouter/container.md) explain what can run and where it goes.
- **Host execution and recovery** in the library and the [observer](containers/air-successor-observer/container.md) and [head service](containers/air-operation-head/container.md) explain physical effects, evidence and recovery.
- [AIR command line](containers/air-cli/container.md) covers configuration, monitoring and Tune. [Pi extension](../../externals/pi-extension.md) covers client-side context selection and scoped sensitivity reads.

AIR’s .NET processes use Native AOT and source-generated JSON and TOML. [Architecture and serving contracts](../../../SPEC.md#4-architecture)
