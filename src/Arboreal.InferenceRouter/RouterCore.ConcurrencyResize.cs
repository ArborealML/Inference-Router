using Arboreal.InferenceRouter.Lifecycle;

namespace Arboreal.InferenceRouter;

public sealed partial class RouterCore
{
    private sealed record LaneExpansion(EngineRuntime Engine, LocalLifecycleGroup? Group, AdmissionConcurrencyScope Scope,
        EngineCapability Incumbent, ServingProfile Profile, int Desired, long Began, TimeSpan DrainBudget)
    {
        internal Task? Work;
        internal bool Authorized;
        internal bool Superseded;
    }

    private sealed record FailedExpansion(AdmissionConcurrencyScope Scope, NativeLaunchWatch? Resident,
        int Desired, ServingProfile Profile, string State);

    // Each native lifecycle group has one physical resident. These fences and
    // the final queue take use the router gate. Group leases cover late I/O.
    private readonly Dictionary<object, LaneExpansion> _laneExpansions = [];
    private readonly Dictionary<EngineRuntime, FailedExpansion> _failedExpansions = [];
    private ITimer? _concurrencyDrainTimer;

    private static object ExpansionDomain(EngineRuntime engine, LocalLifecycleGroup? group) => (object?)group ?? engine;

    private LaneExpansion? ReadLaneExpansion(EngineRuntime engine) =>
        _laneExpansions.GetValueOrDefault(ExpansionDomain(engine, LocalGroup(engine.Name)));

    private bool ConcurrencyFenced(EngineRuntime engine) =>
        ReadLaneExpansion(engine) is not null || LocalGroup(engine.Name) is { } group && _concurrencyStartup.ContainsKey(group);

