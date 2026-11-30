namespace Arboreal.InferenceRouter.Lifecycle;

/// <summary>Runs one lifecycle transaction in the order that makes it safe: prove ownership, validate,
/// then mutate. It is the only place that ordering lives, which is what lets a provider be swapped
/// (a delegated selector program, the Docker Engine API, a fake in a test) without changing when the
/// router is willing to stop or start something.</summary>
/// <remarks>
/// Ordering that is deliberately <em>not</em> here yet: closing admission to the engine and draining
/// the cohort before mutating. Today a switch is started by an admitted request that counts as inflight
/// and then waits on the switch's own readiness, so draining to zero would wait on the request that
/// asked for the switch. That needs the scheduler to reserve the switch's ticket before the transaction
/// starts, and it is tracked as its own task rather than half-implemented here.
/// </remarks>
public sealed class EngineLifecycleCoordinator : IDisposable
{
    private readonly IEngineLifecycleProvider _provider;
    private readonly bool _ownsProvider;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Queue<string> _journal = new();

    /// <param name="ownsProvider">True when the coordinator created the provider and must close its
    /// connection with itself; false when the caller injected it and stays responsible for it.</param>
    public EngineLifecycleCoordinator(IEngineLifecycleProvider provider, bool ownsProvider = false)
    {
        _provider = provider ?? throw new ArgumentNullException(nameof(provider));
        _ownsProvider = ownsProvider;
    }

    public string Kind => _provider.Kind;
    internal IEngineLifecycleProvider Provider => _provider;
    internal DockerLifecycleProvider? NativeProvider => _provider as DockerLifecycleProvider;

    /// <summary>Most recent journal lines, oldest first. Advisory: it explains to an operator why a
    /// switch was refused, and it is not part of the wire contract.</summary>
    public IReadOnlyList<string> Journal
    {
        get
        {
            lock (_journal)
            {
                return [.. _journal];
            }
        }
    }

    public ReadinessPolicy Readiness(LifecycleTarget target) => _provider.Readiness(target);

    internal readonly record struct SwitchReport(LifecycleResult Result, bool RefusedBeforeMutation,
        NativeContainerObservation Baseline = default);

    public async ValueTask<LifecycleResult> SwitchAsync(LifecycleTarget target, CancellationToken ct) =>
        (await SwitchWithReportAsync(target, ct).ConfigureAwait(false)).Result;

    internal ValueTask<SwitchReport> SwitchWithReportAsync(LifecycleTarget target, CancellationToken ct) =>
        SwitchWithReportAsync(target, timing: null, incumbent: null, ct);

    internal ValueTask<SwitchReport> SwitchWithReportAsync(
        LifecycleTarget target, SwitchAttempt? timing, SwitchServingProof? incumbent, CancellationToken ct)
        => SwitchWithReportAsync(target, timing, incumbent, observeLaunch: false, ct);

