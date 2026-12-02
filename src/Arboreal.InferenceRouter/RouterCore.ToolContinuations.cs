using System.Diagnostics.Metrics;
using Arboreal.InferenceRouter.Lifecycle;

namespace Arboreal.InferenceRouter;

public sealed partial class RouterCore
{
    // State is serialized by the router gate, including the lease release and final take.
    // A standalone managed engine is its own contention domain.
    private Dictionary<object, ToolContinuationDomain>? _toolContinuationDomains;
    private ITimer? _toolContinuationTimer;
    private long _toolContinuationRevision;
    internal Action<TimeSpan>? ToolIdleMeasuredForTests;

    internal sealed class ToolContinuationAttempt(ConfigurationGeneration generation, long lineage, bool serial, TimeSpan service)
    {
        internal readonly ConfigurationGeneration Generation = generation;
        internal readonly long Lineage = lineage;
        internal readonly bool Serial = serial;
        internal readonly TimeSpan PriorService = service;
        internal long Started;
        internal EngineCapability? Resident;
        internal bool PhysicalReleased;
        internal bool CapacityReleased;
        internal bool SuccessfullySettled;
        internal ToolContinuationTranscript.Candidate? Evidence;
    }

    private sealed class ToolContinuationDomain
    {
        internal ToolContinuationOffer? Offer;
        internal long ProtectedThrough;
    }

    private sealed class ToolContinuationOffer(object domain, EngineRuntime engine, EngineCapability resident,
        QueuedRequest parent, ToolContinuationAttempt attempt, string model, TimeSpan service, long released, TimeSpan grace,
        ToolContinuationTranscript.Candidate evidence)
    {
        internal readonly object Domain = domain;
        internal readonly EngineRuntime Engine = engine;
        internal readonly EngineCapability Resident = resident;
        internal readonly RouterThread Thread = parent.Thread;
        internal readonly ThreadPriority? ParentPriority = parent.Request.Options?.Priority;
        internal readonly ConfigurationGeneration Generation = attempt.Generation;
        internal readonly long Lineage = attempt.Lineage;
        internal readonly string Model = model;
        internal readonly long Released = released;
        internal readonly TimeSpan Grace = grace;
        internal readonly TimeSpan Service = service;
        internal readonly ToolContinuationTranscript.Candidate Evidence = evidence;
        internal bool Deferred;
        internal long? IdleSince;
        internal QueuedRequest? Child;
    }

    private static class ToolContinuationMetrics
    {
        private static readonly Meter s_meter = new("Arboreal.InferenceRouter.ToolContinuations");
        internal static long Claims;
        internal static long Expiries;
        internal static long FairnessYields;
        internal static long IdleTicks;

        static ToolContinuationMetrics()
        {
            s_meter.CreateObservableCounter("tool_continuation.claims", static () => Interlocked.Read(ref Claims));
            s_meter.CreateObservableCounter("tool_continuation.expiries", static () => Interlocked.Read(ref Expiries));
            s_meter.CreateObservableCounter("tool_continuation.fairness_yields", static () => Interlocked.Read(ref FairnessYields));
            s_meter.CreateObservableCounter("tool_continuation.idle_slot_time",
                static () => Interlocked.Read(ref IdleTicks) / (double)TimeSpan.TicksPerSecond, "s");
        }
    }

    private object ToolContinuationDomainFor(EngineRuntime engine) => (object?)LocalGroup(engine.Name) ?? engine;

    private static bool IsToolContinuationRoute(EngineRuntime engine) =>
        engine.Definition is { Endpoint.IsLoopback: true, Docker: { } docker } &&
        engine.HasNativeLifecycle && DockerLifecycleProvider.TryParseUnixSocket(docker.Socket, out _);

    private static bool CanContinueTools(QueuedRequest request) =>
        !request.Ticket.IsStateless && request.Ticket.OwnedPolicy is null && request.Request.Tuning is null;

