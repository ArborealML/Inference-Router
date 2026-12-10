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
    private static readonly TimeSpan s_toolDemandRetry = TimeSpan.FromMilliseconds(10);
    internal Action<TimeSpan>? ToolIdleMeasuredForTests;
    internal Func<double>? ToolRollForTests;

    internal sealed class ToolContinuationAttempt(ConfigurationGeneration generation, long lineage, bool serial, PiToolRun? run)
    {
        internal readonly ConfigurationGeneration Generation = generation;
        internal readonly long Lineage = lineage;
        internal readonly bool Serial = serial;
        internal readonly PiToolRun? Run = run;
        internal EngineCapability? Resident;
        internal bool PhysicalReleased;
        internal bool CapacityReleased;
        internal bool SuccessfullySettled;
        internal bool ReportedToolFinish;
        internal long? SettledAt;
        internal ToolContinuationTranscript.Candidate? Evidence;
    }

    private sealed class ToolContinuationDomain
    {
        internal readonly Dictionary<RouterThread, ToolContinuationOffer> Offers = [];
        internal long ProtectedThrough;
    }

    private sealed class ToolContinuationOffer(object domain, EngineRuntime engine, EngineCapability resident,
        QueuedRequest parent, ToolContinuationAttempt attempt, string model, TimeSpan interval,
        ToolContinuationTranscript.Candidate? evidence)
    {
        internal readonly object Domain = domain;
        internal readonly EngineRuntime Engine = engine;
        internal readonly EngineCapability Resident = resident;
        internal readonly RouterThread Thread = parent.Thread;
        internal readonly ThreadPriority? ParentPriority = parent.Request.Options?.Priority;
        internal readonly ConfigurationGeneration Generation = attempt.Generation;
        internal readonly long Lineage = attempt.Lineage;
        internal readonly PiToolRun? Run = attempt.Run;
        internal readonly string Model = model;
        internal readonly TimeSpan Interval = interval;
        internal readonly ToolContinuationTranscript.Candidate? Evidence = evidence;
        internal readonly long SettledAt = attempt.SettledAt!.Value;
        internal readonly long ChainOrigin = parent.ChainOrigin;
        internal readonly long AdmissionClaims = engine.AdmissionClaims;
        internal readonly long ParentPromptTokens = EstimateContextTokens(parent.PromptChars,
            attempt.Generation.Settings.Scheduler.CharsPerTokenEstimate);
        internal readonly UsefulWorkMode Mode = parent.Ticket.IsStreamingRequest ? UsefulWorkMode.Streaming : UsefulWorkMode.Buffered;
        internal bool Deferred;
        internal bool ReturnReady;
        internal long? ContendedSince;
        internal long? DemandUnobservedSince;
        internal QueuedRequest? BlockingReplacement;
        internal long CompletedRolls;
        internal TimeSpan NextRollTime = interval;
    }

    private static class ToolContinuationMetrics
    {
        private static readonly Meter s_meter = new("Arboreal.InferenceRouter.ToolContinuations");
        private static long s_piCancelled, s_piSettled, s_piSuperseded;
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
            s_meter.CreateObservableCounter("tool_continuation.pi_runs_cancelled", static () => Interlocked.Read(ref s_piCancelled));
            s_meter.CreateObservableCounter("tool_continuation.pi_runs_settled", static () => Interlocked.Read(ref s_piSettled));
            s_meter.CreateObservableCounter("tool_continuation.pi_runs_superseded", static () => Interlocked.Read(ref s_piSuperseded));
        }

        internal static void RecordPiRunEnd(PiToolRunEndReason reason)
        {
            switch (reason)
            {
                case PiToolRunEndReason.UserCancelled: Interlocked.Increment(ref s_piCancelled); break;
                case PiToolRunEndReason.Settled: Interlocked.Increment(ref s_piSettled); break;
                case PiToolRunEndReason.Superseded: Interlocked.Increment(ref s_piSuperseded); break;
            }
        }
    }

    private object ToolContinuationDomainFor(EngineRuntime engine) => (object?)LocalGroup(engine.Name) ?? engine;

    private static bool IsToolContinuationRoute(EngineRuntime engine) =>
        engine.Definition is { Endpoint.IsLoopback: true, Docker: { } docker } &&
        engine.HasNativeLifecycle && DockerLifecycleProvider.TryParseUnixSocket(docker.Socket, out _);

    private static bool CanContinueTools(QueuedRequest request) =>
        !request.Ticket.IsStateless && request.Ticket.OwnedPolicy is null && request.Request.Tuning is null;

    private void TrackToolContinuationDispatch(QueuedRequest candidate, EngineRuntime engine, ConfigurationGeneration generation)
    {
        if (candidate.Ticket.IsStateless || candidate.Ticket.OwnedPolicy is not null) return;
        var thread = candidate.Thread;
        var run = candidate.PiToolRun;
        if (candidate.PiToolRunRequested)
        {
            if (run is null || run.Sequence < thread.LatestPiToolRun || !IsPiToolRunCurrent(run, _clock.GetTimestamp())) return;
            thread.LatestPiToolRun = run.Sequence;
        }
        // Real overlapping admissions invalidate transcript lineage even across routes and client modes.
        // A stale tagged request runs ordinarily without disturbing a successor's lineage.
        long lineage = ++thread.ToolContinuationLineage;
        CensorToolReturnOnNewLineage(thread);
        if (!CanContinueTools(candidate) || _scheduler is not PrefixAwareScheduler || UsesExactAdmission(engine) || !IsToolContinuationRoute(engine) ||
            _physicalTiming is null && generation.Settings.Engines[engine.Name].ToolContinuationGraceMs <= 0) return;

        bool serial = thread.Inflight == 0 && thread.ToolContinuationUses == 0;
        thread.ToolContinuationUses++;
        candidate.ToolContinuationAttempt = new(generation, lineage, serial, run);
    }

    private void StartToolContinuationForward(QueuedRequest candidate, EngineRuntime engine, string suffix)
    {
        BindResidencyForward(candidate, engine, suffix);
        if (candidate.ToolContinuationAttempt is not { Serial: true } attempt || suffix != "chat/completions") return;
        attempt.Resident = engine.Capability;
    }

    private static void StageToolContinuation(QueuedRequest request, ToolContinuationTranscript.Output? output,
        bool reportedToolFinish = false)
    {
        if (request.ToolContinuationAttempt is not { } attempt) return;
        attempt.ReportedToolFinish = reportedToolFinish;
        if (output is { } finished && ToolContinuationTranscript.ParentPrefix(request.Request.Body) is { } prefix)
            attempt.Evidence = new(prefix, finished);
    }

    private void SettleToolContinuationEvidence(QueuedRequest request)
    {
        if (request.ToolContinuationAttempt is not { } attempt ||
            attempt.Evidence is null && (attempt.Run is null || !attempt.ReportedToolFinish) ||
            _shutdownToken.IsCancellationRequested) return;
        var ticket = request.Ticket;
        if (ticket.HttpDelivery is { } delivery)
        {
            if (!delivery.Outcome.IsCompletedSuccessfully || delivery.Outcome.Result.Code is not null) return;
        }
        else if (request.CallerToken.IsCancellationRequested || ticket.ExecCts?.IsCancellationRequested == true) return;

        // Successful settlement precedes the caller wake. The subsequent tool request can
        // arrive on a different connection after the original caller has closed its own.
        attempt.SettledAt = _clock.GetTimestamp();
        attempt.SuccessfullySettled = true;
        RegisterToolReturnSample(request, attempt);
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
                    !IsCurrentToolLineage(request.Thread, attempt.Run, attempt.Lineage, released) ||
                    !ReferenceEquals(attempt.Generation, CurrentGeneration) ||
                    attempt.Resident is not { Healthy: true, SwitchingToward: null } resident ||
                    !IsSameToolResident(resident, engine.Capability) ||
                    attempt.Generation.Settings.Engines[engine.Name].ToolContinuationGraceMs <= 0) return;

                var group = LocalGroup(engine.Name);
                var model = request.Ticket.DispatchModel;
                if (!engine.CanServeModel(model, resident) ||
                    group is not null && !group.IsResident(engine.Name, model)) return;
                var swap = group?.ReadModelDrain().Swap;
                if (group?.ReadDrainInterest().Owner is not null &&
                    (swap is null || request.ChainOrigin >= swap.EnqueuedSeq ||
                        ReferenceEquals(swap.Thread, request.Thread))) return;

                object key = ToolContinuationDomainFor(engine);
                var domains = _toolContinuationDomains ??= [];
                if (!domains.TryGetValue(key, out var domain)) domains.Add(key, domain = new());
                if (domain.Offers.GetValueOrDefault(request.Thread) is { } active)
                    CheckToolOffer(active, domain, released);
                if (domain.Offers.ContainsKey(request.Thread) ||
                    swap is null && HasProtectedToolContender(key, domain.ProtectedThrough, attempt.Generation))
                {
                    Interlocked.Increment(ref ToolContinuationMetrics.FairnessYields);
                    return;
                }
                domain.ProtectedThrough = 0;
                var interval = TimeSpan.FromMilliseconds(attempt.Generation.Settings.Engines[engine.Name].ToolContinuationGraceMs);
                domain.Offers.Add(request.Thread, new(key, engine, resident, request, attempt, model, interval, attempt.Evidence)
                {
                    Deferred = swap is not null,
                });
                if (group is not null) ReleaseResidencyForToolOffer(group, request.Thread, request.Ticket);
                ToolContinuationChanged();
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

    private ToolContinuationOffer? ReadToolOffer(EngineRuntime engine, RouterThread thread)
    {
        if (_toolContinuationDomains?.GetValueOrDefault(ToolContinuationDomainFor(engine)) is not { } domain ||
            domain.Offers.GetValueOrDefault(thread) is not { } offer) return null;
        return IsCurrentToolOffer(offer, _clock.GetTimestamp()) ? offer : null;
    }

    private bool HasToolOffer(EngineRuntime engine) =>
        _toolContinuationDomains?.GetValueOrDefault(ToolContinuationDomainFor(engine)) is { Offers.Count: > 0 };

    private static bool IsSameToolResident(EngineCapability previous, EngineCapability current) =>
        current is { Healthy: true, SwitchingToward: null } &&
        (ReferenceEquals(previous, current) ||
            previous.NativeWatch is { Health: NativeLaunchHealth.Eligible, Baseline: not null } before &&
            current.NativeWatch is { Health: NativeLaunchHealth.Eligible, Baseline: not null } after &&
            before == after);

    private bool IsCurrentToolOffer(ToolContinuationOffer offer, long now) =>
        ReferenceEquals(CurrentGeneration, offer.Generation) &&
        IsCurrentToolLineage(offer.Thread, offer.Run, offer.Lineage, now) && IsSameToolResident(offer.Resident, offer.Engine.Capability) &&
        (offer.Domain is not LocalLifecycleGroup group || group.IsResident(offer.Engine.Name, offer.Model) &&
            (group.ReadDrainInterest().Owner is null || group.ReadModelDrain().Swap is { } swap &&
                offer.ChainOrigin < swap.EnqueuedSeq && !ReferenceEquals(offer.Thread, swap.Thread)));

    private bool CheckToolOffer(ToolContinuationOffer offer, ToolContinuationDomain domain, long now)
    {
        if (IsCurrentToolOffer(offer, now)) return true;
        EndToolOffer(domain, offer, now);
        return false;
    }

    private void EndToolOffer(ToolContinuationDomain domain, ToolContinuationOffer offer, long now,
        bool claimed = false, bool expired = false)
    {
        domain.Offers.Remove(offer.Thread);
        if (offer.Deferred && !claimed) domain.ProtectedThrough = _seq;
        if (claimed) Interlocked.Increment(ref ToolContinuationMetrics.Claims);
        if (expired) Interlocked.Increment(ref ToolContinuationMetrics.Expiries);
        StopToolIdleMeasurement(offer, now);
        ToolContinuationChanged();
    }

    private void RecordToolDeferral(ToolContinuationOffer offer)
    {
        offer.Deferred = true;
        if (offer.ContendedSince is null && offer.Engine.ReadDispatchObservation().HasCapacity)
        {
            var now = _clock.GetTimestamp();
            offer.ContendedSince = now;
            RearmToolContinuationTimer(now);
        }
    }

    private void StopToolIdleMeasurement(ToolContinuationOffer offer, long now)
    {
        if (offer.ContendedSince is not { } since) return;
        offer.ContendedSince = null;
        var elapsed = _clock.GetElapsedTime(since, now);
        if (elapsed <= TimeSpan.Zero) return;
        Interlocked.Add(ref ToolContinuationMetrics.IdleTicks, elapsed.Ticks);
        ToolIdleMeasuredForTests?.Invoke(elapsed);
    }

    private void ToolContinuationChanged()
    {
        Interlocked.Increment(ref _toolContinuationRevision);
        SignalDispatch();
    }

    private void MaintainToolContinuations(ConfigurationGeneration generation, QueueRound[]? round = null,
        GroupComparisonRound? comparisons = null)
    {
        if (_toolContinuationDomains is not { Count: > 0 } domains) return;
        var now = _clock.GetTimestamp();
        foreach (var (key, domain) in domains)
        {
            foreach (var offer in domain.Offers.Values)
                if (CheckToolOffer(offer, domain, now) && round is not null)
                    RollForToolContinuation(offer, domain, now, round, comparisons);
            if (domain.Offers.Count == 0 && !HasProtectedToolContender(key, domain.ProtectedThrough, generation))
                domains.Remove(key);
        }
        RearmToolContinuationTimer(_clock.GetTimestamp());
    }

    private void RearmToolContinuationTimer(long now)
    {
        var earliest = Timeout.InfiniteTimeSpan;
        if (_toolContinuationDomains is { } domains)
            foreach (var domain in domains.Values)
                foreach (var offer in domain.Offers.Values)
                {
                    TimeSpan remaining;
                    if (offer.DemandUnobservedSince is { } retry)
                    {
                        var interval = offer.Interval < s_toolDemandRetry ? offer.Interval : s_toolDemandRetry;
                        remaining = interval - _clock.GetElapsedTime(retry, now);
                    }
                    else if (offer.ContendedSince is not null)
                    {
                        remaining = offer.NextRollTime - _clock.GetElapsedTime(offer.SettledAt, now);
                        // A pending exact return or its eligibility change wakes dispatch.
                        if (remaining <= TimeSpan.Zero && offer.ReturnReady) continue;
                    }
                    else continue;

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
        _activeMeasuredBatches?.Clear();
        _lastQueuedGroupDiagnostic?.Clear();
        _piToolRuns?.Clear();
    }

    private static bool MatchesToolOffer(ToolContinuationOffer offer, QueuedRequest candidate, EngineRuntime engine,
        string model, bool requiresSwitch)
    {
        if (requiresSwitch || !ReferenceEquals(offer.Engine, engine) || offer.Model != model ||
            !ReferenceEquals(offer.Thread, candidate.Thread) || !CanContinueTools(candidate) ||
            candidate.PiToolRunRequested && candidate.PiToolRun is null || !ReferenceEquals(offer.Run, candidate.PiToolRun)) return false;
        // Pi ends the bound run at a final reply and opens a new one for a fresh prompt.
        // Context projections and reasoning placement can change within that same run.
        if (offer.Run is not null) return true;
        if (!candidate.ToolContinuationParsed)
        {
            candidate.ToolContinuationInput = ToolContinuationTranscript.Continuation(candidate.Request.Body);
            candidate.ToolContinuationParsed = true;
        }
        return candidate.ToolContinuationInput == offer.Evidence;
    }

    private string DescribeToolDrainRejection(QueuedRequest candidate, EngineRuntime engine, string model, bool switching)
    {
        if (switching) return "resident_profile_change";
        if (ReadToolOffer(engine, candidate.Thread) is not { } offer) return "no_current_hold";
        if (candidate.PiToolRunRequested && candidate.PiToolRun is null) return "unrecognized_run";
        if (offer.Run is not null && candidate.PiToolRun is null) return "missing_run";
        if (!ReferenceEquals(offer.Run, candidate.PiToolRun)) return "different_run";
        if (offer.Model != model || !ReferenceEquals(offer.Engine, engine)) return "different_resident";
        return offer.Run is null ? "transcript_mismatch" : "ineligible_continuation";
    }

    private static bool ConflictsWithToolOffer(ToolContinuationOffer offer, QueuedRequest candidate,
        EngineRuntime engine, string model) =>
        (!ReferenceEquals(offer.Engine, engine) || offer.Model != model) && !ReferenceEquals(offer.Thread, candidate.Thread);

    private bool IsToolReplacementHeld(RouteProbe probe, QueuedRequest candidate, EngineRuntime engine, string model)
    {
        if (!probe.Replacement || _toolContinuationDomains?.GetValueOrDefault(ToolContinuationDomainFor(engine)) is not { } domain)
            return false;

        var now = _clock.GetTimestamp();
        foreach (var offer in domain.Offers.Values)
            if (ConflictsWithToolOffer(offer, candidate, engine, model) && IsCurrentToolOffer(offer, now)) return true;
        return false;
    }

    private enum ToolDemand { None, Contender, MatchingReturn }

    private ToolDemand ReadToolDemand(QueuedRequest request, ToolContinuationOffer offer)
    {
        if (!IsPendingAndThreadAdmissible(request)) return ToolDemand.None;
        if (offer.Domain is LocalLifecycleGroup group && group.ReadModelDrain().Swap is { } swap &&
            ReferenceEquals(request, swap)) return ToolDemand.Contender;
        var generation = offer.Generation;
        var demand = ToolDemand.None;
        foreach (var (engine, model) in ReadModelRoutes(generation, request))
        {
            if (!ReferenceEquals(offer.Domain, ToolContinuationDomainFor(engine)) || !AllowsOwnedRoute(request.Ticket, engine, model) ||
                !OwnedPreparedFor(request.Ticket, engine, model) || !ReadTuningAdvice(request, engine).Allowed) continue;
            var observed = engine.ReadDispatchObservation();
            var fit = ReadRouteFit(request, engine, observed, model);
            if (PrefixAwareScheduler.DescribeTarget(request, fit, generation.Settings) is not { } target ||
                target.SwitchRequired && !HasLifecycleRoute(engine, model)) continue;
            var probe = ProbeRoute(request, engine, target, observed, generation, model);
            if (probe.Blocker is not null && !probe.Drain) continue;
            if (MatchesToolOffer(offer, request, engine, model, target.SwitchRequired)) return ToolDemand.MatchingReturn;
            if ((target.SwitchRequired || probe.Drain) && ConflictsWithToolOffer(offer, request, engine, model))
                demand = ToolDemand.Contender;
        }
        return demand;
    }

    // One priority class is one weight unit, as are 30 seconds in the queue.
    private static double ToolWeight(ThreadPriority priority, TimeSpan age) =>
        1 + priority.Class + priority.Sub / 256d + age.TotalSeconds / 30;

    internal static double ToolKeepProbability(long completedRolls, double toolWeight, double contenderWeight)
    {
        var weightedShare = toolWeight / (toolWeight + contenderWeight);
        return 0.8 + (weightedShare - 0.8) * Math.Min(1, completedRolls / 4d);
    }

    private void RollForToolContinuation(ToolContinuationOffer offer, ToolContinuationDomain domain, long now, QueueRound[] round,
        GroupComparisonRound? comparisons)
    {
        if (round.Length == 0 || !offer.Engine.ReadDispatchObservation().HasCapacity)
        {
            offer.DemandUnobservedSince = null;
            offer.ReturnReady = false;
            offer.BlockingReplacement = null;
            StopToolIdleMeasurement(offer, now);
            return;
        }

        // The router gate is already held. Exact admission can take its gate first
        // and then need this one. A busy admission gate leaves demand unknown.
        var admissionGate = _admission?.Gate;
        if (admissionGate is not null && !Monitor.TryEnter(admissionGate))
        {
            offer.DemandUnobservedSince = now;
            return;
        }
        offer.DemandUnobservedSince = null;

        double contenderWeight = 0;
        bool returnReady = false;
        QueuedRequest? replacement = null;
        try
        {
            foreach (var queue in round)
                foreach (var request in queue.Snapshot.Requests)
                {
                    var demand = ReadToolDemand(request, offer);
                    if (demand == ToolDemand.None) continue;
                    if (demand == ToolDemand.MatchingReturn) returnReady = true;
                    else
                    {
                        contenderWeight = Math.Max(contenderWeight,
                            ToolWeight(request.PriorityNode.Priority, _clock.GetElapsedTime(request.EnqueuedAtTimestamp, now)));
                        if (replacement is null || request.EnqueuedSeq < replacement.EnqueuedSeq)
                            replacement = request;
                    }
                }
        }
        finally
        {
            if (admissionGate is not null) Monitor.Exit(admissionGate);
        }

        offer.ReturnReady = returnReady;
        offer.BlockingReplacement = replacement;
        if (contenderWeight == 0)
        {
            StopToolIdleMeasurement(offer, now);
            return;
        }

        offer.Deferred = true;
        offer.ContendedSince ??= now;
        var elapsed = _clock.GetElapsedTime(offer.SettledAt, now);
        // A verified return can claim immediately. Until it takes, peers are still waiting for the lane.
        if (returnReady || elapsed < offer.NextRollTime) return;
        // A late wake observes one decision with current contenders. It cannot reconstruct intervening ticks.
        offer.NextRollTime = elapsed + offer.Interval;
        var toolWeight = ToolWeight(offer.ParentPriority ?? offer.Thread.Priority, TimeSpan.Zero);
        var completedRolls = offer.CompletedRolls++;
        var keep = ToolKeepProbability(completedRolls, toolWeight, contenderWeight);
        var measuredKeep = keep;
        var group = offer.Domain as LocalLifecycleGroup;
        GroupSchedulingObservation? advice = null;
        if (completedRolls > 0 && group is not null && comparisons is not null)
        {
            comparisons.ToolGroups.Add(group);
            advice = CompareGroup(offer.Generation, round, comparisons, group, offer);
            if (advice is { Estimates.Length: > 1 })
            {
                var incumbent = advice.Estimates[0];
                var challenger = advice.Estimates[MeasuredGroupScheduling.BestIndex(advice, start: 1)];
                var gap = challenger.LastSeconds - incumbent.LastSeconds;
                var scale = Math.Max(challenger.LastSeconds, incumbent.LastSeconds);
                if (Math.Abs(gap) <= 0.000001)
                {
                    gap = challenger.MeanSeconds - incumbent.MeanSeconds;
                    scale = Math.Max(challenger.MeanSeconds, incumbent.MeanSeconds);
                }
                if (scale > 0) measuredKeep = Math.Clamp(keep + Math.Clamp(gap / scale, -0.25, 0.25), 0, 1);
            }
        }
        var draw = ToolRollForTests?.Invoke() ?? Random.Shared.NextDouble();
        if (advice is not null)
        {
            var diagnostic = comparisons!.Diagnostics[^1];
            comparisons.Diagnostics[^1] = diagnostic with
            {
                GroupScheduling = diagnostic.GroupScheduling! with
                {
                    BaselineKeepProbability = keep,
                    MeasuredKeepProbability = measuredKeep,
                    BaselineWouldKeep = draw < keep,
                    MeasuredWouldKeep = draw < measuredKeep,
                },
            };
        }
        if (draw >= (comparisons?.Mode == GroupSchedulingMode.Measured ? measuredKeep : keep))
        {
            if (group is not null && comparisons?.Orders.GetValueOrDefault(group) is { } order &&
                (order.First.Engine == offer.Engine.Name && order.First.Model == offer.Model))
                comparisons.Orders.Remove(group);
            EndToolOffer(domain, offer, now, expired: true);
        }
        else if (group is not null)
            comparisons?.Orders.Remove(group);
    }

    // A tool offer can hold a route that would displace the resident engine or model.
    private RouteProbe ApplyToolContinuation(QueuedRequest candidate, EngineRuntime engine, string model, bool switchRequired,
        ConfigurationGeneration generation, RouteProbe baseline,
        out ToolContinuationOffer? preferred, out ToolContinuationOffer? superseded)
    {
        preferred = null;
        superseded = null;
        if (!ReferenceEquals(generation, CurrentGeneration) ||
            (!baseline.Drain && baseline.Blocker is not null) ||
            _toolContinuationDomains?.GetValueOrDefault(ToolContinuationDomainFor(engine)) is not { } domain ||
            (baseline.StartModelDrain && !(baseline.IdleDrain && HasRankableIdleResident(baseline.Group, generation))))
            return baseline;
        if (ReadToolOffer(engine, candidate.Thread) is { } own)
        {
            if (MatchesToolOffer(own, candidate, engine, model, switchRequired))
                preferred = own;
            else
                superseded = own;
        }
        var now = _clock.GetTimestamp();
        if (!switchRequired && !baseline.Drain)
        {
            // Ranking postpones acceptance of an idle drain. Keep its warm cutoff while the
            // existing offer holds that replacement, without changing the observed comparison cohort.
            if (preferred is null && baseline.Group is { } idleGroup && HasRankableIdleResident(idleGroup, generation))
                foreach (var offer in domain.Offers.Values)
                    if (IsCurrentToolOffer(offer, now) && offer.BlockingReplacement is { } replacement &&
                        replacement.Ticket.State == TicketState.Queued && IsPendingAndThreadAdmissible(replacement) &&
                        candidate.EnqueuedSeq >= replacement.EnqueuedSeq &&
                        !IsResidentContinuation(idleGroup, candidate, engine, model, replacement.EnqueuedSeq))
                        return new(baseline.Profile, idleGroup, new("lifecycle_group_reserved", idleGroup.Name));
            return baseline;
        }
        foreach (var offer in domain.Offers.Values)
        {
            if (!CheckToolOffer(offer, domain, now) || !ConflictsWithToolOffer(offer, candidate, engine, model)) continue;
            RecordToolDeferral(offer);
            return new(baseline.Profile, baseline.Group, new("tool_continuation_grace", offer.Engine.Name));
        }
        return baseline;
    }

    private static bool HasRankableIdleResident(LocalLifecycleGroup? group, ConfigurationGeneration generation) =>
        group is not null && group.TryReadIdleResident(out var resident, out _) &&
        generation.Engines.GetValueOrDefault(resident.Engine)?.Capability.SwitchProof?.NativeLaunch is not null;
}