    private void ReconcileConcurrency()
    {
        if (_concurrency is null) return;
        lock (_gate)
        {
            if (_closing || _serviceRestartCommitted) return;
            if (!_concurrency.HasTargets && _laneExpansions.Count == 0)
            {
                _concurrencyDrainTimer?.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
                return;
            }
            foreach (var engine in CurrentGeneration.Engines.Values)
                RefreshConcurrencyExpansion(engine);

            var interval = Timeout.InfiniteTimeSpan;
            foreach (var expansion in _laneExpansions.Values)
            {
                if (expansion.Work is not null) continue;
                var remaining = TimeSpan.FromTicks(Math.Max(0, RemainingConcurrencyDrain(expansion).Ticks));
                if (interval == Timeout.InfiniteTimeSpan || remaining < interval) interval = remaining;
            }
            if (_concurrencyDrainTimer is null && interval != Timeout.InfiniteTimeSpan)
                _concurrencyDrainTimer = _clock.CreateTimer(static owner => ((RouterCore)owner!).SignalDispatch(),
                    this, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
            _concurrencyDrainTimer?.Change(interval, Timeout.InfiniteTimeSpan);
        }
    }

    // Caller holds the router gate. Install the fence before admitting any more work.
    private void RefreshConcurrencyExpansion(EngineRuntime engine)
    {
        var group = LocalGroup(engine.Name);
        if (group is not null && _concurrencyStartup.ContainsKey(group)) return;
        var domain = ExpansionDomain(engine, group);
        var previous = _laneExpansions.GetValueOrDefault(domain);
        if (previous is not null && (!ReferenceEquals(previous.Engine, engine) || previous.Work is not null)) return;
        if (_serviceDraining && previous is null) return;

        var incumbent = engine.Capability;
        if (engine.ReadConcurrencyScope(incumbent) is not { } scope || _concurrency!.Desired(scope) is not { } desired ||
            ReadConcurrencyExpansion(engine, incumbent, scope, desired, out _) is not { } profile ||
            CurrentExpansionFailure(engine, incumbent, scope, desired, profile) is not null)
        {
            if (previous is not null)
            {
                _laneExpansions.Remove(domain);
                group?.SetConcurrencyDrain(false);
            }
            return;
        }

        var budgetMs = CurrentGeneration.Settings.Scheduler.SwitchWaitTimeoutMs;
        var expansion = previous is { } pending && pending.Scope == scope && pending.Desired == desired
            ? pending with { Incumbent = incumbent, Profile = profile }
            : new LaneExpansion(engine, group, scope, incumbent, profile, desired,
                _clock.GetTimestamp(), TimeSpan.FromMilliseconds(budgetMs > 0 ? budgetMs : 30_000));
        if (RemainingConcurrencyDrain(expansion) <= TimeSpan.Zero)
        {
            _failedExpansions[engine] = new(scope, incumbent.NativeWatch, desired, profile, "drain_timed_out");
            _laneExpansions.Remove(domain);
            group?.SetConcurrencyDrain(false);
            return;
        }
        _laneExpansions[domain] = expansion;
        group?.SetConcurrencyDrain(true);
        if (engine.Inflight != 0 || engine.InferenceUses != 0 || engine.HasNamedUse || engine.HasMayaPlan ||
            group?.IsIdle == false || _engineAdminUsers.ContainsKey(engine))
            return;

        _engineAdminUses++;
        expansion.Work = ExecuteConcurrencyExpansionAsync(domain, expansion);
    }

    private TimeSpan RemainingConcurrencyDrain(LaneExpansion expansion) =>
        expansion.DrainBudget - _clock.GetElapsedTime(expansion.Began);

    private ServingProfile? ReadConcurrencyExpansion(EngineRuntime engine, EngineCapability incumbent,
        AdmissionConcurrencyScope scope, int? desired, out bool ambiguous)
    {
        ambiguous = false;
        var group = LocalGroup(engine.Name);
        if (desired is not { } requested || requested <= incumbent.Serving.TotalSlots ||
            engine.NeedsConcurrencyRetirementProof(incumbent, scope.Model) ||
            incumbent.NativeWatch is not { Health: NativeLaunchHealth.Eligible, Baseline: not null } watch ||
            watch.Launch.Model != scope.Model || group?.IsResident(engine.Name, scope.Model) == false ||
            group?.ReadDrainInterest().Owner is not null)
            return null;
        var window = incumbent.Serving.ContextWindow;
        return engine.CanExpandConcurrency(scope.Model, window, incumbent.Serving.TotalSlots) &&
            ReadConcurrencyContextFloor(engine, scope.Model, window) is { } floor
            ? engine.FindConcurrencyProfile(scope.Model, window, floor, incumbent.Serving.TotalSlots, requested, out ambiguous)
            : null;
    }

    private long? ReadConcurrencyContextFloor(EngineRuntime engine, string model, long residentWindow)
    {
        // A smaller window needs demand evidence. A pending unknown fit or pinned
        // profile retains the current window. Existing physical use drains separately.
        long floor = 0;
        bool canContract = true;
        var generation = CurrentGeneration;
        foreach (var queue in _queues.Values)
        {
            if (!string.Equals(queue.Model, model, StringComparison.OrdinalIgnoreCase) &&
                !generation.Settings.LogicalModels.ContainsKey(queue.Model)) continue;
            foreach (var request in queue.CaptureRound().Requests)
            {
                if (request.Ticket.IsTerminal || ReadQueueEnd(request) is not null ||
                    request.LogicalIntent is { } logical && !logical.Candidates.Contains(new ModelRoute(engine, model)) ||
                    !AllowsOwnedRoute(request.Ticket, engine, model)) continue;
                if (request.Request.Options?.Profile is not null || request.PreferredProfile is not null || request.Request.Tuning is not null ||
                    request.ExplicitContextMinimum > residentWindow)
                    return null;
                if (request.ExplicitContextMinimum <= 0 || request.Request.Options?.NumericContextMinimum is not null ||
                    request.AutomaticFit is not null) canContract = false;
                floor = Math.Max(floor, request.ExplicitContextMinimum);
            }
        }
        return canContract && floor > 0 ? floor : residentWindow;
    }

    private string? CurrentExpansionFailure(EngineRuntime engine, EngineCapability incumbent, AdmissionConcurrencyScope scope,
        int desired, ServingProfile profile) =>
        _failedExpansions.GetValueOrDefault(engine) is { } failed && failed.Scope == scope &&
        failed.Resident == incumbent.NativeWatch && failed.Desired == desired && failed.Profile == profile ? failed.State : null;

    private bool AuthorizeConcurrencyExpansion(object domain, LaneExpansion expansion)
    {
        lock (_gate)
        {
            if (_closing || !ReferenceEquals(_laneExpansions.GetValueOrDefault(domain), expansion) ||
                !ReferenceEquals(CurrentGeneration.Engines.GetValueOrDefault(expansion.Engine.Name), expansion.Engine) ||
                _concurrency!.Desired(expansion.Scope) != expansion.Desired ||
                expansion.Engine.Capability.SwitchingToward != expansion.Scope.Model ||
                expansion.Engine.Inflight != 0 || expansion.Engine.InferenceUses != 0 || expansion.Engine.HasNamedUse || expansion.Engine.HasMayaPlan ||
                expansion.Group?.IsIdle == false ||
                ReadConcurrencyExpansion(expansion.Engine, expansion.Incumbent, expansion.Scope, expansion.Desired, out _) != expansion.Profile)
            {
                expansion.Superseded = true;
                return false;
            }

            expansion.Authorized = true;
            return true;
        }
    }

    private async Task ExecuteConcurrencyExpansionAsync(object domain, LaneExpansion expansion)
    {
        // Let control publication leave the router and engine gates before provider work starts.
        await Task.Yield();
        var engine = expansion.Engine;
        var scope = expansion.Scope;
        bool ready = false;
        try
        {
            var authorization = new ConcurrencyResize(expansion.Incumbent, engine, expansion.Group,
                () => AuthorizeConcurrencyExpansion(domain, expansion), _shutdownToken);
            var result = await engine.EnsureLoadedAsync(scope.Model, expansion.Profile, Timeout.InfiniteTimeSpan,
                queue: null, _shutdownToken, exactProfile: true, concurrencyResize: authorization).ConfigureAwait(false);
            var verified = engine.Capability;
            ready = result.Result.IsReady && verified.Healthy &&
                verified.Serving.MatchesExactly(scope.Model, expansion.Profile) &&
                engine.MatchesNamedResident(scope.Model, expansion.Profile, verified);
        }
        catch (OperationCanceledException) when (_shutdownToken.IsCancellationRequested) { }
        catch (Exception)
        {
            engine.Emit("engine.switch_failed", model: scope.Model, reason: "concurrency_expansion_failed");
        }
        finally
        {
            lock (_gate)
            {
                if (!ready && !expansion.Superseded && _concurrency!.Desired(scope) == expansion.Desired &&
                    (ReferenceEquals(engine.Capability, expansion.Incumbent) || expansion.Authorized ||
                     engine.Capability.NativeWatch == expansion.Incumbent.NativeWatch))
                    _failedExpansions[engine] = new(scope, engine.Capability.NativeWatch, expansion.Desired, expansion.Profile, "expansion_failed");
                _laneExpansions.Remove(domain);
                expansion.Group?.SetConcurrencyDrain(false);
                _engineAdminUses--;
            }
            SignalDispatch();
        }
    }

    private static ServingProfile? PreferConcurrencyForColdLaunch(QueuedRequest request, EngineRuntime engine, string model,
        ServingProfile? selected, bool switchRequired)
    {
        if (!switchRequired || request.HasProfileSelection ||
            request.PreferredProfile is not null || engine.DesiredConcurrency(model) is not { } desired ||
            engine.NeedsConcurrencyRetirementProof(engine.Capability, model)) return selected;
        var baseProfile = selected ?? engine.GetProfile(model, engine.DefaultServingTier(model));
        return baseProfile is not null ?
            engine.FindConcurrencyProfile(model, baseProfile.MaxContext, baseProfile.MaxContext, baseProfile.MaxSlots, desired, out _) ?? selected :
            selected;
    }
}