    private void TrackToolContinuationDispatch(QueuedRequest candidate, EngineRuntime engine, ConfigurationGeneration generation,
        ToolContinuationOffer? claimed)
    {
        if (candidate.Ticket.IsStateless || candidate.Ticket.OwnedPolicy is not null) return;
        var thread = candidate.Thread;
        // All admissions advance the named thread's lineage, including dispatch to another route.
        long lineage = ++thread.ToolContinuationLineage;
        if (!CanContinueTools(candidate) || _scheduler is not PrefixAwareScheduler || UsesExactAdmission(engine) || !IsToolContinuationRoute(engine) ||
            generation.Settings.Engines[engine.Name].ToolContinuationGraceMs <= 0) return;

        bool serial = thread.Inflight == 0 && thread.ToolContinuationUses == 0;
        thread.ToolContinuationUses++;
        candidate.ToolContinuationAttempt = new(generation, lineage, serial, claimed?.Service ?? TimeSpan.Zero);
    }

    private void StartToolContinuationForward(QueuedRequest candidate, EngineRuntime engine, string suffix)
    {
        if (candidate.ToolContinuationAttempt is not { Serial: true } attempt || suffix != "chat/completions") return;
        attempt.Started = _clock.GetTimestamp();
        attempt.Resident = engine.Capability;
    }

    private static void StageToolContinuation(QueuedRequest request, ToolContinuationTranscript.Output? output)
    {
        if (output is { } finished && request.ToolContinuationAttempt is { } attempt &&
            ToolContinuationTranscript.ParentPrefix(request.Request.Body) is { } prefix)
            attempt.Evidence = new(prefix, finished);
    }

    private void SettleToolContinuationEvidence(QueuedRequest request)
    {
        if (request.ToolContinuationAttempt is not { Evidence: not null } attempt || _shutdownToken.IsCancellationRequested) return;
        var ticket = request.Ticket;
        if (ticket.HttpDelivery is { } delivery)
        {
            if (!delivery.Outcome.IsCompletedSuccessfully || delivery.Outcome.Result.Code is not null) return;
        }
        else if (request.CallerToken.IsCancellationRequested || ticket.ExecCts?.IsCancellationRequested == true) return;

        // Successful settlement precedes the caller wake. The subsequent tool request can
        // arrive on a different connection after the original caller has closed its own.
        attempt.SuccessfullySettled = true;
    }

    private void ReleaseToolContinuationPhysical(QueuedRequest request, EngineRuntime engine)
    {
        if (request.ToolContinuationAttempt is not { } attempt)
        {
            request.LocalLease?.Release();
            return;
        }

        lock (_gate)
        {
            if (attempt.PhysicalReleased) return;
            attempt.PhysicalReleased = true;
            request.Thread.ToolContinuationUses--;
            try
            {
                var released = _clock.GetTimestamp();
                if (attempt.CapacityReleased || _closing || _shutdownToken.IsCancellationRequested ||
                    request.Ticket.State != TicketState.Completed || !attempt.SuccessfullySettled ||
                    request.Thread.ToolContinuationLineage != attempt.Lineage ||
                    !ReferenceEquals(attempt.Generation, CurrentGeneration) || attempt.Evidence is not { } evidence ||
                    attempt.Resident is not { Healthy: true, SwitchingToward: null } resident ||
                    !ReferenceEquals(resident, engine.Capability)) return;

                var group = LocalGroup(engine.Name);
                var model = request.Ticket.DispatchModel;
                if (!engine.CanServeModel(model, resident) || group is not null &&
                    (!group.IsResident(engine.Name, model) || group.ReadDrainInterest().Owner is not null)) return;

                var definition = attempt.Generation.Settings.Engines[engine.Name];
                var service = attempt.PriorService + _clock.GetElapsedTime(attempt.Started, released);
                if (service >= TimeSpan.FromMilliseconds(definition.ToolContinuationServiceBudgetMs)) return;

                object key = ToolContinuationDomainFor(engine);
                var domains = _toolContinuationDomains ??= [];
                if (!domains.TryGetValue(key, out var domain)) domains.Add(key, domain = new());
                if (domain.Offer is { } active) CheckToolOffer(active, domain, released);
                if (domain.Offer is not null || HasProtectedToolContender(key, domain.ProtectedThrough, attempt.Generation))
                {
                    Interlocked.Increment(ref ToolContinuationMetrics.FairnessYields);
                    return;
                }
                domain.ProtectedThrough = 0;
                domain.Offer = new(key, engine, resident, request, attempt, model, service, released,
                    TimeSpan.FromMilliseconds(definition.ToolContinuationGraceMs), evidence);
                ToolContinuationChanged();
                RearmToolContinuationTimer(released);
            }
            finally
            {
                request.LocalLease?.Release();
            }
        }
    }

