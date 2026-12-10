namespace Arboreal.InferenceRouter;

public sealed partial class RouterCore
{
    private Dictionary<LocalLifecycleGroup, GroupOrder>? _activeMeasuredBatches;
    private Dictionary<LocalLifecycleGroup, (long Revision, long Enqueue, long Priority, string Outcome)>? _lastQueuedGroupDiagnostic;

    private sealed class GroupComparisonRound(GroupSchedulingMode mode)
    {
        internal readonly GroupSchedulingMode Mode = mode;
        internal readonly string ModeName = mode == GroupSchedulingMode.Measured ? "measured" : "shadow";
        internal readonly Dictionary<LocalLifecycleGroup, GroupOrder> Orders = [];
        internal readonly List<RouterEvent> Diagnostics = [];
        internal readonly HashSet<LocalLifecycleGroup> ToolGroups = [];
        internal PhysicalTimingSnapshot? Timing;
        internal bool PlanCommitted;
    }

    private sealed record GroupOrder(LocalLifecycleGroup Group, ConfigurationGeneration Generation,
        long GroupRevision, long EnqueueSequence, long PriorityRevision, ThreadPriority Priority,
        Dictionary<EngineRuntime, EngineRuntime.DispatchObservation> Observations,
        Dictionary<QueuedRequest, GroupWorkItem> Cohort, GroupSchedulingEstimate First, QueuedRequest? BatchOwner = null)
    {
        internal bool Prefers(PhysicalTimingRoute route) => First.Engine == route.Engine && First.Model == route.Model;
        internal bool DefersPredecessor(QueuedRequest request, QueuedRequest earlier) =>
            !ReferenceEquals(request.Thread, earlier.Thread) &&
            earlier.PriorityNode.Priority == Priority && request.PriorityNode.Priority == Priority &&
            Cohort.TryGetValue(earlier, out var item) && !Prefers(item.Route);
    }

    private GroupComparisonRound? OpenGroupComparisons(ConfigurationGeneration generation)
    {
        var mode = generation.Settings.Scheduler.GroupScheduling;
        return mode != GroupSchedulingMode.Off && _physicalTiming is not null &&
            _scheduler is PrefixAwareScheduler && _writerJournal is null
            ? new(mode)
            : null;
    }

    private bool GroupOrderIsCurrent(GroupOrder? order) =>
        order is null || ReferenceEquals(order.Generation, CurrentGeneration) &&
        order.Group.Revision == order.GroupRevision && _seq == order.EnqueueSequence && _pendingPriorityRevision == order.PriorityRevision &&
        order.Observations.All(static item => item.Key.IsDispatchObservationCurrent(item.Value));

    private void CaptureQueuedGroupComparisons(ConfigurationGeneration generation, QueueRound[] round, GroupComparisonRound comparisons)
    {
        if (_activeMeasuredBatches is { } batches)
            foreach (var (group, prior) in batches)
            {
                if (RefreshMeasuredBatch(prior, generation) is { } current)
                    comparisons.Orders.TryAdd(group, current);
                else if (prior.BatchOwner is not { } owner || !group.OwnsPendingSwitch(owner))
                    batches.Remove(group);
            }

        if (round.Length < 2) return;
        foreach (var group in _localGroups.Values.Distinct())
        {
            if (comparisons.ToolGroups.Contains(group) || comparisons.Orders.ContainsKey(group) ||
                _toolContinuationDomains?.GetValueOrDefault(group) is { Offers.Count: > 0 }) continue;
            _ = CompareGroup(generation, round, comparisons, group, offer: null);
        }
    }

    private GroupOrder? RefreshMeasuredBatch(GroupOrder prior, ConfigurationGeneration generation)
    {
        if (!ReferenceEquals(prior.Generation, generation) || _seq != prior.EnqueueSequence ||
            _pendingPriorityRevision != prior.PriorityRevision ||
            _toolContinuationDomains?.GetValueOrDefault(prior.Group) is { Offers.Count: > 0 } ||
            prior.Group.ReadDrainInterest().Owner is not null ||
            !generation.Engines.TryGetValue(prior.First.Engine, out var engine)) return null;
        var revision = prior.Group.Revision;
        var observed = engine.ReadDispatchObservation();
        if (!prior.Group.IsResident(prior.First.Engine, prior.First.Model) ||
            !observed.Capability.Healthy || observed.Capability.SwitchingToward is not null) return null;

        foreach (var (request, item) in prior.Cohort)
        {
            if (prior.Prefers(item.Route) && GroupWinnerCanProgress(prior, request, item.Route, engine, observed,
                completingBatch: true))
                return prior with { GroupRevision = revision, Observations = new() { [engine] = observed } };
        }
        return null;
    }

