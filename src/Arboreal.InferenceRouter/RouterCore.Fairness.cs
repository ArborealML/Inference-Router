namespace Arboreal.InferenceRouter;

public sealed partial class RouterCore
{
    private readonly record struct OverdueCandidate(int QueueIndex, QueuedRequest Request);
    private readonly record struct FairnessFence(long? NextEnqueue, TimeSpan Threshold);
    private enum FairnessCommit { Admission, Activation, Preparation, Drain }

    private ITimer? _fairnessTimer;
    private long _fairnessCapturedAt;
    private long? _nextFairnessEnqueue;

    internal bool IsFairnessOverdue(QueuedRequest request) => _scheduler is PrefixAwareScheduler &&
        _clock.GetElapsedTime(request.EnqueuedAtTimestamp) >= FairnessThreshold(CurrentGeneration);

    private bool IsLocalModelSwap(EngineRuntime engine, string model) =>
        LocalGroup(engine.Name)?.ReadModelDrain().Resident is { } resident && resident.Model != model;

    private bool IsFairnessOverdue(QueuedRequest request, EngineRuntime engine, string model) =>
        !IsLocalModelSwap(engine, model) && IsFairnessOverdue(request);

    private static TimeSpan FairnessThreshold(ConfigurationGeneration generation) =>
        TimeSpan.FromMilliseconds(generation.Settings.Scheduler.FairnessWaitMs);

    // Called under the router gate when capturing a round. A blocked overdue ticket has
    // already received its age wake. Its next wake comes from normal eligibility changes.
    private List<OverdueCandidate>? CaptureOverdue(QueueRound[] round, ConfigurationGeneration generation, long now)
    {
        if (_scheduler is not PrefixAwareScheduler) return null;

        _fairnessCapturedAt = now;
        var threshold = FairnessThreshold(generation);
        List<OverdueCandidate>? overdue = null;
        long? next = null;
        for (var index = 0; index < round.Length; index++)
        {
            foreach (var request in round[index].Snapshot.Requests)
            {
                var enqueued = request.EnqueuedAtTimestamp;
                if (_clock.GetElapsedTime(enqueued, now) >= threshold)
                    (overdue ??= []).Add(new(index, request));
                else if (request.QueueTime > threshold && (next is null || enqueued < next))
                    next = enqueued;
            }
        }

        overdue?.Sort(static (a, b) => a.Request.EnqueuedSeq.CompareTo(b.Request.EnqueuedSeq));
        _nextFairnessEnqueue = next;
        return overdue;
    }

    private void ArmFairnessWake()
    {
        if (_scheduler is not PrefixAwareScheduler) return;
        lock (_gate)
        {
            if (_closing) return;
            var due = _nextFairnessEnqueue is { } future
                ? FairnessThreshold(CurrentGeneration) - _clock.GetElapsedTime(future) : Timeout.InfiniteTimeSpan;
            if (_nextFairnessEnqueue is not null && due <= TimeSpan.Zero)
            {
                // A threshold crossed after the scan. Retry immediately; a timer for an
                // already-due instant need not run before the dispatcher parks.
                SignalDispatch();
                due = Timeout.InfiniteTimeSpan;
            }
            if (_fairnessTimer is { } timer) timer.Change(due, Timeout.InfiniteTimeSpan);
            else if (due != Timeout.InfiniteTimeSpan)
                _fairnessTimer ??= _clock.CreateTimer(static state => ((RouterCore)state!).SignalDispatch(), this,
                    due, Timeout.InfiniteTimeSpan);
        }
    }