    // Called while making ordinary engine capacity visible under the admission gate.
    private static void MarkToolContinuationCapacityReleased(QueuedRequest request)
    {
        if (request.ToolContinuationAttempt is { } attempt) attempt.CapacityReleased = true;
    }

    private bool HasProtectedToolContender(object domain, long cutoff, ConfigurationGeneration generation)
    {
        if (cutoff == 0) return false;
        foreach (var queue in _queues.Values)
            if (queue.HasCompetitor(request => request.EnqueuedSeq <= cutoff && !request.Ticket.IsTerminal &&
                ReadQueueEnd(request) is null && HasContinuationDomainRoute(request, domain, generation)))
                return true;
        return false;
    }

    internal bool HasContinuationDomainRoute(QueuedRequest request, object domain, ConfigurationGeneration generation)
    {
        foreach (var (engine, model) in ReadModelRoutes(generation, request))
        {
            if (!ReferenceEquals(domain, ToolContinuationDomainFor(engine)) || !AllowsOwnedRoute(request.Ticket, engine, model) ||
                !engine.DeclaresModel(model) && !engine.CanServeModel(model)) continue;
            // These checks use configured support. Current health, thread capacity, a full
            // resident, preparation progress and drain ownership are all temporary.
            if (request.Request.Options?.Profile is { } profile &&
                (engine.GetProfile(model, profile) is not { } tier || tier.MaxContext < request.RequiredContextTokens ||
                    !SupportsNamedEngineProfile(engine, model, tier))) continue;
            if ((request.AutomaticFit is not null || request.Request.Options?.NumericContextMinimum is not null) &&
                !SupportsNumericCandidate(engine, model, request.Ticket.OwnedPolicy, request.AutomaticFit is not null)) continue;
            if (request.ExplicitContextMinimum > 0 && !engine.MayHaveHostedWindow(model, engine.Capability) &&
                engine.ProfilesForModel(model) is { Count: > 0 } ladder &&
                ladder.All(tier => tier.MaxContext < request.ExplicitContextMinimum)) continue;
            return true;
        }
        return false;
    }

    private ToolContinuationOffer? ReadToolOffer(EngineRuntime engine)
    {
        if (_toolContinuationDomains?.GetValueOrDefault(ToolContinuationDomainFor(engine)) is not { Offer: { } offer } domain)
            return null;
        return CheckToolOffer(offer, domain, _clock.GetTimestamp()) ? offer : null;
    }

    private bool CheckToolOffer(ToolContinuationOffer offer, ToolContinuationDomain domain, long now)
    {
        var expired = _clock.GetElapsedTime(offer.Released, now) >= offer.Grace;
        if (!expired && ReferenceEquals(CurrentGeneration, offer.Generation) &&
            offer.Thread.ToolContinuationLineage == offer.Lineage && ReferenceEquals(offer.Resident, offer.Engine.Capability) &&
            (offer.Domain is not LocalLifecycleGroup group || group.ReadDrainInterest().Owner is null &&
                group.IsResident(offer.Engine.Name, offer.Model))) return true;
        EndToolOffer(domain, offer, now, expired: expired);
        return false;
    }