    private void KeepMeasuredBatch(GroupOrder? order, QueuedRequest selected)
    {
        if (order is not null && order.Cohort.Count(pair => order.Prefers(pair.Value.Route)) > 1)
            (_activeMeasuredBatches ??= [])[order.Group] = order with { BatchOwner = selected };
    }

    private GroupSchedulingObservation? CompareGroup(ConfigurationGeneration generation, QueueRound[] round,
        GroupComparisonRound comparisons, LocalLifecycleGroup group, ToolContinuationOffer? offer)
    {
        if (!group.TryReadIdleResident(out var identity, out var revision) ||
            !generation.Engines.TryGetValue(identity.Engine, out var engine) ||
            !IsToolContinuationRoute(engine) || UsesExactAdmission(engine) ||
            _toolContinuationDomains?.GetValueOrDefault(group) is { ProtectedThrough: > 0 } state &&
                HasProtectedToolContender(group, state.ProtectedThrough, generation)) return null;
        var observed = engine.ReadDispatchObservation();
        if (observed.Inflight != 0 || !observed.HasCapacity ||
            observed.Capability is not { Healthy: true, SwitchProof: { NativeLaunch: not null } proof } ||
            !engine.CanServeModel(identity.Model, observed.Capability)) return null;

        var resident = new PhysicalTimingRoute(group.Name, engine.Name, identity.Model,
            proof.Target.EffectiveProfile).WithCapacity(observed);
        if (resident.ContextWindow is null || resident.PhysicalLanes is null || resident.AdmissionLanes is null) return null;

        var observations = new Dictionary<EngineRuntime, EngineRuntime.DispatchObservation> { [engine] = observed };
        var cohort = new Dictionary<QueuedRequest, GroupWorkItem>();
        var items = new List<GroupWorkItem>();
        var threads = new HashSet<RouterThread>();
        if (offer is not null) threads.Add(offer.Thread);
        var now = _clock.GetTimestamp();
        var holdLimit = TimeSpan.MaxValue;
        ThreadPriority? priority = null;
        var hasResidentWork = false;
        var hasChallenger = false;
        foreach (var queue in round)
            foreach (var request in queue.Snapshot.Requests)
            {
                if (!IsPendingAndThreadAdmissible(request)) continue;
                var relevant = ReadMeasuredWork(request, group, resident, generation, observations, out var item);
                if (relevant == GroupWorkEligibility.Outside) continue;
                // Measuring and changing an ordinary cross-model order must leave ordinary intra-model and
                // independent routing intact. Ambiguous placement, policy or a shared thread falls back.
                if (relevant != GroupWorkEligibility.Fixed || items.Count == MeasuredGroupScheduling.CohortLimit ||
                    !threads.Add(request.Thread) || item.Route.Model == resident.Model && IsFairnessOverdue(request) ||
                    priority is { } existing && request.PriorityNode.Priority != existing) return null;
                priority ??= request.PriorityNode.Priority;
                if (item.Route == resident) hasResidentWork = true;
                else hasChallenger = true;
                items.Add(item);
                cohort.Add(request, item);
                var age = _clock.GetElapsedTime(request.EnqueuedAtTimestamp, now);
                var remaining = request.QueueTime - age;
                if (item.Route.Model == resident.Model && FairnessThreshold(generation) - age < remaining)
                    remaining = FairnessThreshold(generation) - age;
                if (remaining < holdLimit) holdLimit = remaining;
            }

        if (!hasChallenger || offer is null && !hasResidentWork || holdLimit <= TimeSpan.Zero ||
            items.Select(static item => (item.Route.Engine, item.Route.Model)).Distinct().Count() !=
                items.Select(static item => item.Route).Distinct().Count()) return null;
        GroupToolOpportunity? pending = null;
        if (offer is not null)
        {
            var elapsed = _clock.GetElapsedTime(offer.SettledAt, now);
            if (elapsed < TimeSpan.Zero || elapsed >= PhysicalTimingHistory.ToolReturnWindow) return null;
            if (holdLimit > PhysicalTimingHistory.ToolReturnWindow - elapsed)
                holdLimit = PhysicalTimingHistory.ToolReturnWindow - elapsed;
            // The parent supplies the only known forecast payload size. A single physical slot with
            // no intervening admission can retain its verified transcript and observed prefix.
            var reuse = resident.PhysicalLanes == 1 && offer.AdmissionClaims == observed.AdmissionClaims;
            pending = new(new(resident, offer.Mode, offer.ParentPromptTokens), elapsed, holdLimit,
                offer.Interval < holdLimit ? offer.Interval : holdLimit, reuse);
        }

        var snapshot = comparisons.Timing ??= ReadPhysicalTimingPrediction();
        var advice = new MeasuredGroupScheduling(snapshot).Compare(resident, items, pending, comparisons.ModeName);
        var best = MeasuredGroupScheduling.BestIndex(advice);
        var order = best < 0 ? null : new GroupOrder(group, generation, revision, _seq, _pendingPriorityRevision,
            priority!.Value, observations, cohort, advice.Estimates[best]);
        if (!GroupOrderIsCurrent(order)) return null;
        var stamp = (revision, _seq, _pendingPriorityRevision, advice.Outcome);
        if (offer is not null || _lastQueuedGroupDiagnostic?.GetValueOrDefault(group) != stamp)
        {
            // Keep even a multi-model event inside the monitor's SSE line limit.
            const int reportedTargets = 16;
            var estimates = advice.Estimates.Take(reportedTargets).ToArray();
            if (best >= estimates.Length) estimates[^1] = advice.Estimates[best];
            for (var i = 0; i < estimates.Length; i++)
                estimates[i] = estimates[i] with
                {
                    Engine = WireText.Bound(estimates[i].Engine, 48), Model = WireText.Bound(estimates[i].Model, 48),
                };
            var diagnostic = advice with { Group = WireText.Bound(advice.Group, 96), Estimates = estimates };
            comparisons.Diagnostics.Add(new RouterEvent
            {
                Kind = "scheduler.group_comparison", Engine = engine.Name, Model = resident.Model,
                Reason = best < 0 ? advice.Outcome : best == 0 ? "resident_first" : "challenger_first",
                GroupScheduling = diagnostic,
            });
            if (offer is null) (_lastQueuedGroupDiagnostic ??= [])[group] = stamp;
        }
        if (comparisons.Mode == GroupSchedulingMode.Measured && order is not null)
            comparisons.Orders.Add(group, order);
        return advice;
    }