    private bool HasFairnessPredecessor(QueuedRequest candidate, EngineRuntime selected, string model,
        ConfigurationGeneration generation, FairnessCommit commit, long now,
        ref Dictionary<EngineRuntime, PredecessorRoute>? routes, out FairnessFence fence, ExactTicketAdmission.Claim? claim = null)
    {
        fence = default;
        if (_scheduler is not PrefixAwareScheduler) return false;

        var threshold = FairnessThreshold(generation);
        if (commit == FairnessCommit.Admission &&
            (ReferenceEquals(candidate.Ticket.LocalDrain, LocalGroup(selected.Name)) && candidate.Ticket.LocalDrain is not null ||
             candidate.Ticket.CommercialPreparation is { Prepared: not null } spent && ReferenceEquals(spent.Engine, selected) &&
                spent.Model == model ||
             claim is { } exact && _admission!.HoldsDispatchReservation(exact))) return false;

        var hasOverdue = false;
        long? next = null;
        foreach (var queue in _queues.Values)
        {
            var window = queue.ReadFairnessWindow(_clock, now, threshold);
            hasOverdue |= window.HasOverdue;
            if (window.NextEnqueue is { } enqueued && (next is null || enqueued < next)) next = enqueued;
        }
        fence = new(next, threshold);
        return hasOverdue && FindFairnessPredecessor(candidate, selected, model, generation, commit, now, threshold, ref routes);
    }

    // The live scan ran under the router gate, before taking the selected queue gate.
    // The age boundary can move even while both gates are held. Retry from the outer
    // gate if another published ticket may now have priority.
    private bool FairnessFenceIsCurrent(FairnessFence fence, long at)
    {
        if (fence.NextEnqueue is not { } next || _clock.GetElapsedTime(next, at) < fence.Threshold) return true;
        SignalDispatch();
        return false;
    }

    private bool FairnessFenceIsCurrent(FairnessFence fence, RouterTicket ticket)
    {
        if (fence.NextEnqueue is null) return true;
        BeforeFairnessCommitForTests?.Invoke(ticket);
        return FairnessFenceIsCurrent(fence, _clock.GetTimestamp());
    }

    private bool FindFairnessPredecessor(QueuedRequest candidate, EngineRuntime selected, string model,
        ConfigurationGeneration generation, FairnessCommit commit, long now, TimeSpan threshold,
        ref Dictionary<EngineRuntime, PredecessorRoute>? routes)
    {
        var overdue = !IsLocalModelSwap(selected, model) && _clock.GetElapsedTime(candidate.EnqueuedAtTimestamp, now) >= threshold;
        var observedRoutes = routes;
        foreach (var queue in _queues.Values)
        {
            if (queue.HasOverdueCompetitor(_clock, now, threshold, Competes))
            {
                routes = observedRoutes;
                return true;
            }
        }
        routes = observedRoutes;
        return false;

        bool Competes(QueuedRequest earlier)
        {
            if (ReferenceEquals(earlier, candidate) || overdue && earlier.EnqueuedSeq >= candidate.EnqueuedSeq ||
                !CanCompeteForFairness(earlier, candidate, selected, model, generation, commit, ref observedRoutes)) return false;
            if (_clock.GetElapsedTime(earlier.EnqueuedAtTimestamp, _fairnessCapturedAt) < threshold) SignalDispatch();
            return true;
        }
    }