    private void EndToolOffer(ToolContinuationDomain domain, ToolContinuationOffer offer, long now,
        bool claimed = false, bool expired = false)
    {
        domain.Offer = null;
        if (offer.Deferred || claimed) domain.ProtectedThrough = _seq;
        if (claimed) Interlocked.Increment(ref ToolContinuationMetrics.Claims);
        if (expired) Interlocked.Increment(ref ToolContinuationMetrics.Expiries);
        StopToolIdleMeasurement(offer, now);
        ToolContinuationChanged();
    }

    private void RecordToolDeferral(ToolContinuationOffer offer)
    {
        offer.Deferred = true;
        if (offer.IdleSince is null && offer.Engine.ReadDispatchObservation().HasCapacity)
            offer.IdleSince = _clock.GetTimestamp();
    }

    private void StopToolIdleMeasurement(ToolContinuationOffer offer, long now)
    {
        if (offer.IdleSince is not { } idle) return;
        offer.IdleSince = null;
        var total = _clock.GetElapsedTime(offer.Released, now);
        var elapsed = (total < offer.Grace ? total : offer.Grace) - _clock.GetElapsedTime(offer.Released, idle);
        if (elapsed <= TimeSpan.Zero) return;
        Interlocked.Add(ref ToolContinuationMetrics.IdleTicks, elapsed.Ticks);
        ToolIdleMeasuredForTests?.Invoke(elapsed);
    }

    private void ToolContinuationChanged()
    {
        Interlocked.Increment(ref _toolContinuationRevision);
        SignalDispatch();
    }

    private void MaintainToolContinuations(ConfigurationGeneration generation)
    {
        if (_toolContinuationDomains is not { Count: > 0 } domains) return;
        var now = _clock.GetTimestamp();
        foreach (var (key, domain) in domains)
        {
            if (domain.Offer is { } offer && CheckToolOffer(offer, domain, now) && offer.IdleSince is not null &&
                (!offer.Engine.ReadDispatchObservation().HasCapacity || !_queues.Values.Any(queue =>
                    queue.HasCompetitor(request => CanUseToolContinuationDomain(request, key, generation,
                        includeDrain: true, withheld: offer)))))
                StopToolIdleMeasurement(offer, now);
            if (domain.Offer is null && !HasProtectedToolContender(key, domain.ProtectedThrough, generation))
                domains.Remove(key);
        }
        RearmToolContinuationTimer(_clock.GetTimestamp());
    }

    private void RearmToolContinuationTimer(long now)
    {
        var earliest = Timeout.InfiniteTimeSpan;
        if (_toolContinuationDomains is { } domains)
            foreach (var domain in domains.Values)
                if (domain.Offer is { } offer)
                {
                    var remaining = offer.Grace - _clock.GetElapsedTime(offer.Released, now);
                    if (remaining < TimeSpan.Zero) remaining = TimeSpan.Zero;
                    if (earliest == Timeout.InfiniteTimeSpan || remaining < earliest) earliest = remaining;
                }
        if (_toolContinuationTimer is { } timer) timer.Change(earliest, Timeout.InfiniteTimeSpan);
        else if (earliest != Timeout.InfiniteTimeSpan)
            _toolContinuationTimer ??= _clock.CreateTimer(static state => ((RouterCore)state!).SignalDispatch(), this,
                earliest, Timeout.InfiniteTimeSpan);
    }

    private void CloseToolContinuations()
    {
        _toolContinuationTimer?.Dispose();
        _toolContinuationTimer = null;
        _toolContinuationDomains?.Clear();
    }

    private static bool MatchesToolOffer(ToolContinuationOffer offer, QueuedRequest candidate, EngineRuntime engine,
        string model, bool requiresSwitch)
    {
        if (requiresSwitch || !ReferenceEquals(offer.Engine, engine) || offer.Model != model ||
            !ReferenceEquals(offer.Thread, candidate.Thread) || !CanContinueTools(candidate)) return false;
        if (!candidate.ToolContinuationParsed)
        {
            candidate.ToolContinuationInput = ToolContinuationTranscript.Continuation(candidate.Request.Body);
            candidate.ToolContinuationParsed = true;
        }
        return candidate.ToolContinuationInput == offer.Evidence;
    }