    private enum GroupWorkEligibility { Outside, Ambiguous, Fixed }

    private GroupWorkEligibility ReadMeasuredWork(QueuedRequest request, LocalLifecycleGroup group, PhysicalTimingRoute resident,
        ConfigurationGeneration generation, Dictionary<EngineRuntime, EngineRuntime.DispatchObservation> observations, out GroupWorkItem work)
    {
        work = default;
        PhysicalTimingRoute? placement = null;
        var relevant = false;
        var independentRoute = false;
        foreach (var (engine, model) in ReadModelRoutes(generation, request))
        {
            if (!engine.CanServeModel(model) || !AllowsOwnedRoute(request.Ticket, engine, model) ||
                !OwnedPreparedFor(request.Ticket, engine, model)) continue;
            if (!ReferenceEquals(LocalGroup(engine.Name), group))
            {
                // A possible alternate placement makes this cohort ambiguous. Probing an
                // independent resource can arm its own wake or acquire its admission gate.
                independentRoute = true;
                continue;
            }
            if (UsesExactAdmission(engine) || !GroupTuningAllows(request, engine)) return GroupWorkEligibility.Ambiguous;
            var observed = engine.ReadDispatchObservation();
            var fit = ReadRouteFit(request, engine, observed, model);
            if (PrefixAwareScheduler.DescribeTarget(request, fit, generation.Settings) is not { } target ||
                target.SwitchRequired && !HasLifecycleRoute(engine, model)) continue;
            var probe = ProbeRoute(request, engine, target, observed, generation, model);
            if (probe.Blocker is not null && !probe.Drain) continue;
            // A ranked challenger must reach the exact residency check to start the contest.
            // Peer deferral checks the current hold separately.
            relevant = true;
            if (placement is not null || !IsToolContinuationRoute(engine) ||
                request.Ticket.OwnedPolicy is not null || request.Request.Tuning is not null ||
                request.LogicalIntent is { Candidates.Length: > 1 } || request.AutomaticFit is not null ||
                request.Request.Options?.NumericContextMinimum is not null) return GroupWorkEligibility.Ambiguous;

            if (!target.SwitchRequired && resident.Engine == engine.Name && resident.Model == model)
                placement = resident;
            else
            {
                // A same-model tier change and a duplicated model placement retain ordinary ordering.
                if (model == resident.Model) return GroupWorkEligibility.Ambiguous;
                var profile = probe.Profile ?? engine.GetProfile(model, engine.DefaultServingTier(model));
                if (profile is null) return GroupWorkEligibility.Ambiguous;
                var slots = Math.Min(profile.MaxSlots, generation.Settings.Scheduler.MaxInflightPerEngine);
                if (engine.DesiredConcurrency(model) is { } desired)
                    slots = Math.Min(slots, desired);
                if (slots <= 0) return GroupWorkEligibility.Ambiguous;
                placement = new(group.Name, engine.Name, model, profile.Name, profile.MaxContext, profile.MaxSlots, slots);
            }
            observations.TryAdd(engine, observed);
        }
        if (!relevant) return GroupWorkEligibility.Outside;
        if (placement is not { } route || independentRoute) return GroupWorkEligibility.Ambiguous;
        var prompt = EstimateContextTokens(request.PromptChars, generation.Settings.Scheduler.CharsPerTokenEstimate);
        if (prompt <= 0 || prompt > route.ContextWindow) return GroupWorkEligibility.Ambiguous;
        work = new(route, request.Ticket.IsStreamingRequest ? UsefulWorkMode.Streaming : UsefulWorkMode.Buffered, prompt);
        return GroupWorkEligibility.Fixed;
    }