    // This eligibility check shares the same route-fit and admission probes as selection.
    // Tool holds and soft priorities are revocable when a contender reaches its age threshold.
    private bool CanCompeteForFairness(QueuedRequest earlier, QueuedRequest candidate, EngineRuntime selected,
        string selectedModel, ConfigurationGeneration generation, FairnessCommit commit,
        ref Dictionary<EngineRuntime, PredecessorRoute>? routes)
    {
        if (!IsPendingAndThreadAdmissible(earlier)) return false;
        var group = LocalGroup(selected.Name);
        var admission = _admission;
        var sameThread = ReferenceEquals(candidate.Thread, earlier.Thread) && earlier.Thread.Inflight + 1 >= earlier.Thread.MaxInflight;
        var cold = false;
        KeyValuePair<EngineRuntime, PredecessorRoute>? readyAlternative = null;
        foreach (var (engine, model) in ReadModelRoutes(generation, earlier))
        {
            if (IsLocalModelSwap(engine, model) || !AllowsOwnedRoute(earlier.Ticket, engine, model) ||
                !OwnedPreparedFor(earlier.Ticket, engine, model) ||
                !ReadTuningAdvice(earlier, engine).Allowed) continue;

            var routeGroup = LocalGroup(engine.Name);
            var sameEngine = ReferenceEquals(engine, selected);
            var exactRoute = UsesExactAdmission(engine);
            var sameManagedDomain = admission?.SharesDomain(selected.Name, engine.Name) == true;
            var conflicts = sameEngine || sameThread || group is not null && ReferenceEquals(group, routeGroup) || sameManagedDomain ||
                SharesCommercialScope(engine, model, selected, selectedModel);
            var observed = engine.ReadDispatchObservation();
            var routeObservation = new PredecessorRoute(observed, routeGroup, routeGroup?.Revision ?? 0,
                engine.HasNamedUse, engine.InferenceUses);
            if (conflicts && !sameEngine)
            {
                routes ??= [];
                routes.TryAdd(engine, routeObservation);
            }
            var fit = ReadRouteFit(earlier, engine, observed, model);
            if (PrefixAwareScheduler.DescribeTarget(earlier, fit, generation.Settings) is not { } target ||
                target.SwitchRequired && !HasLifecycleRoute(engine, model)) continue;
            var probe = ProbeRoute(earlier, engine, target, observed, generation, model);
            if (probe.Blocker is not null && !probe.Drain) continue;
            if (IsResidencyReplacementBlocked(probe, earlier) || IsToolReplacementHeld(probe, earlier, engine, model)) continue;

            if (admission is not null && (exactRoute ? admission.IsOtherDomain(earlier.Ticket, engine.Name) :
                admission.HasOutstanding(earlier.Ticket))) continue;

            if (target.SwitchRequired && _hostManager?.Owns(engine.Name) == true || probe.Drain)
            {
                if (conflicts && (probe.Drain && commit != FairnessCommit.Preparation ||
                    _hostManager?.Owns(engine.Name) == true && _hostManager.CanAccept(engine, model,
                        probe.Profile?.Name ?? engine.DefaultServingTier(model), earlier.Ticket))) cold = true;
                continue;
            }

            if (exactRoute)
            {
                var route = CaptureAdmissionRoute(engine, model, target.Profile);
                var window = EngineRuntime.RequiredWindow(probe.Profile, earlier.ExplicitContextMinimum);
                if (admission!.Capture(earlier, route, target.SwitchRequired, earlier.ExplicitContextMinimum) is not { } stamped ||
                    !CanTakePreparedOrPrepare(stamped, engine, observed, window, commit, sameManagedDomain)) continue;
            }
            else if (commit == FairnessCommit.Preparation) continue;

            // A resident alternative outside the resource in question prevents a speculative
            // drain claim. The ordered pass still prefers any ready route that does conflict.
            if (conflicts) return true;
            readyAlternative ??= new(engine, routeObservation);
        }

        if (!cold) return false;
        if (readyAlternative is not { } alternative) return true;
        routes ??= [];
        routes.TryAdd(alternative.Key, alternative.Value);
        return false;
    }

    private bool CanTakePreparedOrPrepare(ExactTicketAdmission.Claim claim, EngineRuntime engine,
        EngineRuntime.DispatchObservation observation, long window, FairnessCommit commit, bool sameDomain)
    {
        var admission = _admission!;
        if (!admission.IsOpen(claim) || !AdmissionWindowFits(admission, claim, observation.Capability, window)) return false;
        if (admission.IsPrepared(claim)) return commit != FairnessCommit.Preparation &&
            CanTakePrepared(claim, engine, observation, window);
        return sameDomain && commit == FairnessCommit.Preparation && admission.CanStartPreparation(claim);
    }
}