    private static bool IsLastToolContinuationLane(ToolContinuationOffer offer, EngineRuntime engine,
        EngineRuntime.DispatchObservation observation, bool conflicting) =>
        conflicting || !ReferenceEquals(offer.Engine, engine) || observation.SlotLimit - observation.Inflight <= 1;

    private static ThreadPriority ToolOfferPriority(ToolContinuationOffer offer) =>
        offer.Child?.PriorityNode.Priority ?? offer.ParentPriority ?? offer.Thread.Priority;

    private bool CanUseToolContinuationDomain(QueuedRequest request, object domain, ConfigurationGeneration generation,
        bool includeDrain, ToolContinuationOffer? withheld = null)
    {
        if (!IsPendingAndThreadAdmissible(request)) return false;
        foreach (var (engine, model) in ReadModelRoutes(generation, request))
        {
            if (!ReferenceEquals(domain, ToolContinuationDomainFor(engine)) || !AllowsOwnedRoute(request.Ticket, engine, model) ||
                !OwnedPreparedFor(request.Ticket, engine, model) || !ReadTuningAdvice(request, engine).Allowed) continue;
            var observed = engine.ReadDispatchObservation();
            var fit = ReadRouteFit(request, engine, observed, model);
            if (PrefixAwareScheduler.DescribeTarget(request, fit, generation.Settings) is not { } target ||
                target.SwitchRequired && !HasLifecycleRoute(engine, model)) continue;
            var probe = ProbeRoute(request, engine, target, observed, generation, model);
            if (probe.Blocker is not null && !(includeDrain && probe.Drain)) continue;
            if (withheld is null || request.PriorityNode.Priority <= ToolOfferPriority(withheld) &&
                IsLastToolContinuationLane(withheld, engine, observed, target.SwitchRequired || probe.Drain) &&
                !MatchesToolOffer(withheld, request, engine, model, target.SwitchRequired)) return true;
        }
        return false;
    }

    // Probe only live routes that baseline admission could take or accept as a drain. Unrelated
    // capacity, including the protected engine's extra warm slots, is available without a claim.
    private RouteProbe ApplyToolContinuation(QueuedRequest candidate, EngineRuntime engine, string model, bool switchRequired,
        EngineRuntime.DispatchObservation observation, ConfigurationGeneration generation, RouteProbe baseline,
        out ToolContinuationOffer? preferred, out ToolContinuationOffer? superseded)
    {
        preferred = null;
        superseded = null;
        if (!baseline.Drain && baseline.Blocker is not null || ReadToolOffer(engine) is not { } offer) return baseline;
        var lastLane = IsLastToolContinuationLane(offer, engine, observation, switchRequired || baseline.Drain);
        if (IsFairnessOverdue(candidate))
        {
            if (lastLane) superseded = offer;
            return baseline;
        }
        if (MatchesToolOffer(offer, candidate, engine, model, switchRequired))
        {
            var winner = candidate.PriorityNode.Priority;
            if (offer.Child is null || !IsPendingAndThreadAdmissible(offer.Child) || winner > offer.Child.PriorityNode.Priority)
            {
                if (offer.Child is null && winner != ToolOfferPriority(offer)) ToolContinuationChanged();
                offer.Child = candidate;
            }
            foreach (var queue in _queues.Values)
                if (queue.HasCompetitor(other => other.PriorityNode.Priority > winner &&
                    CanUseToolContinuationDomain(other, offer.Domain, generation, includeDrain: true)))
                    return new(baseline.Profile, baseline.Group, new("tool_continuation_grace", offer.Engine.Name));
            preferred = offer;
            return baseline;
        }
        if (!lastLane) return baseline;
        if (offer.Child is { } child && !IsPendingAndThreadAdmissible(child)) offer.Child = null;
        if (candidate.PriorityNode.Priority > ToolOfferPriority(offer))
        {
            superseded = offer;
            return baseline;
        }
        RecordToolDeferral(offer);
        return new(baseline.Profile, baseline.Group, new("tool_continuation_grace", offer.Engine.Name));
    }
}