    private RouteProbe ApplyGroupOrdering(Selection selection, EngineRuntime engine, RouteProbe baseline,
        GroupComparisonRound? comparisons, out GroupOrder? order)
    {
        order = null;
        if (baseline.Group is not { } group || (baseline.Blocker is not null && !baseline.Drain) ||
            comparisons?.Orders.GetValueOrDefault(group) is not { } proposed || !GroupOrderIsCurrent(proposed) ||
            !proposed.Cohort.TryGetValue(selection.Request, out var item) || item.Route.Engine != engine.Name ||
            item.Route.Model != selection.Model || selection.Request.PriorityNode.Priority != proposed.Priority ||
            IsFairnessOverdue(selection.Request, engine, selection.Model)) return baseline;
        if (proposed.Prefers(item.Route))
        {
            if (GroupWinnerCanProgress(proposed, selection.Request, item.Route, engine,
                engine.ReadDispatchObservation(), completingBatch: proposed.BatchOwner is not null))
                order = proposed;
            return baseline;
        }
        if (!proposed.Generation.Engines.TryGetValue(proposed.First.Engine, out var winner)) return baseline;
        var observed = winner.ReadDispatchObservation();
        foreach (var (candidate, pending) in proposed.Cohort)
            if (proposed.Prefers(pending.Route) && GroupWinnerCanProgress(proposed, candidate, pending.Route, winner, observed,
                completingBatch: proposed.BatchOwner is not null, deferringPeer: true))
                return new(baseline.Profile, group, new("group_scheduling_batch", group.Name));
        return baseline;
    }

    private bool GroupTuningAllows(QueuedRequest request, EngineRuntime engine)
    {
        if (_admission is not { } admission) return request.Request.Tuning is null;
        // Exact admission normally takes its gate before the router gate. In a comparison
        // already holding the router gate, leave the decision to baseline if that gate is busy.
        if (!Monitor.TryEnter(admission.Gate)) return false;
        try { return admission.ReadTuningAdvice(engine.Name, request.Request.Tuning).Allowed; }
        finally { Monitor.Exit(admission.Gate); }
    }

    private bool GroupWinnerCanProgress(GroupOrder order, QueuedRequest request, PhysicalTimingRoute route,
        EngineRuntime engine, EngineRuntime.DispatchObservation observed, bool completingBatch, bool deferringPeer = false)
    {
        if (request.PriorityNode.Priority != order.Priority || !IsPendingAndThreadAdmissible(request) || IsFairnessOverdue(request, engine, route.Model) ||
            !_queues.TryGetValue(request.Ticket.Model, out var queue) || !queue.Contains(request) ||
            !AllowsOwnedRoute(request.Ticket, engine, route.Model) || !OwnedPreparedFor(request.Ticket, engine, route.Model) ||
            !GroupTuningAllows(request, engine)) return false;
        var generation = order.Generation;
        var fit = ReadRouteFit(request, engine, observed, route.Model);
        if (PrefixAwareScheduler.DescribeTarget(request, fit, generation.Settings) is not { } target) return false;
        var probe = ProbeRoute(request, engine, target, observed, generation, route.Model);
        if (!ReferenceEquals(probe.Group, order.Group)) return false;
        if (!target.SwitchRequired)
            return order.Group.IsResident(route.Engine, route.Model) &&
                (probe.Blocker is null || completingBatch && probe.Blocker is { Reason: "engine_concurrency_limit" });
        if (completingBatch || !HasLifecycleRoute(engine, route.Model) ||
            deferringPeer && IsResidencyReplacementBlocked(probe, request)) return false;
        var profile = probe.Profile ?? engine.GetProfile(route.Model, engine.DefaultServingTier(route.Model));
        return profile?.Name == route.Profile && (probe.Blocker is null || probe.Drain);
    }
}