    internal async ValueTask<SwitchReport> SwitchWithReportAsync(
        LifecycleTarget target, SwitchAttempt? timing, SwitchServingProof? incumbent, bool observeLaunch, CancellationToken ct,
        LocalLifecycleGroup.Lease? owner = null, Func<CancellationToken, Task<bool>>? probe = null,
        bool verifyAdoptedProfileAfterClaim = false, ConcurrencyResize? concurrencyResize = null)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        var native = NativeProvider;
        var nativeEntered = false;
        try
        {
            if (native is not null)
            {
                await native.EnterOperationAsync(ct).ConfigureAwait(false);
                nativeEntered = true;
            }
            // 1. Ownership proof first: everything below is decided by what we are allowed to touch.
            timing?.TryStartStage(SwitchStage.Ownership);
            var peers = native is not null
                ? await native.OwnedPeersUnderGateAsync(ct).ConfigureAwait(false)
                : await _provider.OwnedPeersAsync(target, ct).ConfigureAwait(false);
            var ours = new List<EnginePeer>(peers.Count);
            foreach (var peer in peers)
            {
                if (peer.OwnedByUs) ours.Add(peer);
            }
            Record($"ownership:{target.EngineName} ours={ours.Count} seen={peers.Count}");

            // An ownership query that failed is not an ownership proof. Without this, "I could not ask"
            // would look like "there is nothing to stop", and the switch would start a second copy of a
            // model that is already running.
            foreach (var peer in peers)
            {
                if (peer.QueryFailed)
                {
                    timing?.TryCompleteStage(SwitchStage.Ownership, succeeded: false);
                    return new SwitchReport(LifecycleResult.Fail(
                        $"ownership_query_failed {peer.Id}",
                        "the router could not prove which containers it already owns, so it changed nothing: fix the daemon connection and switch again"),
                        RefusedBeforeMutation: true);
                }
            }
            timing?.TryCompleteStage(SwitchStage.Ownership, succeeded: true);

            // 2. Preflight before any mutation, so a refusal costs the engine nothing it had.
            timing?.TryStartStage(SwitchStage.Preflight);
            var preflight = await _provider.PreflightAsync(target, ct).ConfigureAwait(false);
            timing?.TryCompleteStage(SwitchStage.Preflight, preflight.Succeeded);
            if (!preflight.Succeeded)
            {
                Record($"preflight_refused:{preflight.Reason}");
                return new SwitchReport(preflight, RefusedBeforeMutation: true);
            }
            Record("preflight:ok");

            if (owner is not null && native is not null &&
                !DockerLifecycleProvider.SameLocalInventory(peers, await native.ReadOwnedLocalPeersUnderGateAsync(ct).ConfigureAwait(false)))
                return new SwitchReport(LifecycleResult.Fail("group_changed", "target inventory changed during preflight"), true);

            if (owner?.Adopt is { } adopt)
            {
                var refused = new SwitchReport(LifecycleResult.Fail("resident_unverified",
                    "could not confirm the same owned resident within the original request budget"), true);
                if (native is null || probe is null && !verifyAdoptedProfileAfterClaim) return refused;
                using var checks = CancellationTokenSource.CreateLinkedTokenSource(ct, owner.Request.CallerToken);
                checks.CancelAfter(owner.Budget.Remaining);
                var replace = false;
                for (var attempt = 0; attempt < 2 && owner.CanRecover; attempt++)
                {
                    var inventory = attempt == 0 ? peers : await native.OwnedPeersUnderGateAsync(checks.Token).ConfigureAwait(false);
                    if (!inventory.Where(p => p.ContainerState is not ("exited" or "created")).SequenceEqual([adopt]) ||
                        inventory.Any(p => !p.OwnedByUs || p.QueryFailed)) continue;
                    var candidate = await native.InspectResidentAsync(target, adopt, checks.Token).ConfigureAwait(false);
                    if (candidate is not { } verified) continue;
                    // The vLLM profile check shares the post-launch verifier. This gate only
                    // establishes the resident it will have to prove before admitting traffic.
                    var ready = verified.SettingsMatch && (verifyAdoptedProfileAfterClaim ||
                        await probe!(checks.Token).ConfigureAwait(false));
                    if (!await owner.OtherEnginesVacantAsync(target, checks.Token).ConfigureAwait(false)) continue;
                    var latest = await native.OwnedPeersUnderGateAsync(checks.Token).ConfigureAwait(false);
                    if (latest.Any(p => p.QueryFailed || !p.OwnedByUs) ||
                        !latest.Where(p => p.ContainerState is not ("exited" or "created")).SequenceEqual([adopt])) continue;
                    if (!await native.StillSameResidentAsync(verified, checks.Token).ConfigureAwait(false)) continue;
                    if (!owner.CanRecover || checks.IsCancellationRequested) return refused;
                    if (ready)
                        return new(new LifecycleResult { Succeeded = true, Reason = "resident_reused",
                            NativeLaunch = verified.Launch }, true, verified.Baseline);
                    ours = [adopt];
                    replace = true;
                    break;
                }
                if (!replace || !owner.CanRecover || checks.IsCancellationRequested) return refused;
            }

            if (concurrencyResize is { } resize)
            {
                // A resize may stop only the exact running incumbent. Stopped recipes can
                // remain on the daemon, and a second active container withdraws permission.
                ours.RemoveAll(static peer => peer.ContainerState is "exited" or "created");
                if (native is null || ours is not [var current] ||
                    !await ProveConcurrencyIncumbentAsync(native, resize, target, current, ct).ConfigureAwait(false) ||
                    !resize.TryAuthorize())
                    return new(LifecycleResult.Fail("concurrency_resize_stale", "the drained resident or requested expansion changed"), true);
            }

            // 3. Stop only what the ownership proof claims. An unowned peer never reaches the provider,
            // so a provider that reports foreign containers cannot be talked into stopping them.
            if (ours.Count > 0)
            {
                timing?.TryStartStage(SwitchStage.Shutdown);
                var stopped = native is not null
                    ? await native.StopUnderGateAsync(ours, timing is null ? null : timing.ObserveNativeStop, ct, owner).ConfigureAwait(false)
                    : await _provider.StopAsync(target, ours, ct).ConfigureAwait(false);
                timing?.TryCompleteShutdown(stopped.Succeeded, VerifiedShutdown(stopped, incumbent), stopped.NativeStops);
                if (!stopped.Succeeded)
                {
                    Record($"stop_failed:{stopped.Reason}");
                    return new SwitchReport(stopped, RefusedBeforeMutation: false);
                }
                if (concurrencyResize is not null &&
                    (stopped.NativeStops is not [{ Stop: NativeStopDisposition.Stopped }]))
                    return new(LifecycleResult.Fail("resident_stop_unconfirmed", "the exact running resident did not acknowledge stop"), false);
                Record($"stopped:{ours.Count}");
            }

            // 4. Launch the exact target. Readiness is proved by whoever owns the engine's health probe
            // (the runtime), not here: this step only claims the launch was accepted.
            if (owner is not null && native is not null && !await owner.OtherEnginesVacantAsync(target, ct).ConfigureAwait(false))
                return new SwitchReport(LifecycleResult.Fail("group_changed", "another group member is active before launch"), false);
            if (concurrencyResize is { } operation &&
                !await operation.OtherEnginesVacantAsync(target, ct).ConfigureAwait(false))
                return new(LifecycleResult.Fail("group_changed", "another group member is active before launch"), false);
            if (owner is { CanRecover: false })
                return new SwitchReport(LifecycleResult.Fail("recovery_owner_ended", "the switch owner ended before launch"), false);
            var delegated = string.Equals(_provider.Kind, DelegatedExecProvider.ProviderKind, StringComparison.Ordinal);
            timing?.TryStartStage(delegated ? SwitchStage.DelegatedCommand : SwitchStage.Launch);
            var launched = native is not null
                ? await native.LaunchUnderGateAsync(target, ct).ConfigureAwait(false)
                : await _provider.LaunchAsync(target, ct).ConfigureAwait(false);
            if (delegated) timing?.TryCompleteStage(SwitchStage.DelegatedCommand, launched.Succeeded);
            else timing?.TryCompleteNativeLaunch(launched.Succeeded, launched.NativeLaunch);
            if (!launched.Succeeded)
            {
                Record($"launch_failed:{launched.Reason}");
                return new SwitchReport(launched, RefusedBeforeMutation: false);
            }
            Record($"launched:{target.Model}");
            if (!observeLaunch || native is null || launched.NativeLaunch is not { } launch)
                return new SwitchReport(launched, RefusedBeforeMutation: false);

            using var baselineDeadline = ReadinessDeadline.Start(native.ObservationClock, native.ObservationTimeout, ct);
            var baseline = await native.ObserveContainerAsync(launch, baselineDeadline).ConfigureAwait(false);
            return new SwitchReport(launched, RefusedBeforeMutation: false, baseline.Observation);
        }
        finally
        {
            if (nativeEntered) native!.ExitOperation();
            _gate.Release();
        }
    }

    private static async ValueTask<bool> ProveConcurrencyIncumbentAsync(DockerLifecycleProvider native, ConcurrencyResize resize,
        LifecycleTarget target, EnginePeer current, CancellationToken ct)
    {
        if (resize.Incumbent.NativeWatch is not { Health: NativeLaunchHealth.Eligible, Baseline: { } stamp } watch ||
            !watch.Launch.Matches(current) || current.ContainerState != "running" ||
            !await resize.OtherEnginesVacantAsync(target, ct).ConfigureAwait(false)) return false;
        var latest = await native.ReadOwnedLocalPeersUnderGateAsync(ct).ConfigureAwait(false);
        if (latest.Any(static peer => peer.QueryFailed || !peer.OwnedByUs) ||
            !latest.Where(static peer => peer.ContainerState is not ("exited" or "created")).SequenceEqual([current]))
            return false;

        using var limit = ReadinessDeadline.Start(native.ObservationClock, native.ObservationTimeout, ct);
        if (watch.ServingProcess is { } process)
        {
            var read = await native.ObserveVllmAsync(watch.Launch, stamp, limit).ConfigureAwait(false);
            return read.Outcome == ReadinessStepOutcome.Completed &&
                read.Observation is { Status: NativeContainerStatus.Running, Evidence: { } evidence } &&
                evidence.Process == process && evidence.Slots == resize.Incumbent.Serving.TotalSlots;
        }
        var observed = await native.ObserveContainerAsync(watch.Launch, limit).ConfigureAwait(false);
        return observed.Outcome == ReadinessStepOutcome.Completed &&
            observed.Observation is { Status: NativeContainerStatus.Running, Stamp: var confirmed } && confirmed == stamp;
    }

    private static SwitchSampleKey? VerifiedShutdown(LifecycleResult result, SwitchServingProof? incumbent)
    {
        if (!result.Succeeded || result.NativeStops.Length != 1 ||
            incumbent is not { NativeLaunch: { } launch })
            return null;
        var actual = result.NativeStops[0];
        return actual.Stop == NativeStopDisposition.Stopped &&
            (actual.Removal is NativeRemovalDisposition.NotRequested or NativeRemovalDisposition.Removed) &&
            launch.Matches(actual.Peer) && launch.Matches(incumbent.Target)
            ? incumbent.Target
            : null;
    }

    // IDISP007 assumes an injected dependency stays the caller's; here the coordinator may have created
    // the provider itself (EngineRuntime does), and _owns_provider is exactly that distinction.
    [System.Diagnostics.CodeAnalysis.SuppressMessage("IDisposableAnalyzers.Correctness",
        "IDISP007:Don't dispose injected",
        Justification = "The provider is disposed only when the coordinator constructed it (_ownsProvider).")]
    public void Dispose()
    {
        // The gate is deliberately **not** disposed. A lifecycle transaction still running holds it, and the
        // release in its finally then answers ObjectDisposedException — which the switch can only report as a
        // failure it does not understand ("cannot access a disposed object"), a shutting-down router described
        // as a broken engine. Cancellation on the transaction's own token is what stops a waiting switch; the
        // semaphore is collected with the runtime. Same reasoning as the engine's switch lock.
        if (_ownsProvider) (_provider as IDisposable)?.Dispose();   // only what we created
    }

    private void Record(string line)
    {
        lock (_journal)
        {
            _journal.Enqueue(line);
            while (_journal.Count > 24) _journal.Dequeue();
        }
    }
}
