using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text.Json.Serialization;

namespace Arboreal.InferenceRouter;

/// <summary>Advisory evidence from one dispatcher pass. A ready observation grants no capacity.</summary>
public sealed record QueueDispatchObservation
{
    public required long ObservationId { get; init; }
    public required string Reason { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Scope { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? AcceptedDrainScope { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ToolContinuation { get; init; }
    public required IReadOnlyList<DispatchAlternative> Alternatives { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool AlternativesTruncated { get; init; }
}

public sealed record DispatchAlternative(string Engine, string State,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Reason,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Scope);

internal readonly record struct DispatchStamp(long First, long Second, long Third, long Fourth);

// Feed history stores the bounded report. Ticket status recomputes this fixed-size digest from
// local state, without retaining an engine roster or re-running scheduling or admission.
internal sealed class DispatchDigest : IDisposable
{
    private readonly IncrementalHash _hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);

    internal void Add(bool value) => Add(value ? 1L : 0L);

    internal void Add(long value)
    {
        Span<byte> bytes = stackalloc byte[sizeof(long)];
        BinaryPrimitives.WriteInt64LittleEndian(bytes, value);
        _hash.AppendData(bytes);
    }

    internal void Add(DispatchStamp stamp)
    {
        Add(stamp.First);
        Add(stamp.Second);
        Add(stamp.Third);
        Add(stamp.Fourth);
    }

    internal void Add(UInt128 value)
    {
        Add(unchecked((long)value));
        Add(unchecked((long)(value >> 64)));
    }

    internal DispatchStamp Finish()
    {
        Span<byte> bytes = stackalloc byte[32];
        _hash.GetHashAndReset(bytes);
        return new(BinaryPrimitives.ReadInt64LittleEndian(bytes), BinaryPrimitives.ReadInt64LittleEndian(bytes[8..]),
            BinaryPrimitives.ReadInt64LittleEndian(bytes[16..]), BinaryPrimitives.ReadInt64LittleEndian(bytes[24..]));
    }

    public void Dispose() => _hash.Dispose();
}

public sealed partial class RouterCore
{
    private const int DispatchAlternativeLimit = 8;
    private long _nextDispatchObservation;
    internal Action<RouterTicket>? BeforeDispatchWaitPublicationForTests;

    // The ticket retains a fixed-size witness, even when more routes fit than can be displayed.
    internal sealed class DispatchAdvice(QueueDispatchObservation report, ModelQueue queue, QueuedRequest request,
        ConfigurationGeneration generation, DispatchEvidence evidence)
    {
        internal QueueDispatchObservation Report { get; } = report;

        internal bool IsCurrent(RouterCore router) =>
            router.IsCurrentQueue(queue, request, generation) && queue.Contains(request) &&
            router.ReadQueueEnd(request) is null && evidence.IsCurrent(router, request, generation);
    }

    internal readonly record struct DispatchEvidence(PrioritizedRequest Priority, long ThreadRevision, int ThreadInflight, bool FullThread,
        DispatchStamp Routes, DispatchPreparation Preparation, DispatchPredecessor? Predecessor, EngineRuntime? PendingEngine)
    {
        internal bool IsCurrent(RouterCore router, QueuedRequest request, ConfigurationGeneration generation) =>
            ReferenceEquals(Priority, request.PriorityNode) && ThreadRevision == request.Thread.AdviceRevision &&
            ThreadInflight == request.Thread.Inflight &&
            (request.Ticket.OwnedPolicy is not { } policy || router._ownedPolicy?.IsCurrent(policy) == true) &&
            Preparation == new DispatchPreparation(request.Ticket) &&
            (PendingEngine is null || router.IsPreparing(request.Ticket, PendingEngine)) &&
            (Predecessor is not { } earlier || earlier.IsCurrent(router, request, generation)) &&
            Routes == router.ReadRouteEvidence(request, generation, FullThread);
    }

    // Each refusal check records the earlier contender it actually encountered. These are kept
    // only for displayed take refusals, and never substitute for exact admission.
    internal sealed record DispatchPredecessor(ModelQueue Queue, WeakReference<QueuedRequest> Request, PrioritizedRequest Priority,
        long ThreadRevision, int QueueDepth, int TargetDepth, DispatchStamp Routes, DispatchPredecessor? Next = null)
    {
        internal bool IsCurrent(RouterCore router, QueuedRequest target, ConfigurationGeneration generation)
        {
            return Request.TryGetTarget(out var earlier) &&
                ReferenceEquals(router._queues.GetValueOrDefault(earlier.Ticket.Model), Queue) &&
                Queue.Contains(earlier) && !earlier.Ticket.PendingEnqueuePublication && !earlier.Ticket.IsTerminal &&
                router.ReadQueueEnd(earlier) is null && ReferenceEquals(earlier.PriorityNode, Priority) &&
                earlier.Thread.AdviceRevision == ThreadRevision &&
                (Queue.Model == target.Ticket.Model ||
                    Queue.Depth == QueueDepth && router._queues.GetValueOrDefault(target.Ticket.Model)?.Depth == TargetDepth) &&
                Routes == router.ReadRouteEvidence(earlier, generation, fullThread: false) &&
                (Next is null || Next.IsCurrent(router, target, generation));
        }
    }

    internal readonly record struct DispatchPreparation(OwnedPrivatePreparation? Private, bool PrivateReady,
        CommercialSpendPreparation? Commercial, PreparedCommercialSend? CommercialReady, LocalLifecycleGroup? Drain)
    {
        internal DispatchPreparation(RouterTicket ticket)
            : this(Volatile.Read(ref ticket.PrivatePreparation), ticket.CommercialPreparation, ticket.LocalDrain) { }

        private DispatchPreparation(OwnedPrivatePreparation? owned, CommercialSpendPreparation? commercial,
            LocalLifecycleGroup? drain) : this(owned, owned?.Ready == true, commercial, commercial?.Prepared, drain) { }
    }

    private sealed class DispatchEvaluation(QueuedRequest request)
    {
        private readonly long _threadRevision = request.Thread.AdviceRevision;
        private readonly int _threadInflight = request.Thread.Inflight;
        private readonly PrioritizedRequest _priority = request.PriorityNode;
        private DispatchPreparation _preparation = new(request.Ticket);
        private List<DispatchAlternative>? _alternatives;
        private bool _truncated;
        private LocalLifecycleGroup? _acceptedGroup;
        private long _acceptedRevision;
        private DispatchPredecessor? _predecessor;
        internal EngineRuntimeInfo[]? Routes { get; set; }
        internal EngineRuntime? PendingEngine { get; init; }
        internal bool HasThreadCapacity { get; } = request.Thread.Inflight < request.Thread.MaxInflight;

        internal void Record(EngineRuntimeInfo info, string state, Blocker? blocker = null, DispatchPredecessor? earlier = null)
        {
            if (info.WaitEvidence is null) return;
            var engine = WireText.Ident(info.Name);
            if (_alternatives?.Exists(row => row.Engine == engine) == true) return;
            if (_alternatives?.Count == DispatchAlternativeLimit)
            {
                _truncated = true;
                return;
            }
            (_alternatives ??= []).Add(new(engine, state, blocker?.Reason, ReportScope(blocker?.Scope)));
            if (earlier is not null && !ContainsPredecessor(earlier.Priority))
                _predecessor = earlier with { Next = _predecessor };
        }

        internal void ReplaceBlocker(EngineRuntimeInfo info, Blocker blocker)
        {
            var engine = WireText.Ident(info.Name);
            if (_alternatives is { } alternatives && alternatives.FindIndex(row => row.Engine == engine) is >= 0 and var index)
                alternatives[index] = new(engine, "blocked", blocker.Reason, ReportScope(blocker.Scope));
        }

        private bool ContainsPredecessor(PrioritizedRequest priority)
        {
            for (var entry = _predecessor; entry is not null; entry = entry.Next)
                if (ReferenceEquals(entry.Priority, priority)) return true;
            return false;
        }

        internal void RecordUnevaluated(IEnumerable<EngineRuntimeInfo> engines)
        {
            foreach (var engine in engines)
            {
                if (HasThreadCapacity && engine.TuningBlocked) Record(engine, "blocked", TuningBlocker(request, engine.Name));
                else Record(engine, "not_evaluated");
                if (_truncated) break;
            }
        }

        internal void AcceptDrain(LocalLifecycleGroup group, long revision, string ownerEngine)
        {
            _acceptedGroup = group;
            _acceptedRevision = revision;
            _preparation = _preparation with { Drain = group };
            if (Routes is null || _alternatives is null) return;
            foreach (var sibling in Routes)
            {
                if (!ReferenceEquals(sibling.DispatchGroup, group) || sibling.Name == ownerEngine) continue;
                var reported = WireText.Ident(sibling.Name);
                var index = _alternatives.FindIndex(route => route.Engine == reported);
                if (index >= 0) _alternatives[index] = new(reported, "not_evaluated", null, null);
            }
        }

        internal DispatchEvidence Evidence()
        {
            using var digest = new DispatchDigest();
            if (Routes is not null)
            foreach (var info in Routes)
            {
                if (info.WaitEvidence is not { } evidence) continue;
                // Only this accepted interest may advance a group's observed revision.
                if (HasThreadCapacity && _acceptedGroup is not null && ReferenceEquals(info.DispatchGroup, _acceptedGroup) &&
                    _acceptedRevision - evidence.GroupRevision == 1)
                    evidence = evidence with { GroupRevision = _acceptedRevision };
                evidence.AppendTo(digest);
            }
            return new(_priority, _threadRevision, _threadInflight, !HasThreadCapacity, digest.Finish(), _preparation, _predecessor, PendingEngine);
        }

        internal QueueDispatchObservation ToReport(long id, Blocker blocker, LocalLifecycleGroup? drain) => new()
        {
            ObservationId = id,
            Reason = blocker.Reason,
            Scope = ReportScope(blocker.Scope),
            AcceptedDrainScope = ReportScope(drain?.Name),
            ToolContinuation = blocker.ToolContinuation,
            Alternatives = _alternatives?.AsReadOnly() ?? (IReadOnlyList<DispatchAlternative>)[],
            AlternativesTruncated = _truncated,
        };
    }

    internal readonly record struct RouteWaitEvidence(int Ordinal, long GroupRevision, long CapabilityVersion = 0,
        int Inflight = 0, long Claims = 0, int PhysicalUses = 0, bool NamedUse = false, bool CanLoad = false,
        bool CanSwitchProfile = false, long ManagedIncarnation = 0, int Named = 0, int Switching = 0, DispatchStamp Scope = default,
        ExactTicketAdmission.TuningAdvice Tuning = default)
    {
        internal void AppendTo(DispatchDigest digest)
        {
            digest.Add(Ordinal);
            digest.Add(GroupRevision);
            digest.Add(CapabilityVersion);
            digest.Add(Inflight);
            digest.Add(Claims);
            digest.Add(PhysicalUses);
            digest.Add(NamedUse);
            digest.Add(CanLoad);
            digest.Add(CanSwitchProfile);
            digest.Add(ManagedIncarnation);
            digest.Add(Named);
            digest.Add(Switching);
            digest.Add(Scope);
            digest.Add(Tuning.Allowed);
            digest.Add(Tuning.Revision);
        }
    }

    private DispatchStamp ReadRouteEvidence(QueuedRequest request, ConfigurationGeneration generation, bool fullThread)
    {
        using var digest = new DispatchDigest();
        var ordinal = 0;
        foreach (var (engine, model) in ReadModelRoutes(generation, request))
        {
            ordinal++;
            if (!AllowsOwnedRoute(request.Ticket, engine, model)) continue;
            var group = LocalGroup(engine.Name);
            var revision = group?.Revision ?? 0;
            var observed = engine.ReadDispatchObservation();
            var fit = ReadRouteFit(request, engine, observed, model);
            if (ReadWaitEvidence(request, engine, generation.Settings, fit, ordinal, revision, ReadTuningAdvice(request, engine),
                fullThread) is { } evidence)
                evidence.AppendTo(digest);
        }
        return digest.Finish();
    }

    private ExactTicketAdmission.TuningAdvice ReadTuningAdvice(QueuedRequest request, EngineRuntime engine) =>
        _admission?.ReadTuningAdvice(engine.Name, request.Request.Tuning) ?? new(true, 0);

    private static Blocker TuningBlocker(QueuedRequest request, string engine) =>
        new(request.Request.Tuning is null ? "tuning_domain_reserved" : "tuning_original_ineligible", engine);

    private RouteWaitEvidence? ReadWaitEvidence(QueuedRequest request, EngineRuntime engine, RouterConfig config,
        PrefixAwareScheduler.RouteFit fit, int ordinal, long groupRevision, ExactTicketAdmission.TuningAdvice tuning, bool fullThread)
    {
        var model = fit.ConcreteModel ?? request.Ticket.Model;
        if (fullThread && request.AutomaticFit is not null)
            return SupportsNumericCandidate(engine, model, request.Ticket.OwnedPolicy, automatic: true)
                ? new(ordinal, 0, Tuning: tuning) : null;
        if (!fit.CanServeModel || engine.DirectChat is not null && request.CommercialService?.ContainsKey(new(engine, model)) != true)
            return null;
        if (request.Request.Options?.Profile is not null &&
            !PrefixAwareScheduler.FitsRequiredProfile(request, fit.NamedProfile?.Profile)) return null;
        if (fit.HostedModelWindows && fit.ActiveContextWindow > 0 && fit.ActiveContextWindow < request.RequiredContextTokens) return null;
        if (request.AutomaticFit is null && !fit.HostedModelWindows && request.Request.Options?.Profile is null && request.RequiredContextTokens > 0 &&
            (fit.PreferredProfile is null || fit.ActiveContextWindow < request.RequiredContextTokens) &&
            fit.ServingProfiles.Count > 0 && PrefixAwareScheduler.SmallestFittingProfile(fit.ServingProfiles, request.RequiredContextTokens) is null)
            return null;
        if (!fit.HostedModelWindows && fit.ActiveContextWindow > 0 && fit.ActiveContextWindow < request.ExplicitContextMinimum)
        {
            if (!config.AutoSwitch) return null;
            var switchProfiles = fit.ManagedColdProfiles ?? (engine.CanSwitchTo(model) ? fit.ServingProfiles : []);
            var fitsAfterSwitch = request.Request.Options?.Profile is null
                ? PrefixAwareScheduler.SmallestFittingProfile(switchProfiles, request.RequiredContextTokens) is not null
                : fit.NamedProfile?.Profile is { } profile && switchProfiles.Contains(profile);
            if (!fitsAfterSwitch) return null;
        }

        // Nothing about engine health or occupancy was evaluated when a shared thread cap stopped the pass.
        if (fullThread) return new(ordinal, 0, Tuning: tuning);

        (int Named, int Switching) users;
        lock (_gate) users = _profileUsers.GetValueOrDefault(engine);
        var scopes = ReadWaitScopes(request, engine, model);
        return new(ordinal, groupRevision, fit.Observation.Capability.Version, fit.Observation.Inflight,
            fit.Observation.AdmissionClaims, engine.InferenceUses, engine.HasNamedUse, fit.CanLoad, fit.CanSwitchProfile,
            fit.ManagedResident?.Route.RouteIncarnation ?? 0, users.Named, users.Switching, scopes, tuning);
    }

    private DispatchStamp ReadWaitScopes(QueuedRequest request, EngineRuntime engine, string model)
    {
        if (!UsesExactAdmission(engine) && engine.DirectChat is null)
            return LocalGroup(engine.Name) is not null || IsToolContinuationRoute(engine)
                ? new(Volatile.Read(ref _toolContinuationRevision), Volatile.Read(ref _residencyRevision), 0, 0)
                : default;
        using var digest = new DispatchDigest();
        if (UsesExactAdmission(engine)) _admission!.AppendDispatchEvidence(digest, engine.Name, request.Ticket);
        if (engine.DirectChat is { } provider)
        {
            var scope = CommercialScopeIdentity.For(provider, provider.Models[model]);
            _commercialCapacity?.AppendDispatchEvidence(digest, scope);
            _commercialSpend?.AppendDispatchEvidence(digest, scope);
            if (_directChat?.Routing is { Fallback: CommercialFallback.WaitForPrivate } routing)
                digest.Add(ReadQueueElapsed(request) >= routing.PrivateWait);
        }
        return digest.Finish();
    }

    private static string? ReportScope(string? name) => name is null ? null : WireText.Ident(name);

    private QueueDispatchObservation? ReadDispatchWait(RouterTicket ticket)
    {
        if (Volatile.Read(ref ticket.DispatchWait) is null) return null;
        lock (_admission?.Gate ?? _gate)
        lock (_gate)
            return Volatile.Read(ref ticket.DispatchWait) is { } advice && advice.IsCurrent(this) ? advice.Report : null;
    }

    private bool PublishPreparingWait(ModelQueue queue, QueuedRequest request, ConfigurationGeneration generation, EngineRuntime engine)
    {
        DispatchEvaluation evaluation;
        var ticket = request.Ticket;
        var blocker = new Blocker("route_preparing", _hostManager?.Scope(engine.Name) ?? engine.Name);
        lock (_admission?.Gate ?? _gate)
        lock (_gate)
        {
            if (!IsCurrentQueue(queue, request, generation) || !IsPreparing(ticket, engine)) return false;
            evaluation = new(request) { PendingEngine = engine };
            var view = BuildEngineInfos(request, generation, comparison: null, evaluation, inspectionOnly: true);
            evaluation.Routes = view;
            if (Array.Find(view, route => route.Name == engine.Name) is not { WaitEvidence: not null } pending) return false;
            if (evaluation.HasThreadCapacity && pending.TuningBlocked) blocker = TuningBlocker(request, pending.Name);
            evaluation.Record(pending, "blocked", blocker);
            evaluation.RecordUnevaluated(view);
        }
        PublishDispatchWait(queue, request, blocker, evaluation, generation);
        return true;
    }

    private bool IsPreparing(RouterTicket ticket, EngineRuntime engine) =>
        Volatile.Read(ref ticket.PrivatePreparation) is { Ready: false } owned && ReferenceEquals(owned.Engine, engine) ||
        ticket.CommercialPreparation is { Prepared: null } paid && ReferenceEquals(paid.Engine, engine) ||
        _admission?.IsPreparing(engine.Name, ticket) == true;

    private void PublishDispatchWait(ModelQueue queue, QueuedRequest request, Blocker blocker, DispatchEvaluation evaluation,
        ConfigurationGeneration generation)
    {
        var ticket = request.Ticket;
        var evidence = evaluation.Evidence();
        BeforeDispatchWaitPublicationForTests?.Invoke(ticket);
        DispatchAdvice advice;
        lock (_admission?.Gate ?? _gate)
        lock (_gate)
        {
            if (!IsCurrentQueue(queue, request, generation) || !queue.Contains(request) ||
                !evidence.IsCurrent(this, request, generation) || ReadQueueEnd(request) is not null) return;
            var drain = ticket.LocalDrain;
            if (drain is not null && !ReferenceEquals(drain.ReadDrainInterest().Owner, ticket)) return;
            var previous = ticket.DispatchWait?.Report;
            var report = evaluation.ToReport(_nextDispatchObservation + 1, blocker, drain);
            var unchanged = previous is not null && previous.Reason == report.Reason && previous.Scope == report.Scope &&
                previous.AcceptedDrainScope == report.AcceptedDrainScope && previous.ToolContinuation == report.ToolContinuation &&
                previous.AlternativesTruncated == report.AlternativesTruncated &&
                previous.Alternatives.SequenceEqual(report.Alternatives);
            advice = new(unchanged ? previous! : report, queue, request, generation, evidence);
            Volatile.Write(ref ticket.DispatchWait, advice);
            if (unchanged) return;
            _nextDispatchObservation = report.ObservationId;
        }

        var published = advice.Report;
        // Subscribers run inside the feed. The guard deliberately takes no router or admission locks.
        _events.AppendIf(new RouterEvent
        {
            Kind = "request.waiting",
            ThreadId = ticket.ThreadId,
            OwnerGroup = ticket.OwnedPolicy?.Key,
            TicketId = ticket.Id,
            Model = ticket.Model,
            Reason = FormatBlocker(new(published.Reason, published.Scope)),
            QueueDispatch = published,
        }, () => ReferenceEquals(Volatile.Read(ref ticket.DispatchWait), advice) && !ticket.IsTerminal);
    }
}
