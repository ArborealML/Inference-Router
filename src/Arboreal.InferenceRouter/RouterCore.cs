using System.Buffers.Binary;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.Channels;
using Arboreal.InferenceRouter.Lifecycle;

namespace Arboreal.InferenceRouter;

/// <summary>Router orchestration: threads, per-model priority queues, dispatch loop,
/// engine execution, events, stats. Implements <see cref="IInferenceRouter"/>.</summary>
public sealed partial class RouterCore : IInferenceRouter
{
    private readonly RouterConfig _config;
    private readonly IRequestScheduler _scheduler;
    private readonly EventRing _events;
    private readonly TimeProvider _clock;
    private readonly ExactTicketAdmission? _admission;
    private readonly InProcessHostManager? _hostManager;
    private readonly OwnedPrivatePolicy? _ownedPolicy;
    private readonly WorkstationLocalRoute? _workstationRoute;
    private readonly DirectChatDispatch? _directChat;
    private readonly CommercialCapacity? _commercialCapacity;
    private readonly CommercialSpendStore? _commercialSpend;
    // An exact caller may share a proven resident. Keep a conflicting ordinary switch
    // from entering between that caller's queue removal and its first transport use.
    private readonly Dictionary<EngineRuntime, (int Named, int Switching)> _profileUsers = [];
    private readonly Dictionary<string, ModelQueue> _queues = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, RouterThread> _threads = new(StringComparer.Ordinal);
    // Ticket lookup has its own lock. A full queue rejects a ticket from inside the queue's lock,
    // and taking _gate there would invert the _gate → queue order the dispatcher uses.
    private readonly Dictionary<string, RouterTicket> _tickets = new(StringComparer.Ordinal);
    private readonly object _ticketGate = new();
    private readonly Queue<string> _terminalTickets = new();
    /// <summary>How many finished tickets stay answerable to the admin surface. Same order of
    /// magnitude as the event ring (4096), so ticket lookups and event replay cover a comparable
    /// window instead of the dictionary growing with traffic forever.</summary>
    private const int TicketRetention = 4096;
    // Held so Subscribe and Unsubscribe pass the same delegate instance.
    private readonly Action<RouterEvent> _wakeOnEngineState;
    private readonly object _gate = new();
    private long _seq;
    private readonly WriterRequestJournal? _writerJournal;
    private readonly bool _combinedCommercial;
    private readonly CancellationTokenSource _shutdown = new();
    private TaskCompletionSource? _shutdownCompletion;
    // Consumers can resume after shutdown cancels and disposes its source. Keep the token
    // for their waits while retaining cancellation and source ownership in the router.
    private readonly CancellationToken _shutdownToken;
    internal Action? BeforeCostCommitForTests;
    internal Action<string, EngineRuntime.SwitchOutcome>? AfterModelReadinessForTests;
    internal Action<RouterTicket>? BeforeAdmissionCommitForTests;
    internal Action<RouterTicket>? BeforeLocalDrainGrantForTests;
    internal Action? AfterPredecessorProbeForTests;
    internal Action<RouterTicket>? BeforeFairnessCommitForTests;
    internal Action<RouterTicket>? BeforeQueueTakeForTests;
    internal Action<RouterTicket>? BeforeAutomaticFitSendForTests;
    internal Action<RouterTicket>? BeforeSelectedExecutionForTests;
    internal Func<RouterTicket, CancellationToken, Task>? BeforeForwardAdmissionForTests;
    internal Action<RouterTicket>? BeforeAdmissionPreparationForTests;
    internal Action<bool>? BeforeDispatchParkForTests;
    internal Action<Task>? AfterDispatchParkForTests;
    internal Action? BeforeShutdownCancellationForTests;
    internal Action? BeforeShutdownUnsubscribeForTests;
    internal Action? OnDirectTerminalPublishForTests;
    internal TimeProvider ResponseTimeoutClockForTests = TimeProvider.System;

    private readonly Func<EngineDefinition, IEngineLifecycleProvider>? _lifecycleFactory;
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, LocalLifecycleGroup> _localGroups = new(StringComparer.Ordinal);

    internal ThreadPreviews? Previews { get; }

    public RouterCore(RouterConfig config, IRequestScheduler? scheduler = null, EventRing? events = null)
        : this(config, scheduler, events, TimeProvider.System)
    {
    }

    internal RouterCore(RouterConfig config, IRequestScheduler? scheduler, EventRing? events, TimeProvider clock,
                        Func<EngineDefinition, IEngineLifecycleProvider>? lifecycleFactory = null,
                        ExactTicketAdmission? admission = null, ReloadConfiguration? reload = null, string? nativeResetStartupInstance = null,
                        InProcessHostManager? hostManager = null, OwnedPrivatePolicy? ownedPolicy = null,
                        DirectChatDispatch? directChat = null, bool protectedFixedPlacement = false,
                        Func<WriterRequestJournal?>? openWriterJournal = null, bool combinedCommercial = false,
                        WorkstationLocalRoute? workstationRoute = null, AdmissionConcurrency? concurrency = null)
    {
        var measurementPath = config.Scheduler.MeasurementHistoryPath is { } historyPath
            ? PhysicalTimingHistory.ValidatePath(historyPath) : null;
        if (workstationRoute is null && config.OwnedPrivatePolicy != (ownedPolicy is not null))
            throw new RouterConfigException("Owned private policy requires a verified external composition.");
        var fixedRemote = protectedFixedPlacement && hostManager?.IsRemoteOnly == true;
        if (combinedCommercial && (!fixedRemote || openWriterJournal is null || directChat is not EnrolledDirectChat || ownedPolicy is null))
            throw new RouterConfigException("Combined commercial serving requires the protected managed writer composition.");
        if (workstationRoute is null)
            ownedPolicy?.ValidateTopology(config, scheduler is not null || lifecycleFactory is not null ||
                admission is not null || hostManager is not null && !fixedRemote || nativeResetStartupInstance is not null,
                fixedRemote ? hostManager : null, combinedCommercial);
        else
        {
            if (ownedPolicy is null || scheduler is not null || admission is not null || hostManager is not null ||
                directChat is not null || openWriterJournal is not null)
                throw new RouterConfigException("Shared workstation admission requires the ordinary local scheduler.");
            ownedPolicy.ValidateWorkstationRoute(config, workstationRoute);
        }
        _ownedPolicy = ownedPolicy;
        _workstationRoute = workstationRoute;
        if (!RequiresOwnedPolicy) Previews = new();
        _directChat = directChat;
        _combinedCommercial = combinedCommercial;
        _commercialSpend = directChat?.Spend;
        var enabledProviders = config.CommercialProviders.Values.Where(static provider => provider.Enabled).ToArray();
        if (_commercialSpend is not null && (directChat!.Recovery is not null || !_commercialSpend.Covers(config.CommercialProviders)))
            throw new RouterConfigException("commercial spend enrollment must cover the exact provider declarations");
        if (enabledProviders.Length != 0 && (hostManager is not null && !combinedCommercial || admission is not null || (directChat switch
            {
                EnrolledDirectChat enrolled => ownedPolicy is null || !enrolled.Matches(config, ownedPolicy),
                ControlledDirectChat controlled => ownedPolicy is not null || !AllowsControlledCommercialTopology(config, controlled, lifecycleFactory) ||
                    !enabledProviders.All(controlled.Allows),
                _ => true,
            })))
            throw new RouterConfigException("enabled commercial providers require a qualified isolated authorization composition");
        config.ValidateLifecycleTopology(commissioned: hostManager is null ? null : hostManager.OwnsCommissioned);
        reload?.ValidateNames();
        if (enabledProviders.Any(provider => config.Engines.Keys.Contains(provider.Name, StringComparer.OrdinalIgnoreCase)))
            throw new RouterConfigException("commercial provider names must be distinct from engine names");
        _shutdownToken = _shutdown.Token;
        _config = config;
        _lifecycleFactory = lifecycleFactory;
        _hostManager = hostManager;
        _concurrency = concurrency;
        _nativeResetStartupInstance = nativeResetStartupInstance;
        _clock = clock;
        var recovery = enabledProviders.Length == 0 ? null : _commercialSpend?.PrepareRecovery() ?? directChat!.Recovery ??
            throw new RouterConfigException("commercial admission requires qualified one-use recovery evidence");
        if (recovery is not null)
            _commercialCapacity = new(config.CommercialProviders.Values, recovery, directChat!.CapacityClockForTests ?? clock,
                SignalDispatch, claimImmediately: false);
        _wakeOnEngineState = WakeOnEngineState;
        _scheduler = scheduler ?? new PrefixAwareScheduler();
        _events = events ?? new EventRing(maxLiveSubscribers: config.MaxEventSubscribers);
        if (admission is not null && (hostManager is not null ||
            config.Engines.Values.Any(static definition => definition.LifecycleGroup is not null)))
            throw new RouterConfigException("Local lifecycle groups require ordinary queue admission.");
        var managedDomains = hostManager?.Validate(config);
        var engines = new Dictionary<string, EngineRuntime>(StringComparer.OrdinalIgnoreCase);
        try
        {
            foreach (var (name, def) in config.Engines)
                // The dispatch hint closes the one wake gap the event feed leaves: switch outcome events are
                // emitted before the capability transition commits, so a dispatcher woken by them still sees the
                // engine marked as switching. Committing the transition nudges the loop again (§5.5).
                engines[name] = CreateOrdinaryEngine(def, config, reload);
            foreach (var provider in enabledProviders)
            {
                var definition = new EngineDefinition
                {
                    Name = provider.Name,
                    Endpoint = provider.ChatUri,
                    LifecycleOwner = EngineLifecycleOwner.External,
                    Catalog = provider.Models.Keys.ToDictionary(static key => key, static key => new EngineModelDefinition { Name = key },
                        StringComparer.Ordinal),
                };
                engines.Add(provider.Name, new EngineRuntime(definition, config, _events, null, null, SignalDispatch, null, _clock,
                    directChat: provider));
            }
            var groups = new Dictionary<string, LocalLifecycleGroup>(StringComparer.Ordinal);
            foreach (var engine in engines.Values)
            {
                if (engine.Definition.LifecycleGroup is not { } groupName || hostManager?.Owns(engine.Name) == true) continue;
                if (!groups.TryGetValue(groupName, out var group))
                    groups.Add(groupName, group = new(groupName, SignalDispatch, _clock));
                group.Attach(engine);
                _localGroups[engine.Name] = group;
            }
            foreach (var (id, td) in config.Threads)
                _threads[id] = new RouterThread(id, td.Priority, td.Weight, td.ModelAffinity, ChangeOwnedThreadPriority);
            _generation = new ConfigurationGeneration(1, config, reload, engines);
            _admission = hostManager?.Admission ?? admission;
            _admission?.Attach(managedDomains ?? engines.ToDictionary(static entry => entry.Key,
                static entry => new ExactTicketAdmission.DomainIdentity(entry.Key, Generation: 0), StringComparer.OrdinalIgnoreCase),
                _clock, SignalDispatch, ReportAdmissionCleanupFailure, RejectVerifiedBinding);
            hostManager?.Attach(_generation.Engines);
            _writerJournal = openWriterJournal?.Invoke();
            _seq = _writerJournal?.TicketFloor ?? 0;
            if (recovery is not null)
            {
                if (_commercialSpend is { } spend) spend.Attach(recovery, SignalDispatch);
                else CommercialCapacity.ClaimRecovery(recovery);
            }
        }
        catch when (recovery is not null || openWriterJournal is not null)
        {
            _commercialCapacity?.Dispose();
            _ = DisposeUnstartedEnginesAsync(engines.Values);
            throw;
        }
        if (ownedPolicy is null && measurementPath is not null && config.Scheduler.MeasurementCompatibility is { } compatible)
        {
            _physicalTiming = new(measurementPath, compatible, _clock);
            foreach (var group in _localGroups.Values) group.AttachTimingHistory(_physicalTiming);
        }
    }

    private static async Task DisposeUnstartedEnginesAsync(IEnumerable<EngineRuntime> engines)
    {
        foreach (var engine in engines)
        {
            try { await engine.DisposeAsync().ConfigureAwait(false); }
            catch (Exception error) when (OwnedPrivatePolicy.IsRecoverableAuthorityFailure(error))
            { /* Failed construction retains the original exception. No engine has started. */ }
        }
    }

    private EngineRuntime CreateOrdinaryEngine(EngineDefinition definition, RouterConfig settings, ReloadConfiguration? source)
    {
        var enrollment = _hostManager?.Bind(definition);
        var concurrency = ResolveConcurrencyHost(definition) is { } host ? (_concurrency!, host) : ((AdmissionConcurrency, string)?)null;
        return new(definition, settings, _events, _config.HttpHandlerFactory?.Invoke(definition),
            enrollment is null ? _lifecycleFactory?.Invoke(definition) : null, SignalDispatch, enrollment, _clock, source,
            localManaged: definition.LifecycleGroup is not null,
            ownedPolicy: _workstationRoute is null || _workstationRoute.Engine == definition.Name ? _ownedPolicy : null,
            sharedOwnedTransport: _workstationRoute?.Engine == definition.Name, concurrency: concurrency);
    }

    private bool UsesExactAdmission(EngineRuntime engine) => _admission is not null && (_hostManager?.Owns(engine.Name) ?? true);

    public EventRing Events => !OwnedPolicyEnabled ? _events : throw ScopeRequired();
    public RouterConfig Config => CurrentGeneration.File?.Observe() ?? _config;
    public IReadOnlyDictionary<string, EngineRuntime> Engines => !OwnedPolicyEnabled ? CurrentGeneration.Engines : throw ScopeRequired();
    internal int MaxRequestBodyBytes => _config.MaxRequestBodyBytes;
    internal ThreadPriority DefaultPriority => _config.DefaultPriority;

    public void Start()
    {
        var shutdownToken = _shutdown.Token;
        BeginConcurrencyRestartDiscovery();
        foreach (var e in CurrentGeneration.Engines.Values)
        {
            if (_hostManager?.OwnsCommissioned(e.Name) != true) e.StartHealthLoop(shutdownToken);
            _events.Append(new RouterEvent { Kind = "engine.registered", Engine = e.Name });
        }
        _events.Subscribe(_wakeOnEngineState);
        _hostManager?.StartRemoteObservations(SignalDispatch, _clock, shutdownToken);
        _ = Task.Run(DispatchLoop, shutdownToken);
    }

    /// <summary>Dispatch must be level-triggered on engine state, not only edge-triggered by a new
    /// request: a request that arrived while no engine was healthy yet (router starting up, a health
    /// poll in flight, a model switch finishing) has to be reconsidered when the engine state changes.
    /// Otherwise it sits beside a free engine slot until something unrelated happens to wake the loop.</summary>
    private void WakeOnEngineState(RouterEvent e)
    {
        if (e.Kind is "engine.health" or "engine.profile" or "engine.switch_started"
                     or "engine.switch_completed" or "engine.switch_failed")
            SignalDispatch();
    }

    public RouterStats GetStats() => GetStats(includeRequests: false);

    public RouterStats GetStats(bool includeRequests)
    {
        if (RequiresOwnedPolicy) throw ScopeRequired();
        lock (_gate)
        {
            TicketSnapshot[]? requests = null;
            Dictionary<string, QueuedRequest>? shared = null;
            if (includeRequests)
            {
                string[] ids;
                lock (_ticketGate) ids = [.. _tickets.Values.Where(t => !t.IsTerminal && t.OwnedPolicy is null).Select(t => t.Id)];
                requests = [.. ids.Select(id => TryGetTicket(id, null, includeCost: false)).OfType<TicketSnapshot>()
                    .Where(t => t.State is "Queued" or "WaitingForModel" or "Executing")];
                if (requests.Length != 0)
                    shared = _queues.Values.SelectMany(static queue => queue.CaptureRound().Requests)
                        .Where(static request => request.LogicalIntent is not null && request.Ticket.OwnedPolicy is null)
                        .ToDictionary(static request => request.Ticket.Id, StringComparer.Ordinal);
            }
            var generation = CurrentGeneration;
            var engines = generation.Engines.Values.Select(e =>
            {
                var observation = e.ReadDispatchObservation();
                var cap = observation.Capability;
                return new EngineStats
                {
                    Engine = e.Name,
                    Healthy = cap.Healthy,
                    LoadedModels = cap.LoadedModels,
                    Inflight = _workstationRoute is null ? e.Inflight : OrdinaryInflight(e.Name),
                    SwitchingToward = cap.SwitchingToward,
                    ActiveProfile = cap.Serving.Profile,
                    ActiveContextWindow = cap.Serving.ContextWindow,
                    ObservedModelWindows = ReadOrdinaryModelWindows(generation, e, cap),
                    ActiveSlots = cap.Serving.TotalSlots,
                    Requests = requests?.Where(t => t.Engine == e.Name ||
                        t.Engine is null && (shared?.GetValueOrDefault(t.Id) is { } queued
                            ? SharedStatusFits(queued, e, observation, generation)
                            : (!generation.ExactNames.ContainsKey(t.Model) || CanForwardExactModel(e, t.Model)) &&
                              e.CanServeModel(t.Model, cap) && CanFitStatusRequest(e, cap, t))).ToArray(),
                };
            }).ToArray();
            var queues = _workstationRoute is null ? _queues.Values.ToDictionary(q => q.Model, q => q.Depth, StringComparer.Ordinal) :
                _queues.Values.Select(q => (q.Model, Count: q.CaptureRound().Requests.Count(static request => request.Ticket.OwnedPolicy is null)))
                    .Where(static queue => queue.Count != 0).ToDictionary(static queue => queue.Model, static queue => queue.Count, StringComparer.Ordinal);
            var threads = _threads.Values.Where(static thread => thread.OwnerGroup is null).Select(ReadThreadStats).ToArray();
            return new RouterStats(Engines: engines, QueueDepths: queues, Threads: threads)
            {
                FeedSubscriberFaults = _events.SubscriberFaults,
                CommercialCapacity = _commercialCapacity?.Status(),
                CommercialLiability = _commercialSpend?.Status(),
                Hosts = ReadHostInventory(generation),
            };
        }
    }

    private bool SharedStatusFits(QueuedRequest request, EngineRuntime engine, EngineRuntime.DispatchObservation observation,
        ConfigurationGeneration generation) =>
        ReadModelRoutes(generation, request).Any(route =>
            ReferenceEquals(route.Engine, engine) &&
            (engine.DirectChat is null || request.CommercialService?.ContainsKey(route) == true) &&
            PrefixAwareScheduler.DescribeTarget(request, ReadRouteFit(request, engine, observation, route.Model), generation.Settings) is not null);

    private static bool CanFitStatusRequest(EngineRuntime engine, EngineCapability capability, TicketSnapshot ticket)
    {
        var required = ticket.RequiredContext ?? 0;
        if (ticket.ExactProfile is { } name)
            return engine.GetProfile(ticket.Model, name) is { } profile && profile.MaxContext >= required;
        if (engine.UsesHostedModelWindows)
            return engine.ReadHostedModelWindow(capability, ticket.Model) >= Math.Max(required, 1);
        var profiles = engine.ProfilesForModel(ticket.Model);
        return profiles.Count == 0 || capability.Serving.WindowFor(ticket.Model) >= required ||
            PrefixAwareScheduler.SmallestFittingProfile(profiles, required) is not null;
    }

    private static ThreadStats ReadThreadStats(RouterThread thread) => new()
    {
        ThreadId = thread.DisplayId ?? thread.ThreadId,
        Priority = thread.Priority,
        Weight = thread.Weight,
        Enqueued = Volatile.Read(ref thread.Enqueued),
        Completed = Volatile.Read(ref thread.Completed),
    };

    /// <summary>One ticket's state for the admin surface (§6). The identifiers here are <b>whole</b>, not the
    /// reporting-length excerpt the feed carries: an operator who reads a thread id or a model id off this response
    /// follows it up — a query, a retry, a cancel — and a cut id is a value that looks valid and matches nothing.
    /// What this response cannot inherit from a request body is an unbounded <b>sentence</b>: <c>Error</c> is capped
    /// where the ticket became terminal, so it arrives here already at reporting length (§10).</summary>
    public TicketSnapshot? TryGetTicket(string ticketId) => !RequiresOwnedPolicy ? TryGetTicket(ticketId, null) : null;

    internal TicketSnapshot? TryGetTicket(string ticketId, PolicyGroupKey? group, bool includeCost = true)
    {
        RouterTicket? t;
        lock (_ticketGate) _tickets.TryGetValue(ticketId, out t);
        if (t is null) return ReadWriterTicket(ticketId, group);
        if (t.OwnedPolicy?.Key != group) return null;
        var wait = ReadDispatchWait(t);
        lock (_ticketGate)
        {
            if (t.WriterTerminalUnavailable) return ReadWriterTicket(ticketId, group);
            var state = t.State;
            var switchSteps = t.CompletedSwitchSteps;
            if (state != TicketState.Queued || !ReferenceEquals(Volatile.Read(ref t.DispatchWait)?.Report, wait)) wait = null;
            var upstream = state is TicketState.Completed or TicketState.Cancelled or TicketState.Failed
                ? t.StreamObservation : null;
            var numericFit = Volatile.Read(ref t.ContextFit);
            var effective = t.OwnedPolicy is { } admitted ? _ownedPolicy?.Store.ReadEffectivePolicy(admitted.Key) : null;
            var liability = _commercialSpend?.ReadLiability(t.CommercialLiability);
            return new TicketSnapshot
            {
                Id = t.Id,
                ThreadId = t.ThreadId,
                Model = t.Model,
                QueuedAt = t.QueuedAt,
                State = state.ToString(),
                CompletedSwitchSteps = state == TicketState.WaitingForModel && switchSteps >= 0 ? switchSteps : null,
                Engine = t.Engine,
                ErrorCode = t.ErrorCode,
                Error = t.Error,
                QueueWaitReason = wait?.Reason,
                QueueWaitScope = wait?.Scope,
                QueueDispatch = wait,
                UpstreamOutcome = upstream?.OutcomeName,
                UpstreamEndReason = upstream?.EndReasonName,
                AttemptPolicyRevision = t.OwnedPolicy?.Group.Revision,
                CurrentPolicyRevision = effective?.Revision ??
                    (t.OwnedPolicy is { } policy && _ownedPolicy?.IsCurrent(policy) == true ? policy.Group.Revision : null),
                Sensitive = t.OwnedPolicy?.Group.Sensitive,
                CurrentSensitivity = effective?.Sensitive,
                PolicyAdmissionState = effective?.AdmissionState,
                PrivateAttemptMayHaveSent = Volatile.Read(ref t.PrivateAttemptDisposition) switch
                {
                    1 => false,
                    2 => true,
                    _ => null,
                },
                ThreadTitle = t.ThreadTitle,
                TmuxSession = t.TmuxSession,
                ExactProfile = t.RequestedProfile,
                PreferredProfile = t.RequestedPreferredProfile,
                DispatchedProfile = t.DispatchedProfile,
                RequiredContext = numericFit?.Required ?? t.ReportedRequestContext,
                AllocatedContext = numericFit?.Window,
                PhysicalSlots = numericFit?.Lanes,
                AdmissionTarget = numericFit?.AdmissionTarget,
                ModelVariant = t.SelectedModel,
                DestinationTrust = t.OwnedPolicy is null ? null : SelectedDestinationTrust(t.Engine, t.SelectedCommercial),
                CommercialMayHaveSent = t.CommercialMayHaveSent ? true : null,
                CommercialEvidence = t.CommercialEvidence,
                CommercialAttemptState = Volatile.Read(ref t.CommercialAttemptState),
                CommercialLiability = liability,
                InferenceCost = includeCost ? ReadInferenceCost(t, state, liability) : null,
                WriterPhysicalState = t.WriterManagedUseHeld ? "pending" : t.WriterDurable ? ReadWriterPhysicalState(t.Id) : null,
            };
        }
    }

    public IAsyncEnumerable<RouterEvent> SubscribeEvents(RouterEventFilter? filter = null, CancellationToken ct = default)
    {
        if (RequiresOwnedPolicy) throw ScopeRequired();
        filter ??= new();
        if (_workstationRoute is not null) filter = filter with { UnownedOnly = true };
        return new EventEnumerable(_events, filter, ct, _shutdown.Token);
    }

    private int OrdinaryInflight(string engine)
    {
        lock (_ticketGate)
            return _tickets.Values.Count(ticket => ticket.OwnedPolicy is null &&
                ticket.State == TicketState.Executing && ticket.Engine == engine);
    }

    private int OwnedInflight(PolicyGroupKey key, string engine)
    {
        lock (_ticketGate)
            return _tickets.Values.Count(t => t.OwnedPolicy?.Key == key && t.State == TicketState.Executing && t.Engine == engine);
    }

    private sealed class EventEnumerable(EventRing ring, RouterEventFilter filter, CancellationToken caller, CancellationToken shutdown)
        : IAsyncEnumerable<RouterEvent>
    {
        // A slow subscriber must not become an unbounded queue. Silent pruning is not acceptable: with
        // DropWrite a *filtered* reader sees no Seq gap at all, so a dropped terminal event would look
        // like a stream that simply has nothing more coming. Instead the first overflow closes the feed.
        // That is the strongest signal available without a new event kind — it says "this stream is over,
        // reconnect from the Seq you last saw" — but it does not say how much was missed, and it looks
        // the same as a feed that legitimately ended. Counting the loss on the wire is an open decision
        // (SPEC §10, `stream.gap`).
        private const int SubscriberBuffer = 256;

        public async IAsyncEnumerator<RouterEvent> GetAsyncEnumerator(CancellationToken token = default)
        {
            // A cursor from a previous router lifetime must not silence the live tail: every event this
            // router will ever emit has a smaller Seq than that cursor, so an unreconciled `since`
            // subscribes a feed that can never deliver anything. Clamp it to the current head — the
            // honest reading of "I have seen everything up to here" is "start from now".
            var sinceSeq = Math.Min(filter.SinceSeq, ring.CurrentSeq);
            var live = sinceSeq == filter.SinceSeq ? filter : filter with { SinceSeq = sinceSeq };

            using var link = CancellationTokenSource.CreateLinkedTokenSource(caller, token, shutdown);
            var queue = Channel.CreateBounded<RouterEvent>(new BoundedChannelOptions(SubscriberBuffer)
            {
                SingleReader = true,
                FullMode = BoundedChannelFullMode.Wait,
            });
            var dropped = false;
            void Handler(RouterEvent e)
            {
                if (dropped || !live.Matches(e)) return;
                // Never block inside the ring's lock. If the buffer is full the reader is too slow:
                // close the feed instead of dropping, so the loss is visible as an ended stream.
                if (!queue.Writer.TryWrite(e))
                {
                    dropped = true;
                    queue.Writer.TryComplete();
                }
            }

            // Snapshot and subscribe are one atomic step: subscribing first would double-count the
            // events appended in between, replaying first would lose them. A full ring refuses, and the
            // refusal is a return value so the HTTP layer can answer 503 before it commits to SSE
            // headers; a reader that gets here anyway sees an empty feed rather than an exception.
            if (!ring.TrySubscribeReplay(sinceSeq, Handler, out var replayed))
            {
                queue.Writer.TryComplete();
                yield break;
            }
            try
            {
                foreach (var e in replayed)
                {
                    if (link.Token.IsCancellationRequested) break;
                    if (live.Matches(e)) yield return e;
                }

                while (true)
                {
                    bool more;
                    try { more = await queue.Reader.WaitToReadAsync(link.Token).ConfigureAwait(false); }
                    catch (OperationCanceledException) { break; }   // caller hung up, or router stopping
                    if (!more) break;
                    // Stop pulling as soon as the caller is gone: a reader that hung up must not be
                    // fed the rest of its buffer while the router keeps producing.
                    while (!link.Token.IsCancellationRequested && queue.Reader.TryRead(out var e)) yield return e;
                }
            }
            finally
            {
                ring.Unsubscribe(Handler);
                queue.Writer.TryComplete();
            }
        }
    }

    // ── dispatch loop ───────────────────────────────────────────────────────

    private readonly DispatchWake _dispatchWake = new();

    private void SignalDispatch() => _dispatchWake.Signal();
    internal void CommercialAuthorityChanged() => SignalDispatch();

    private enum DispatchResult { Dispatched, StateChanged, Parked }

    internal async Task DispatchLoop()
    {
        while (!_shutdownToken.IsCancellationRequested)
        {
            var revision = _dispatchWake.Revision;
            ReconcileConcurrency();
            if (DispatchRound() == DispatchResult.Dispatched) continue;

            ArmFairnessWake();
            BeforeDispatchParkForTests?.Invoke(false);
            var wake = _dispatchWake.Arm();
            BeforeDispatchParkForTests?.Invoke(true);
            if (_dispatchWake.Revision != revision) continue;
            AfterDispatchParkForTests?.Invoke(wake);
            try
            {
                await wake.WaitAsync(_shutdownToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }

    private static bool HasThreadCapacity(RouterThread thread) => thread.Inflight < thread.MaxInflight;

    private readonly record struct SwitchComparison(
        EngineRuntime Engine, EngineRuntime.DispatchObservation Observation, SwitchSampleKey Incumbent,
        long Timestamp, DateTimeOffset UtcNow, long PendingPriorityRevision, long? GroupRevision);

    private SwitchComparison? ReadSwitchComparison(ConfigurationGeneration generation, long pendingPriorityRevision)
    {
        if (_scheduler is not PrefixAwareScheduler || !generation.Settings.AutoSwitch || generation.Engines.Count != 1)
            return null;

        var engine = generation.Engines.Values.Single();
        lock (_gate)
        {
            if (HasToolOffer(engine)) return null;
            var revision = LocalGroup(engine.Name)?.Revision;
            var observation = engine.ReadDispatchObservation();
            if (observation.Inflight != 0 || !observation.HasCapacity ||
                engine.ReadVerifiedSwitchIncumbent(observation.Capability) is not { } incumbent)
                return null;

            return new SwitchComparison(engine, observation, incumbent, _clock.GetTimestamp(), _clock.GetUtcNow(),
                pendingPriorityRevision, revision);
        }
    }

    private enum DispatchAgePass { Any, Overdue, SwapOnly }

    private readonly record struct QueueRound(ModelQueue Queue, ModelQueueRound Snapshot);
    private readonly record struct Selection(int QueueIndex, QueuedRequest Request, SchedulerDecision Decision,
                                             long? PendingPriorityRevision = null, GroupOrder? GroupOrder = null,
                                             long? RankedGroupRevision = null)
    {
        internal string Model => Decision.ConcreteModel ?? Request.Ticket.Model;
    }
    private readonly record struct Blocker(string Reason, string? Scope = null, string? ToolContinuation = null,
                                           bool SkipCustomQueueHead = false);
    private readonly record struct RouteProbe(ServingProfile? Profile, LocalLifecycleGroup? Group, Blocker? Blocker,
                                              bool Drain = false, bool StartModelDrain = false, bool DrainMember = false,
                                              bool Replacement = false, bool IdleDrain = false);
    private readonly record struct PredecessorRoute(EngineRuntime.DispatchObservation Observation,
        LocalLifecycleGroup? Group, long GroupRevision, bool HasNamedUse, int InferenceUses)
    {
        internal bool IsCurrent(EngineRuntime engine) => engine.IsDispatchObservationCurrent(Observation) &&
            GroupRevision == (Group?.Revision ?? 0) && HasNamedUse == engine.HasNamedUse && InferenceUses == engine.InferenceUses;
    }
    private enum TakeResult { Taken, QueueChanged, RouteChanged, Ineligible, Terminal, Preparing, PreparationExhausted }
    private readonly record struct AdmissionTake(TakeResult Result, ExactTicketAdmission.Invocation? Invocation = null,
        string? TerminalCode = null, Action? StartPreparation = null, Blocker? FinalBlocker = null,
        DispatchPredecessor? Predecessor = null, ServingProfile? Profile = null);
    private readonly record struct PreparationOffer(Selection Selection, EngineRuntime Engine, ExactTicketAdmission.Claim Claim);
    private readonly record struct ManagedOffer(Selection Selection, EngineRuntime Engine, VerifiedDispatchTarget Recipe);

    // Existing fixtures step one admission transition without starting the background dispatcher.
    internal bool TryDispatchOnce() => DispatchRound(stopAfterTransition: true) != DispatchResult.Parked;
    internal bool TryDispatchRound() => DispatchRound() == DispatchResult.Dispatched;

    private DispatchResult DispatchRound(bool stopAfterTransition = false)
    {
        _admission?.ResumePendingOpeningOwnerPreparations();
        QueueRound[] round;
        ConfigurationGeneration generation;
        long pendingPriorityRevision;
        long capturedAt;
        List<OverdueCandidate>? overdue;
        GroupComparisonRound? groupComparisons;
        lock (_gate)
        {
            if (_closing) return DispatchResult.Parked;
            generation = CurrentGeneration;
            round = [.. _queues.Values
                .Select(static queue => new QueueRound(queue, queue.CaptureRound()))
                .OrderBy(static entry => entry.Snapshot.Depth)
                .ThenBy(static entry => entry.Queue.CreationOrdinal)];
            groupComparisons = OpenGroupComparisons(generation);
            PruneResidency(generation);
            MaintainToolContinuations(generation, round, groupComparisons);
            if (groupComparisons is not null) CaptureQueuedGroupComparisons(generation, round, groupComparisons);
            pendingPriorityRevision = _pendingPriorityRevision;
            capturedAt = _clock.GetTimestamp();
            overdue = CaptureOverdue(round, generation, capturedAt);
        }

        if (groupComparisons is not null)
            foreach (var diagnostic in groupComparisons.Diagnostics) _events.Append(diagnostic);

        var result = DispatchResult.Parked;
        if (overdue is not null)
        {
            foreach (var (index, request) in overdue)
            {
                if (_shutdownToken.IsCancellationRequested) return result;
                var through = index;
                var transition = DispatchQueueRequest(round, index, request, generation, comparison: null, ref through, agePass: DispatchAgePass.Overdue);
                if (transition == DispatchResult.Dispatched) result = DispatchResult.Dispatched;
                if (stopAfterTransition && transition is { } stopped && stopped != DispatchResult.Parked) return stopped;
            }
        }

        var threshold = FairnessThreshold(generation);
        var comparison = result == DispatchResult.Dispatched ? null : ReadSwitchComparison(generation, pendingPriorityRevision);
        for (var index = 0; index < round.Length; index++)
        {
            var through = index;
            foreach (var request in round[index].Snapshot.Requests)
            {
                if (_shutdownToken.IsCancellationRequested) return result;
                var agePass = overdue is not null && _clock.GetElapsedTime(request.EnqueuedAtTimestamp, capturedAt) >= threshold
                    ? DispatchAgePass.SwapOnly : DispatchAgePass.Any;
                if (DispatchQueueRequest(round, index, request, generation, comparison, ref through, groupComparisons, agePass) is not { } transition)
                    continue;
                if (transition == DispatchResult.Dispatched)
                {
                    result = transition;
                    comparison = null;
                    // A group reservation advances its revision. Start a fresh round before any
                    // competing route can claim a drain against the batch just admitted.
                    if (groupComparisons?.PlanCommitted == true) return result;
                }
                if (stopAfterTransition && transition != DispatchResult.Parked) return transition;
                if (_scheduler is not PrefixAwareScheduler) break;
                // The measured switch comparison already visited the rest of its single-resource cohort.
                if (through != index) break;
            }
            index = through;
        }
        return result;
    }

    private DispatchResult? DispatchQueueRequest(QueueRound[] round, int index, QueuedRequest request,
        ConfigurationGeneration generation, SwitchComparison? comparison, ref int through, GroupComparisonRound? groupComparisons = null,
        DispatchAgePass agePass = DispatchAgePass.Any)
    {
        if (request.Ticket.IsTerminal || _combinedCommercial && request.Ticket.PendingEnqueuePublication) return null;
        if (request.Ticket.OwnedPolicy is { } policy && _ownedPolicy?.IsCurrent(policy) != true)
        {
            if (ClaimQueuedEnd(request.Ticket, "policy_group_unavailable") == QueueEndClaim.Removed)
                SettleQueueEnd(request.Ticket, "policy_group_unavailable", null);
            return null;
        }
        if (ReadQueueEnd(request) is not null)
        {
            MaybeFailDeadline(request);
            return null;
        }
        if (request.PrivateOnly && NoPrivateRoute(generation, request.Ticket.Model, request.LogicalIntent))
        {
            if (ClaimQueuedEnd(request.Ticket, PrivateRouteUnavailableCode) == QueueEndClaim.Removed)
                SettleQueueEnd(request.Ticket, PrivateRouteUnavailableCode, null, PrivateRouteUnavailable().Message);
            return null;
        }
        if (TryFailHostedQueuedRequest(request, generation)) return null;
        var evaluation = new DispatchEvaluation(request);
        if (request.Ticket.CommercialPreparation is { } metered &&
            !ReferenceEquals(generation.Engines.GetValueOrDefault(metered.Engine.Name), metered.Engine))
        {
            if (ClaimQueuedEnd(request.Ticket, "commercial_spend_authority_unavailable") == QueueEndClaim.Removed)
                SettleQueueEnd(request.Ticket, "commercial_spend_authority_unavailable", null);
            return null;
        }
        if (request.Ticket.CommercialPreparation is not null) WithdrawRevokedCommercialPreparation(request);
        if (_directChat is EnrolledDirectChat && request.CommercialService is { Count: > 0 } &&
            !ReadModelRoutes(generation, request).Any(route =>
                route.Engine.CanServeModel(route.Model) &&
                (_combinedCommercial && request.Ticket.OwnedPolicy is { } enrolled
                    ? AllowsOwnedRoute(enrolled, route.Engine) : AllowsOwnedRoute(request.Ticket, route.Engine, route.Model))))
        {
            if (ClaimQueuedEnd(request.Ticket, "policy_route_denied") == QueueEndClaim.Removed)
                SettleQueueEnd(request.Ticket, "policy_route_denied", null);
            return null;
        }
        if (Volatile.Read(ref request.Ticket.PrivatePreparation) is { } privatePreparation)
        {
            if (!ReferenceEquals(generation.Engines.GetValueOrDefault(privatePreparation.Engine.Name), privatePreparation.Engine))
            {
                if (ClaimQueuedEnd(request.Ticket, "policy_route_denied") == QueueEndClaim.Removed)
                    SettleQueueEnd(request.Ticket, "policy_route_denied", null);
                return null;
            }
            if (!privatePreparation.Ready)
            {
                PublishPreparingWait(round[index].Queue, request, generation, privatePreparation.Engine);
                return null;
            }
        }
        if (!evaluation.HasThreadCapacity)
        {
            // This is the same request-scoped view used by ranking, including route policy.
            // A full thread never attempts to acquire an engine or group lease.
            var infos = BuildEngineInfos(request, generation, comparison, evaluation, inspectionOnly: true);
            evaluation.Routes = infos;
            evaluation.RecordUnevaluated(infos);
            PublishDispatchWait(round[index].Queue, request,
                new("thread_concurrency_limit", request.Thread.DisplayId ?? request.Ticket.ThreadId), evaluation, generation);
            return null;
        }

        if (!PrepareAutomaticFit(request, round[index].Queue, generation)) return null;
        return DispatchCandidate(round, index, request, generation, comparison, evaluation, ref through, groupComparisons, agePass);
    }

    private DispatchResult? DispatchCandidate(QueueRound[] round, int index, QueuedRequest request,
                                              ConfigurationGeneration generation, SwitchComparison? comparison, DispatchEvaluation evaluation, ref int through,
                                              GroupComparisonRound? groupComparisons, DispatchAgePass agePass)
    {
        var infos = BuildEngineInfos(request, generation, comparison, evaluation);
        evaluation.Routes = infos;
        var routes = _scheduler is PrefixAwareScheduler ? PrefixAwareScheduler.RankRoutes(request, infos, generation.Settings) : null;
        SchedulerDecision? custom = null;
        EngineRuntimeInfo? customRoute = null;
        if (routes is null)
        {
            var selectable = Array.Exists(infos, static route => route.TuningBlocked)
                ? infos.Where(static route => !route.TuningBlocked).ToArray() : infos;
            custom = _scheduler.SelectNext(request, new SchedulerView(selectable, _clock.GetUtcNow()), generation.Settings);
            if (custom.Engine is { } name)
            {
                customRoute = ResolveSchedulerRoute(selectable, name, custom.ConcreteModel, request.Ticket.Model);
                if (customRoute is null)
                {
                    const string code = "scheduler_invalid_selection";
                    lock (_gate)
                    {
                        if (!ReferenceEquals(generation, CurrentGeneration)) return DispatchResult.StateChanged;
                        if (ReadQueueEnd(request) is not null || ClaimQueuedEnd(request.Ticket, code) != QueueEndClaim.Removed)
                            return DispatchResult.Parked;
                    }
                    SettleQueueEnd(request.Ticket, code, request.QueueTime,
                        "the scheduler selected an unavailable or ambiguous model placement");
                    return DispatchResult.StateChanged;
                }
                custom = custom with { Engine = customRoute.Name, ConcreteModel = customRoute.ConcreteModel };
            }
        }
        if (custom is { Engine: null })
        {
            evaluation.RecordUnevaluated(infos);
            if (ReadQueueEnd(request) is not null) MaybeFailDeadline(request);
            else PublishDispatchWait(round[index].Queue, request, new("scheduler_wait", "scheduler"), evaluation, generation);
            return DispatchResult.Parked;
        }

        Blocker? blocker = null;
        Blocker? advisoryBlocker = null;
        var routeChanged = false;
        var ownedPreparationExhausted = false;
        var routePreparing = false;
        List<PreparationOffer>? preparations = null;
        PreparationOffer? blockedPreparation = null;
        List<ManagedOffer>? activations = null;
        EngineRuntime? newlyPreparing = null;
        (Selection Selection, EngineRuntime Engine, RouteProbe Probe, EngineRuntime.DispatchObservation Observation,
            long Revision, bool Compared, EngineRuntimeInfo Info)? drain = null;
        // Forwarding-only catalog entries preserve the existing typed switch refusal when no
        // candidate can serve or activate. They must not displace an actual route awaiting capacity.
        var refuseCold = _admission is not null && _hostManager is null || routes is null || routes.TrueForAll(route => route.Target.SwitchRequired &&
            !HasLifecycleRoute(generation.Engines[route.Engine.Name], route.Decision.ConcreteModel ?? request.Ticket.Model));
        var numericHasReadyRoute = request.Request.Options?.NumericContextMinimum is not null &&
            routes?.Exists(static route => !route.Target.SwitchRequired) == true;
        var routeCount = routes?.Count ?? 1;
        var routesConsidered = routeCount;
        var spendRefusals = 0;
        for (var routeIndex = 0; routeIndex < routeCount; routeIndex++)
        {
            var decision = routes is null ? custom! : routes[routeIndex].Decision;
            var selection = new Selection(index, request, decision);
            var modelSwap = IsLocalModelSwap(generation.Engines[decision.Engine!], selection.Model);
            if (agePass == DispatchAgePass.Overdue && modelSwap || agePass == DispatchAgePass.SwapOnly && !modelSwap)
            {
                routesConsidered--;
                continue;
            }
            var measuredGroup = groupComparisons is { Orders.Count: > 0 } && decision.Engine is { } selectedEngine &&
                LocalGroup(selectedEngine) is { } selectedGroup && groupComparisons.Orders.GetValueOrDefault(selectedGroup) is { } order &&
                GroupOrderIsCurrent(order);
            var compared = comparison is not null && !measuredGroup && decision.SwitchRequired && (modelSwap || !IsFairnessOverdue(request));
            if (comparison is { } cost && compared)
                selection = OrderEligibleSwitches(round, ref through, selection, cost, generation) with
                {
                    PendingPriorityRevision = cost.PendingPriorityRevision,
                    RankedGroupRevision = cost.GroupRevision,
                };

            var candidate = selection.Request;
            var engine = generation.Engines[selection.Decision.Engine!];
            var info = customRoute ?? routes![routeIndex].Engine;
            var model = selection.Model;
            if (numericHasReadyRoute && selection.Decision.SwitchRequired)
            {
                evaluation.Record(info, "skipped", new("context_fit_resident_preferred", engine.Name));
                continue;
            }
            if (!refuseCold && selection.Decision.SwitchRequired && !HasLifecycleRoute(engine, model))
            {
                var noLifecycle = new Blocker("engine_lifecycle_unavailable", engine.Name);
                blocker ??= noLifecycle;
                if (info.WaitEvidence is not null) advisoryBlocker ??= noLifecycle;
                evaluation.Record(info, "blocked", noLifecycle);
                continue;
            }
            var observed = comparison?.Observation ?? info.DispatchObservation;
            RouteProbe probe;
            long groupRevision;
            lock (_gate)
            {
                groupRevision = LocalGroup(engine.Name)?.Revision ?? 0;
                probe = ProbeRoute(candidate, engine, selection.Decision, observed, generation);
                if (groupComparisons is { Orders.Count: > 0 } && !compared && ReferenceEquals(generation, CurrentGeneration))
                {
                    probe = ApplyGroupOrdering(selection, engine, probe, groupComparisons, out var groupOrder);
                    selection = selection with { GroupOrder = groupOrder };
                }
                if (_toolContinuationDomains is { Count: > 0 } && ReferenceEquals(generation, CurrentGeneration) &&
                    IsPendingAndThreadAdmissible(candidate))
                    probe = ApplyToolContinuation(candidate, engine, model, selection.Decision.SwitchRequired,
                        generation, probe, out _, out _);
            }
            if (probe.Blocker is { } unavailable)
            {
                blocker ??= unavailable;
                if (info.WaitEvidence is not null) advisoryBlocker ??= unavailable;
                if (IsCommercialSpendRefusal(unavailable.Reason)) spendRefusals++;
                evaluation.Record(info, "blocked", unavailable);
                if (probe.Drain) drain ??= (selection, engine, probe, observed, groupRevision, compared, info);
                continue;
            }

            if (selection.Decision.SwitchRequired && _hostManager?.Owns(engine.Name) == true)
            {
                var tier = probe.Profile?.Name ?? engine.DefaultServingTier(model);
                var recipe = tier is null ? null : _hostManager.Recipe(engine.Name, model, tier);
                if (recipe is not null) (activations ??= []).Add(new(selection, engine, recipe));
                var waiting = new Blocker("lifecycle_group_waiting", _hostManager.Scope(engine.Name));
                blocker ??= waiting;
                if (info.WaitEvidence is not null) advisoryBlocker ??= waiting;
                evaluation.Record(info, recipe is null ? "blocked" : "activation_required", waiting);
                continue;
            }

            var requiredWindow = EngineRuntime.RequiredWindow(probe.Profile, candidate.ExplicitContextMinimum);
            if (candidate.AutomaticFit is not null &&
                ReadAutomaticFit(candidate, engine, observed.Capability, generation) is { } fitted)
                requiredWindow = fitted.Required;
            var preference = ReadPreferredProfile(candidate, engine, observed.Capability, model);
            if (preference is not null) requiredWindow = Math.Max(requiredWindow, candidate.RequiredContextTokens);
            var needsCurrentObservation = !UsesExactAdmission(engine) && routes is not null || comparison is not null || requiredWindow > 0 ||
                selection.Decision.TargetProfile is not null || preference is not null ||
                (candidate.RequiredContextTokens > 0 && engine.ProfilesForModel(model).Count > 0);
            EngineRuntime.DispatchObservation? expected = needsCurrentObservation ? observed : null;
            var take = TryAdmit(round, index, selection, engine, expected, requiredWindow, compared, generation,
                info.ManagedResident,
                ref preparations, ref blockedPreparation);
            if (take.Result == TakeResult.Taken)
            {
                if (selection.GroupOrder is not null) groupComparisons!.PlanCommitted = true;
                var proof = selection.Decision.SwitchRequired ? null : observed.Capability.SwitchProof;
                StartSelected(candidate, engine, generation.Settings, selection.Decision.SwitchRequired, take.Profile, proof,
                    take.Invocation, blocker is { } skipped ? FormatBlocker(skipped) : null);
                return DispatchResult.Dispatched;
            }
            if (take.Result == TakeResult.Terminal)
            {
                SettleQueueEnd(candidate.Ticket, take.TerminalCode!, candidate.QueueTime);
                return DispatchResult.Parked;
            }
            if (take.Result == TakeResult.QueueChanged) return DispatchResult.StateChanged;
            if (take.Result == TakeResult.Preparing)
            {
                routePreparing = true;
                take.StartPreparation?.Invoke();
                if (take.FinalBlocker?.Reason is null or "route_preparing" && ReferenceEquals(request, candidate))
                    newlyPreparing = engine;
                var preparing = take.FinalBlocker ?? new Blocker("route_preparing", _hostManager?.Scope(engine.Name) ?? engine.Name);
                blocker ??= preparing;
                if (info.WaitEvidence is not null) advisoryBlocker ??= preparing;
                evaluation.Record(info, "blocked", preparing);
                continue;
            }
            if (take.Result == TakeResult.PreparationExhausted)
            {
                ownedPreparationExhausted = true;
                continue;
            }
            routeChanged |= take.Result == TakeResult.RouteChanged;
            var wait = take.FinalBlocker ?? new Blocker(take.Result == TakeResult.RouteChanged ? "route_changed" : "route_admission_wait", engine.Name);
            if (IsCommercialSpendRefusal(wait.Reason)) spendRefusals++;
            blocker ??= wait;
            if (info.WaitEvidence is not null) advisoryBlocker ??= wait;
            evaluation.Record(info, take.Result == TakeResult.RouteChanged ? "not_evaluated" : "blocked", wait, take.Predecessor);
        }
        if (routeCount > 0 && routesConsidered == 0) return DispatchResult.Parked;
        evaluation.RecordUnevaluated(infos);

        if (routeCount > 0 && spendRefusals == routeCount && blocker is { } denial &&
            ClaimQueuedEnd(request.Ticket, denial.Reason) == QueueEndClaim.Removed)
        {
            SettleQueueEnd(request.Ticket, denial.Reason, null);
            return DispatchResult.Parked;
        }

        if (routesConsidered == routeCount && ownedPreparationExhausted && !routePreparing && !routeChanged &&
            ClaimQueuedEnd(request.Ticket, "policy_route_denied") == QueueEndClaim.Removed)
        {
            SettleQueueEnd(request.Ticket, "policy_route_denied", null);
            return DispatchResult.Parked;
        }

        bool StartExact(PreparationOffer offer)
        {
            if (!StartExactPreparation(round[offer.Selection.QueueIndex].Queue, offer, generation)) return false;
            if (ReferenceEquals(request, offer.Selection.Request)) newlyPreparing = offer.Engine;
            return true;
        }
        bool StartActivation(ManagedOffer offer)
        {
            if (!StartManagedActivation(round[offer.Selection.QueueIndex].Queue, offer, generation)) return false;
            if (ReferenceEquals(request, offer.Selection.Request)) newlyPreparing = offer.Engine;
            return true;
        }

        var started = preparations?.Exists(StartExact) == true;
        if (!started) started = activations?.Exists(StartActivation) == true;
        if (!started && blockedPreparation is { } blocked) started = StartExact(blocked);
        if (!started && drain is { } pending)
        {
            var selection = pending.Selection;
            if (pending.Compared) BeforeCostCommitForTests?.Invoke();
            BeforeLocalDrainGrantForTests?.Invoke(selection.Request.Ticket);
            var grant = TryStartLocalDrain(round, index, selection, pending.Engine, pending.Probe,
                pending.Observation, pending.Revision, generation, evaluation);
            if (grant.Blocker is { } held)
            {
                advisoryBlocker = held;
                evaluation.ReplaceBlocker(pending.Info, held);
            }
            if (grant.RouteChanged) return DispatchResult.StateChanged;
            if (grant.Group is { } owned)
            {
                advisoryBlocker = new("lifecycle_group_draining", owned.Name);
                // An idle intent may transition immediately into the same ticket's exact take.
                // A physical drain, a resident predecessor or a tool hold still parks the intent.
                if (grant.Idle && !UsesExactAdmission(pending.Engine) &&
                    OwnedPreparedFor(selection.Request.Ticket, pending.Engine, selection.Model))
                {
                    if (selection.GroupOrder is { } grantedOrder)
                        selection = selection with { GroupOrder = grantedOrder with { GroupRevision = pending.Revision + 1 } };
                    if (selection.RankedGroupRevision is not null)
                        selection = selection with { RankedGroupRevision = pending.Revision + 1 };
                    var take = TryAdmit(round, index, selection, pending.Engine, pending.Observation, requiredWindow: 0,
                        compared: false, generation, pending.Info.ManagedResident, ref preparations, ref blockedPreparation);
                    if (take.Result == TakeResult.Taken)
                    {
                        if (selection.GroupOrder is not null) groupComparisons!.PlanCommitted = true;
                        StartSelected(selection.Request, pending.Engine, generation.Settings, selection.Decision.SwitchRequired,
                            take.Profile, servingProof: null, take.Invocation, routingReason: null);
                        return DispatchResult.Dispatched;
                    }
                    if (take.Result == TakeResult.Terminal)
                        SettleQueueEnd(selection.Request.Ticket, take.TerminalCode!, selection.Request.QueueTime);
                }
            }
        }
        if (ReadQueueEnd(request) is not null) MaybeFailDeadline(request);
        else if (!routeChanged && through == index &&
            (newlyPreparing is null || !PublishPreparingWait(round[index].Queue, request, generation, newlyPreparing)))
            PublishDispatchWait(round[index].Queue, request, advisoryBlocker ?? DescribeUnavailable(infos, request), evaluation, generation);
        // A replacement held at the grant boundary or a peer excluded by the cutoff
        // must leave the rest of the queue visible to a custom scheduler.
        if (!routeChanged && (advisoryBlocker ?? blocker) is { Reason: "resident_chain_open" } or
            { Reason: "lifecycle_group_reserved", ToolContinuation: "resident_chain_open" } or { SkipCustomQueueHead: true })
            return null;
        return routeChanged ? DispatchResult.StateChanged : DispatchResult.Parked;
    }

    private static EngineRuntimeInfo? ResolveSchedulerRoute(EngineRuntimeInfo[] selectable, string engine, string? variant, string model)
    {
        EngineRuntimeInfo? selected = null;
        foreach (var route in selectable)
        {
            if (!route.Name.Equals(engine, StringComparison.OrdinalIgnoreCase) ||
                variant is not null && variant != (route.ConcreteModel ?? model)) continue;
            if (selected is not null) return null;
            selected = route;
        }
        return selected;
    }

    private AdmissionTake TryAdmit(QueueRound[] round, int index, Selection selection, EngineRuntime engine,
                                   EngineRuntime.DispatchObservation? expected, long requiredWindow, bool compared,
                                   ConfigurationGeneration generation, VerifiedDispatchResident? rankedResident,
                                   ref List<PreparationOffer>? preparations,
                                   ref PreparationOffer? blockedPreparation)
    {
        var candidate = selection.Request;
        if (!OwnedPreparedFor(candidate.Ticket, engine, selection.Model))
            return PrepareOwnedDispatch(round[selection.QueueIndex].Queue, candidate, engine, selection.Model, generation);
        if (!UsesExactAdmission(engine))
        {
            if (compared) BeforeCostCommitForTests?.Invoke();
            BeforeAdmissionCommitForTests?.Invoke(candidate.Ticket);
            if (_hostManager is { } manager)
            {
                lock (manager.Admission.Gate)
                {
                    if (manager.Admission.HasOutstanding(candidate.Ticket)) return new(TakeResult.Ineligible);
                    return TryTake(round, index, selection, engine, expected, requiredWindow, claim: null, generation);
                }
            }
            return TryTake(round, index, selection, engine, expected, requiredWindow, claim: null, generation);
        }

        var admission = _admission!;

        var route = CaptureAdmissionRoute(engine, selection.Model, selection.Decision.TargetProfile);
        if (admission.Capture(candidate, route, selection.Decision.SwitchRequired, candidate.ExplicitContextMinimum) is not { } claim)
            return new(TakeResult.Ineligible);
        if (_hostManager?.Owns(engine.Name) == true && !ReferenceEquals(rankedResident, claim.Resident))
            return new(TakeResult.RouteChanged);
        if (compared) BeforeCostCommitForTests?.Invoke();
        if (ReadQueueEnd(candidate) is not null)
        {
            MaybeFailDeadline(candidate);
            return new(TakeResult.Ineligible);
        }

        lock (admission.Gate)
        {
            var observed = expected ?? engine.ReadDispatchObservation();
            if (claim.Resident is not null &&
                (!admission.IsOpen(claim) || !VerifiedCapacityFits(claim, observed.Capability, requiredWindow) ||
                 !admission.CanTake(claim, engine.ReadDispatchObservation())))
                return new(TakeResult.Ineligible);
            if (!admission.IsPrepared(claim) || !admission.IsOpen(claim))
            {
                var canStart = admission.CanStartPreparation(claim);
                if (canStart && generation.Engines.Count > 1 && _scheduler is PrefixAwareScheduler)
                {
                    var queue = round[selection.QueueIndex].Queue;
                    lock (_gate)
                    lock (queue.Gate)
                        canStart = IsPreparationCandidate(queue, selection, engine, generation);
                }
                var offer = new PreparationOffer(selection, engine, claim);
                if (canStart) (preparations ??= []).Add(offer);
                else if (_hostManager is null) blockedPreparation ??= offer;
                var waiting = admission.HasMatchingPreparation(claim) ? "route_preparing" : "route_preparation_wait";
                return new(TakeResult.Preparing, FinalBlocker: new(waiting, _hostManager?.Scope(engine.Name) ?? engine.Name));
            }
        }

        BeforeAdmissionCommitForTests?.Invoke(candidate.Ticket);
        lock (admission.Gate)
            return TryTake(round, index, selection, engine, expected, requiredWindow, claim, generation);

    }

    private bool StartExactPreparation(ModelQueue queue, PreparationOffer offer, ConfigurationGeneration generation)
    {
        var admission = _admission!;
        var candidate = offer.Selection.Request;
        BeforeAdmissionPreparationForTests?.Invoke(candidate.Ticket);
        Action? work;
        lock (admission.Gate)
        lock (_gate)
        lock (_commercialCapacity?.Gate ?? _gate)
        {
            Dictionary<EngineRuntime, PredecessorRoute>? routes = null;
            if (HasFairnessPredecessor(candidate, offer.Engine, offer.Selection.Model, generation, FairnessCommit.Preparation,
                _clock.GetTimestamp(), ref routes, out var fairness)) return false;
            lock (queue.Gate)
                work = IsPreparationCandidate(queue, offer.Selection, offer.Engine, generation) && PredecessorRoutesAreCurrent(routes) &&
                    FairnessFenceIsCurrent(fairness, candidate.Ticket) ? admission.ReservePreparationWork(offer.Claim) : null;
        }
        if (work is null) return false;
        work();
        return true;
    }

    private bool IsPreparationCandidate(ModelQueue queue, Selection selection, EngineRuntime engine, ConfigurationGeneration generation)
    {
        var candidate = selection.Request;
        return IsCurrentQueue(queue, candidate, generation) && IsCurrentPriorityComparison(selection) &&
            IsPendingAndThreadAdmissible(candidate) && queue.FindExactTakeIndexUnderGate(candidate, IsFairnessOverdue(candidate) ? null : earlier =>
                _scheduler is PrefixAwareScheduler ? ExactPredecessorCompetes(earlier, candidate, engine, generation)
                    : IsPendingAndThreadAdmissible(earlier)) >= 0;
    }

    private bool StartManagedActivation(ModelQueue queue, ManagedOffer offer, ConfigurationGeneration generation)
    {
        var manager = _hostManager!;
        var candidate = offer.Selection.Request;
        InProcessHostManager.Transition? accepted;
        lock (manager.Admission.Gate)
        lock (_gate)
        lock (_commercialCapacity?.Gate ?? _gate)
        {
            if (!IsCurrentQueue(queue, candidate, generation) || !IsCurrentPriorityComparison(offer.Selection) ||
                !IsPendingAndThreadAdmissible(candidate) || !AllowsOwnedRoute(candidate.Ticket, offer.Engine, offer.Selection.Model) ||
                candidate.Ticket.ExecCts is not { } execution) return false;
            if (_scheduler is PrefixAwareScheduler && PrefixAwareScheduler.DescribeTarget(candidate,
                ReadRouteFit(candidate, offer.Engine, offer.Engine.ReadDispatchObservation(), offer.Selection.Model), generation.Settings) !=
                new PrefixAwareScheduler.Target(SwitchRequired: true, offer.Recipe.Tier)) return false;
            Dictionary<EngineRuntime, PredecessorRoute>? routes = null;
            if (HasFairnessPredecessor(candidate, offer.Engine, offer.Selection.Model, generation, FairnessCommit.Activation,
                _clock.GetTimestamp(), ref routes, out var fairness)) return false;
            lock (queue.Gate)
            {
                if (queue.FindExactTakeIndexUnderGate(candidate, IsFairnessOverdue(candidate) ? null :
                        earlier => ExactPredecessorCompetes(earlier, candidate, offer.Engine, generation)) < 0 ||
                    !PredecessorRoutesAreCurrent(routes) || !FairnessFenceIsCurrent(fairness, candidate.Ticket)) return false;
                accepted = manager.TryAccept(offer.Engine.Name, offer.Selection.Model, offer.Recipe.Tier, candidate.Ticket,
                    execution.Token, offer.Recipe, candidate.Request);
            }
        }
        if (accepted is null) return false;
        _ = CompleteManagedActivationAsync(manager, accepted, candidate);
        return true;
    }

    private async Task CompleteManagedActivationAsync(InProcessHostManager manager, InProcessHostManager.Transition accepted,
        QueuedRequest candidate)
    {
        // Only the admitted operation may mutate. Keep the priority queue entry until an
        // exact verified send can remove it, or the same admission settles its failure.
        if (await ExecuteManagedActivationAsync(manager, accepted).ConfigureAwait(false)) return;
        if (ReadQueueEnd(candidate) is not null)
        {
            MaybeFailDeadline(candidate);
            return;
        }

        if (ClaimQueuedEnd(candidate.Ticket, "switch_failed") != QueueEndClaim.Removed) return;
        SettleQueueEnd(candidate.Ticket, "switch_failed", null, accepted.Cut?.DrainUnproven == true
            ? "The exact incumbent has no current retirement proof. Retry after its physical exchanges retire."
            : null);
        SignalDispatch();
    }

    private static async Task<bool> ExecuteManagedActivationAsync(InProcessHostManager manager, InProcessHostManager.Transition accepted)
    {
        try { return (await manager.ExecuteAsync(accepted).ConfigureAwait(false)).IsReady; }
        catch (Exception) { return false; }
    }

    private AdmissionTake TryTake(QueueRound[] round, int prefix, Selection selection, EngineRuntime engine,
                                  EngineRuntime.DispatchObservation? expected, long requiredWindow,
                                  ExactTicketAdmission.Claim? claim, ConfigurationGeneration generation)
    {
        var candidate = selection.Request;
        var model = selection.Model;
        var queue = round[selection.QueueIndex].Queue;
        lock (_gate)
        lock (_commercialCapacity?.Gate ?? _gate)
        {
            if (_closing || _shutdownToken.IsCancellationRequested) return new(TakeResult.Ineligible);
            if (!IsCurrentQueue(queue, candidate, generation) || !IsCurrentPriorityComparison(selection))
                return new(TakeResult.QueueChanged);
            if (!AllowsOwnedRoute(candidate.Ticket, engine, model) || !OwnedPreparedFor(candidate.Ticket, engine, model))
                return new(TakeResult.Ineligible);
            if (selection.GroupOrder is { } order && (!order.Cohort.TryGetValue(candidate, out var item) ||
                !GroupWinnerCanProgress(order, candidate, item.Route, engine, engine.ReadDispatchObservation(),
                    completingBatch: order.BatchOwner is not null)))
            {
                // An earlier competitor may already have deferred to this placement.
                SignalDispatch();
                return new(TakeResult.RouteChanged);
            }
            var now = _clock.GetTimestamp();
            Dictionary<EngineRuntime, PredecessorRoute>? predecessorRoutes = null;
            FairnessFence fairness = default;
            if (IsPendingAndThreadAdmissible(candidate) && HasFairnessPredecessor(candidate, engine, model, generation,
                FairnessCommit.Admission, now, ref predecessorRoutes, out fairness, claim))
                return new(TakeResult.Ineligible, FinalBlocker: new("fairness_predecessor", engine.Name));
            var overdue = IsFairnessOverdue(candidate, engine, model);
            var selectedGroup = LocalGroup(engine.Name);
            var groupRevision = selectedGroup?.Revision;
            var resourceAware = _scheduler is PrefixAwareScheduler && claim is null;
            ToolContinuationOffer? preferredTurn = null;
            ToolContinuationOffer? supersededTurn = null;
            if (resourceAware && _toolContinuationDomains is { Count: > 0 } && IsPendingAndThreadAdmissible(candidate))
            {
                var observed = engine.ReadDispatchObservation();
                var baseline = ProbeRoute(candidate, engine, selection.Decision, observed, generation);
                var toolRoute = ApplyToolContinuation(candidate, engine, model, selection.Decision.SwitchRequired,
                    generation, baseline, out preferredTurn, out supersededTurn);
                if (baseline.Blocker is null && toolRoute.Blocker is { } held)
                    return new(TakeResult.Ineligible, FinalBlocker: held);
            }
            QueuedRequest? predecessor = null;
            bool Competes(QueuedRequest earlier)
            {
                if (selection.GroupOrder?.DefersPredecessor(candidate, earlier) == true) return false;
                var competes = _scheduler is not PrefixAwareScheduler
                    ? CustomPredecessorCompetes(earlier)
                    : claim is null ? CanCompeteFor(earlier, candidate, engine, model, generation, ref predecessorRoutes, preferredTurn: preferredTurn)
                    : ExactPredecessorCompetes(earlier, candidate, engine, generation);
                if (competes) predecessor = earlier;
                return competes;
            }
            bool CustomPredecessorCompetes(QueuedRequest earlier)
            {
                if (!IsPendingAndThreadAdmissible(earlier) || earlier.AutomaticFit is not null &&
                    ReadAutomaticFit(earlier, engine, engine.Capability, generation) is null) return false;
                if (selectedGroup is null) return true;
                var acceptedReplacement = selection.Decision.SwitchRequired &&
                    ReferenceEquals(ReadAcceptedResidencyReplacement(selectedGroup), candidate.Ticket);
                if (!acceptedReplacement)
                {
                    if (!selectedGroup.IsResident(engine.Name, model)) return true;
                    if (!selection.Decision.SwitchRequired) return CanUseContestedResident(selectedGroup, earlier, engine, model);
                    if (!ReferenceEquals(ReadResidencyContestReplacement(selectedGroup), candidate.Ticket) ||
                        CanUseContestedResident(selectedGroup, earlier, engine, model)) return true;
                }

                // An eligible placement outside this cutoff or drain can still
                // retain the predecessor's turn when it needs the same resource.
                return CanCompeteFor(earlier, candidate, engine, model, generation, ref predecessorRoutes, includeDrain: true);
            }
            AdmissionTake RefusedByPredecessor()
            {
                if (predecessor is not { } earlier || !_queues.TryGetValue(earlier.Ticket.Model, out var before))
                    return new(TakeResult.Ineligible);
                var witness = new DispatchPredecessor(before, new(earlier), earlier.PriorityNode, earlier.Thread.AdviceRevision,
                    before.Depth, queue.Depth, ReadRouteEvidence(earlier, generation, fullThread: false));
                return new(TakeResult.Ineligible, Predecessor: witness);
            }

            // The outer order is captured. Order within each still-live queue is current, including
            // a newly published, higher-ranked request. Never acquire two model-queue gates together.
            if (!overdue && (resourceAware || claim is not null && _hostManager is not null) &&
                HasEarlierQueueCompetitor(round, prefix, Competes))
                return RefusedByPredecessor();
            lock (queue.Gate)
            {
                if (!queue.Contains(candidate)) return new(TakeResult.QueueChanged);
                var terminal = ReadQueueEnd(candidate);
                var index = queue.FindExactTakeIndexUnderGate(candidate, overdue ? null : Competes);
                if (index < 0) return RefusedByPredecessor();
                if (terminal is not null) return RemoveTerminalCandidate(queue, index, candidate, terminal);
                if (!HasThreadCapacity(candidate.Thread)) return new(TakeResult.Ineligible);
                var observation = engine.ReadDispatchObservation();
                if (claim is { } stamped && (!observation.HasCapacity || !CanTakePrepared(stamped, engine, observation, requiredWindow)))
                    return new(TakeResult.Ineligible);
                if (expected is { } original && !engine.IsDispatchObservationCurrent(original))
                    return new(TakeResult.RouteChanged);
                var probe = ProbeRoute(candidate, engine, selection.Decision, observation, generation, selection.GroupOrder);
                if (probe.Blocker is { } unavailable) return new(TakeResult.Ineligible, FinalBlocker: unavailable);
                var fitted = candidate.AutomaticFit is null ? null : ReadAutomaticFit(candidate, engine, observation.Capability, generation);
                if (candidate.AutomaticFit is not null && fitted is null) return new(TakeResult.RouteChanged);

                AfterPredecessorProbeForTests?.Invoke();
                if ((resourceAware || probe.Group is not null) && !engine.IsDispatchObservationCurrent(observation) ||
                    !PredecessorRoutesAreCurrent(predecessorRoutes))
                    return new(TakeResult.RouteChanged);

                var preferred = ReadPreferredProfile(candidate, engine, observation.Capability, model);
                var exact = candidate.Request.Options?.Profile is not null;
                var named = exact || preferred is not null;
                var preferredCold = preferred is not null && selection.Decision.SwitchRequired && probe.Profile is { } cold &&
                    cold.Name == preferred && engine.SupportsNamedProfile(model, cold) ? cold : null;
                // A fallback cold launch uses the ordinary switch path, which waits for all named uses.
                // Its own named reservation starts with the physical forward so it cannot wait on itself.
                var reserveProfile = exact || preferred is not null && (!selection.Decision.SwitchRequired || preferredCold is not null);
                var takenAt = _clock.GetTimestamp();
                if (!FairnessFenceIsCurrent(fairness, takenAt) || !GroupOrderIsCurrent(selection.GroupOrder))
                    return new(TakeResult.RouteChanged);
                if (probe.Group is { } takingGroup && takingGroup.Revision != groupRevision)
                    return new(TakeResult.RouteChanged);
                if (probe.Replacement && probe.Group is { } incumbent &&
                    RejectResidencyReplacement(incumbent, candidate, takenAt))
                    return new(TakeResult.Ineligible, FinalBlocker: new("resident_chain_open", incumbent.Name));
                if (reserveProfile && (expected is not { } current || !engine.TryReserveNamedUse(current)))
                    return new(TakeResult.RouteChanged);

                if (!ReferenceEquals(candidate.Ticket.LocalDrain, probe.Group)) RetireLocalDrain(candidate.Ticket);
                if (probe.Group is { } local)
                {
                    var lease = local.TryReserve(candidate, engine, probe.Profile, selection.Decision.SwitchRequired,
                        new OwnerSwitchBudget(_clock, takenAt, generation.Settings.Scheduler.SwitchWaitTimeoutMs), groupRevision!.Value, model, probe.DrainMember);
                    if (lease is null)
                    {
                        if (reserveProfile) engine.ReleaseNamedUse();
                        return new(local.Revision == groupRevision ? TakeResult.Ineligible : TakeResult.RouteChanged);
                    }
                    candidate.LocalLease = lease;
                }
                if (engine.DirectChat is { } provider)
                {
                    if (_commercialSpend is not null)
                    {
                        RetireOwnedPreparation(candidate.Ticket, queued: true);
                        if (candidate.Ticket.CommercialPreparation is not { Prepared: not null } prepared)
                            return StartCommercialPreparation(candidate, engine, provider, model);
                        candidate.CommercialAttempt = prepared.Reservation.Attempt;
                    }
                    else
                    {
                        var attempt = _commercialCapacity!.TryReserve(provider, provider.Models[model], candidate.Ticket);
                        if (attempt is null) return new(TakeResult.Ineligible);
                        candidate.CommercialAttempt = attempt;
                    }
                }

                var dispatchRevision = _dispatchWake.Revision;
                BeforeQueueTakeForTests?.Invoke(candidate.Ticket);
                if (ReadQueueEnd(candidate) is { } end)
                {
                    // These use reservations have never started. Prepared commercial or exact
                    // attempts keep their existing retirement paths in SettleQueueEnd.
                    if (reserveProfile) engine.ReleaseNamedUse();
                    candidate.LocalLease?.Release();
                    candidate.LocalLease = null;
                    if (_commercialSpend is null) candidate.CommercialAttempt?.Finish(upstreamRetired: false);
                    candidate.CommercialAttempt = null;
                    return RemoveTerminalCandidate(queue, index, candidate, end);
                }
                if (preferredTurn is { } turn && (!ReferenceEquals(turn, ReadToolOffer(engine, candidate.Thread)) ||
                    dispatchRevision != _dispatchWake.Revision || !IsCurrentQueue(queue, candidate, generation)))
                {
                    if (reserveProfile) engine.ReleaseNamedUse();
                    candidate.LocalLease?.Release();
                    candidate.LocalLease = null;
                    return new(TakeResult.RouteChanged);
                }
                // With no earlier use reservation, queue removal is the first commitment.
                if (fairness.NextEnqueue is not null && !reserveProfile && candidate.LocalLease is null &&
                    candidate.CommercialAttempt is null && !FairnessFenceIsCurrent(fairness, _clock.GetTimestamp()))
                    return new(TakeResult.RouteChanged);
                if ((preferredTurn ?? supersededTurn) is { } used &&
                    _toolContinuationDomains?.GetValueOrDefault(used.Domain) is { } domain &&
                    ReferenceEquals(domain.Offers.GetValueOrDefault(used.Thread), used))
                {
                    if (preferredTurn is not null) candidate.ToolChainOrigin = used.ChainOrigin;
                    EndToolOffer(domain, used, _clock.GetTimestamp(), claimed: preferredTurn is not null);
                }
                RemoveDispatchCandidate(queue, index, candidate);
                candidate.SelectedFit = fitted;
                if (_physicalTiming is not null) candidate.MeasurementCompatibility = generation.Settings.Scheduler.MeasurementCompatibility;
                if (candidate.LogicalIntent is not null) candidate.Ticket.SelectedModel = model;

                candidate.UsesPreferredProfile = preferred is not null;
                candidate.PreferredColdTarget = preferredCold;
                candidate.ReservedProfileUse = reserveProfile;
                var invocation = claim is { } admittedClaim ? _admission!.Authorize(admittedClaim, engine) : null;
                candidate.ReservedSwitch = selection.Decision.SwitchRequired;
                if (named || candidate.ReservedSwitch)
                {
                    var uses = _profileUsers.GetValueOrDefault(engine);
                    _profileUsers[engine] = (uses.Named + (named ? 1 : 0), uses.Switching + (candidate.ReservedSwitch ? 1 : 0));
                }
                KeepMeasuredBatch(selection.GroupOrder, candidate);
                TrackToolContinuationDispatch(candidate, engine, generation);
                if (probe.Group is { } residencyGroup)
                    NoteResidencyDispatch(candidate, engine, model, generation, residencyGroup, preferredTurn is not null);
                candidate.Thread.IncrementInflight();
                engine.BeginRequest(candidate.PromptChars);
                return new(TakeResult.Taken, invocation, Profile: probe.Profile);
            }
        }
    }

    private bool CanTakePrepared(ExactTicketAdmission.Claim claim, EngineRuntime engine,
                                 EngineRuntime.DispatchObservation observation, long requiredWindow)
    {
        var admission = _admission!;
        var candidate = claim.Request;
        if (!admission.IsOpen(claim) || !admission.IsPrepared(claim) || !observation.Capability.Healthy ||
            observation.Capability.SwitchingToward is not null ||
            !engine.CanServeModel(claim.Target.Model, observation.Capability)) return false;

        if (candidate.Request.Options?.Profile is { } requested &&
            (engine.GetProfile(claim.Target.Model, requested) is not { } tier ||
             !engine.MatchesNamedResident(claim.Target.Model, tier, observation.Capability) ||
             claim.Resident is { } resident && (resident.Target.Tier != tier.Name ||
                 resident.MeasuredWindow != tier.MaxContext || resident.TotalSlots != tier.MaxSlots))) return false;
        return AdmissionWindowFits(admission, claim, observation.Capability, requiredWindow) && admission.CanTake(claim, observation);
    }

    private bool IsCurrentQueue(ModelQueue queue, QueuedRequest candidate, ConfigurationGeneration generation) =>
        !_closing && !_shutdownToken.IsCancellationRequested && ReferenceEquals(CurrentGeneration, generation) &&
        ReferenceEquals(_queues.GetValueOrDefault(candidate.Ticket.Model), queue) &&
        !candidate.Ticket.PendingEnqueuePublication && !candidate.Ticket.IsTerminal;

    // Ordinary takes read the current queue order. The measured cohort can overtake earlier
    // queues, so its captured priority membership needs its own validation.
    private bool IsCurrentPriorityComparison(Selection selection) =>
        (selection.PendingPriorityRevision is not { } revision || revision == _pendingPriorityRevision) &&
        (selection.RankedGroupRevision is not { } groupRevision || LocalGroup(selection.Decision.Engine!)?.Revision == groupRevision) &&
        GroupOrderIsCurrent(selection.GroupOrder);

    private bool HasEarlierQueueCompetitor(QueueRound[] round, int prefix, Predicate<QueuedRequest> competes)
    {
        for (var i = 0; i < prefix; i++)
        {
            var queue = round[i].Queue;
            if (ReferenceEquals(_queues.GetValueOrDefault(queue.Model), queue) && queue.HasCompetitor(competes)) return true;
        }
        return false;
    }

    private bool IsPendingAndThreadAdmissible(QueuedRequest request) =>
        !request.Ticket.PendingEnqueuePublication && !request.Ticket.IsTerminal &&
        HasThreadCapacity(request.Thread) && ReadQueueEnd(request) is null;

    // The caller holds the exact admission, router and queue gates. An active preparation
    // excludes other domains for this ticket until retirement settles.
    private bool ExactPredecessorCompetes(QueuedRequest earlier, QueuedRequest candidate, EngineRuntime selected,
        ConfigurationGeneration generation)
    {
        if (!IsPendingAndThreadAdmissible(earlier)) return false;
        var admission = _admission!;
        var sameThread = ReferenceEquals(candidate.Thread, earlier.Thread) && earlier.Thread.Inflight + 1 >= earlier.Thread.MaxInflight;
        foreach (var (engine, model) in ReadModelRoutes(generation, earlier))
        {
            if (!AllowsOwnedRoute(earlier.Ticket, engine, model) || (!sameThread && !admission.SharesDomain(selected.Name, engine.Name)) ||
                admission.IsOtherDomain(earlier.Ticket, engine.Name)) continue;
            var observation = engine.ReadDispatchObservation();
            if (!observation.HasCapacity) continue;
            var fit = ReadRouteFit(earlier, engine, observation, model);
            if (PrefixAwareScheduler.DescribeTarget(earlier, fit, generation.Settings) is not { } target) continue;
            if (!UsesExactAdmission(engine))
            {
                if (target.SwitchRequired && !HasLifecycleRoute(engine, model)) continue;
                var probe = ProbeRoute(earlier, engine, target, observation, generation, model);
                if (probe.Blocker is null && !IsResidencyReplacementBlocked(probe, earlier)) return true;
                continue;
            }
            if (ExactRouteCanCompete(earlier, engine, target, observation, model)) return true;
        }
        return false;
    }

    private bool CanCompeteFor(QueuedRequest earlier, QueuedRequest candidate, EngineRuntime selected, string selectedModel,
                               ConfigurationGeneration generation, ref Dictionary<EngineRuntime, PredecessorRoute>? predecessorRoutes,
                               bool includeDrain = false, ToolContinuationOffer? preferredTurn = null)
    {
        if (!IsPendingAndThreadAdmissible(earlier)) return false;
        var group = _localGroups.GetValueOrDefault(selected.Name);
        var sameThread = ReferenceEquals(candidate.Thread, earlier.Thread) && earlier.Thread.Inflight + 1 >= earlier.Thread.MaxInflight;
        foreach (var (engine, model) in ReadModelRoutes(generation, earlier))
        {
            if (!AllowsOwnedRoute(earlier.Ticket, engine, model) || !OwnedPreparedFor(earlier.Ticket, engine, model)) continue;
            var sameEngine = ReferenceEquals(engine, selected);
            var routeGroup = _localGroups.GetValueOrDefault(engine.Name);
            if (!sameEngine && !sameThread && (group is null || !ReferenceEquals(group, routeGroup)) &&
                !SharesCommercialScope(engine, model, selected, selectedModel)) continue;
            var observed = engine.ReadDispatchObservation();
            if (!sameEngine)
            {
                // Record only routes that can contend for this lifecycle group or the last shared thread slot.
                // The first read fences all subsequent predecessor checks of that route in this take.
                predecessorRoutes ??= [];
                predecessorRoutes.TryAdd(engine, new(observed, routeGroup, routeGroup?.Revision ?? 0,
                    engine.HasNamedUse, engine.InferenceUses));
            }
            var fit = ReadRouteFit(earlier, engine, observed, model);
            if (PrefixAwareScheduler.DescribeTarget(earlier, fit, generation.Settings) is not { } target) continue;
            if (target.SwitchRequired && !HasLifecycleRoute(engine, model)) continue;
            if (_hostManager is { } manager)
            {
                if (!manager.Owns(engine.Name) && manager.Admission.HasOutstanding(earlier.Ticket)) continue;
                if (manager.Owns(engine.Name) && !ExactRouteCanCompete(earlier, engine, target, observed, model)) continue;
            }
            var probe = ProbeRoute(earlier, engine, target, observed, generation, model);
            if (probe.Blocker is not null && !(includeDrain && probe.Drain)) continue;
            if (IsResidencyReplacementBlocked(probe, earlier)) continue;
            if (preferredTurn is { } offer && !IsFairnessOverdue(earlier, engine, model))
            {
                var matching = MatchesToolOffer(offer, earlier, engine, model, target.SwitchRequired);
                // A preferred take can bypass ordinary peers. Equally ranked matching children retain queue order.
                if (ReferenceEquals(preferredTurn, offer) && (!matching || earlier.PriorityNode.Priority < candidate.PriorityNode.Priority))
                    continue;
            }
            if (ApplyToolContinuation(earlier, engine, model, target.SwitchRequired, generation, probe, out _, out _)
                    .Blocker is { Reason: "tool_continuation_grace" }) continue;
            return true;
        }
        return false;
    }

    private bool ExactRouteCanCompete(QueuedRequest earlier, EngineRuntime engine, PrefixAwareScheduler.Target target,
        EngineRuntime.DispatchObservation observation, string model)
    {
        var admission = _admission!;
        var route = CaptureAdmissionRoute(engine, model, target.Profile);
        var window = EngineRuntime.RequiredWindow(engine.GetProfile(model, target.Profile), earlier.ExplicitContextMinimum);
        return admission.Capture(earlier, route, target.SwitchRequired, earlier.ExplicitContextMinimum) is { } claim &&
            admission.IsOpen(claim) && AdmissionWindowFits(admission, claim, observation.Capability, window) &&
            admission.CanTake(claim, observation);
    }

    private ExactTicketAdmission.Route CaptureAdmissionRoute(EngineRuntime engine, string model, string? selectedTier)
    {
        var tier = engine.GetProfile(model, selectedTier)?.Name ?? selectedTier;
        var recipe = tier is not null ? _hostManager?.Recipe(engine.Name, model, tier) : null;
        return new(engine.Name, model, tier, recipe);
    }

    private static bool PredecessorRoutesAreCurrent(Dictionary<EngineRuntime, PredecessorRoute>? routes)
    {
        if (routes is null) return true;
        foreach (var (engine, route) in routes)
            if (!route.IsCurrent(engine)) return false;
        return true;
    }

    internal LocalLifecycleGroup? LocalGroup(string engine) => _localGroups.GetValueOrDefault(engine);

    private bool HasLifecycleRoute(EngineRuntime engine, string model) =>
        _localGroups.ContainsKey(engine.Name) || CanSwitchEngine(engine, model);

    private readonly record struct DrainGrant(LocalLifecycleGroup? Group = null, Blocker? Blocker = null,
                                               bool RouteChanged = false, bool Idle = false);

    private DrainGrant TryStartLocalDrain(QueueRound[] round, int prefix, Selection selection, EngineRuntime engine,
                                         RouteProbe probe, EngineRuntime.DispatchObservation ranked, long rankedRevision,
                                         ConfigurationGeneration generation, DispatchEvaluation evaluation)
    {
        var candidate = selection.Request;
        var queue = round[selection.QueueIndex].Queue;
        lock (_admission?.Gate ?? _gate)
        lock (_gate)
        lock (_commercialCapacity?.Gate ?? _gate)
        {
            if (probe.Group is not { } group || !IsCurrentQueue(queue, candidate, generation) ||
                !IsPendingAndThreadAdmissible(candidate) || !AllowsOwnedRoute(candidate.Ticket, engine, selection.Model) ||
                !ReadTuningAdvice(candidate, engine).Allowed) return default;
            if (ReferenceEquals(candidate.Ticket.LocalDrain, group) &&
                ReferenceEquals(group.ReadDrainInterest().Owner, candidate.Ticket)) return new(group);
            if (!IsCurrentPriorityComparison(selection) || group.Revision != rankedRevision ||
                !engine.IsDispatchObservationCurrent(ranked))
            {
                SignalDispatch();
                return new(RouteChanged: true);
            }
            if (candidate.Ticket.LocalDrain is not null) return default;
            var observed = engine.ReadDispatchObservation();
            var baseline = ProbeRoute(candidate, engine, selection.Decision, observed, generation);
            if (!ApplyToolContinuation(candidate, engine, selection.Model, selection.Decision.SwitchRequired,
                generation, baseline, out _, out var superseded).Drain) return default;
            if (selection.GroupOrder is { } order && (!order.Cohort.TryGetValue(candidate, out var item) ||
                !GroupWinnerCanProgress(order, candidate, item.Route, engine, observed, completingBatch: false)))
                return new(RouteChanged: true);
            Dictionary<EngineRuntime, PredecessorRoute>? predecessorRoutes = null;
            bool Competes(QueuedRequest earlier) => selection.GroupOrder?.DefersPredecessor(candidate, earlier) != true &&
                CanCompeteFor(earlier, candidate, engine, selection.Model, generation, ref predecessorRoutes, includeDrain: true);
            var now = _clock.GetTimestamp();
            if (HasFairnessPredecessor(candidate, engine, selection.Model, generation, FairnessCommit.Drain,
                now, ref predecessorRoutes, out var fairness)) return default;
            var overdue = IsFairnessOverdue(candidate, engine, selection.Model);
            if (!overdue && HasEarlierQueueCompetitor(round, prefix, Competes)) return default;
            lock (queue.Gate)
            {
                if (queue.FindExactTakeIndexUnderGate(candidate, overdue ? null : Competes) < 0 ||
                    !PredecessorRoutesAreCurrent(predecessorRoutes) || !FairnessFenceIsCurrent(fairness, candidate.Ticket))
                    return default;
                var exact = ProbeRoute(candidate, engine, selection.Decision, engine.ReadDispatchObservation(), generation);
                if (!exact.Drain || group.Revision != rankedRevision || !engine.IsDispatchObservationCurrent(ranked) ||
                    !IsCurrentPriorityComparison(selection)) return new(RouteChanged: true);
                if (exact.Replacement && RejectResidencyReplacement(group, candidate, _clock.GetTimestamp()))
                {
                    // A verified offer keeps its wait reason and its own roll cadence while
                    // the independently bounded claim prevents early ownership.
                    var offered = ApplyToolContinuation(candidate, engine, selection.Model, selection.Decision.SwitchRequired,
                        generation, exact with { StartModelDrain = false }, out _, out _);
                    var held = offered.Blocker is { Reason: "tool_continuation_grace" } tool
                        ? tool with { ToolContinuation = "resident_chain_open" } : new("resident_chain_open", group.Name);
                    return new(Blocker: held);
                }
                if (group.TryStartDrain(candidate, engine, exact.Profile, selection.Decision.SwitchRequired,
                    rankedRevision, selection.Model, exact.StartModelDrain))
                {
                    if (superseded is { } offer && _toolContinuationDomains?.GetValueOrDefault(offer.Domain) is { } domain &&
                        ReferenceEquals(domain.Offers.GetValueOrDefault(offer.Thread), offer)) EndToolOffer(domain, offer, _clock.GetTimestamp());
                    evaluation.AcceptDrain(group, rankedRevision + 1, engine.Name);
                    candidate.Ticket.LocalDrain = group;
                    if (exact.StartModelDrain) SignalDispatch();
                    return new(group, Idle: exact.IdleDrain);
                }
            }
            return default;
        }
    }

    private void RemoveDispatchCandidate(ModelQueue queue, int index, QueuedRequest request)
    {
        queue.RemoveExactTakeUnderGate(index);
        RetireResidencyInterest(request);
        ClearQueuedScheduling(request.Ticket);
        RetireQueueIfEmpty(queue);
    }

    private AdmissionTake RemoveTerminalCandidate(ModelQueue queue, int index, QueuedRequest request, string code)
    {
        request.Ticket.DeferredQueueEnd = code;
        RemoveDispatchCandidate(queue, index, request);
        return new(TakeResult.Terminal, TerminalCode: code);
    }

    private static void ClearQueuedScheduling(RouterTicket ticket)
    {
        ticket.AutomaticPreparationEnded?.TrySetResult();
        Volatile.Write(ref ticket.DispatchWait, null);
        RetireLocalDrain(ticket);
    }

    private static void RetireLocalDrain(RouterTicket ticket)
    {
        var group = ticket.LocalDrain;
        ticket.LocalDrain = null;
        group?.RetireDrain(ticket);
    }

    private static bool AdmissionWindowFits(ExactTicketAdmission admission, ExactTicketAdmission.Claim claim,
                                            EngineCapability capability, long requiredWindow)
    {
        if (claim.Resident is not null) return VerifiedCapacityFits(claim, capability, requiredWindow);
        if (claim.SwitchRequired) return admission.Window(claim) >= requiredWindow;
        return capability.ModelRoster.Contains(claim.Target.Model, StringComparer.OrdinalIgnoreCase) &&
            capability.Serving.WindowFor(claim.Target.Model) >= requiredWindow;
    }

    private static bool VerifiedCapacityFits(ExactTicketAdmission.Claim claim, EngineCapability capability,
                                            long requiredWindow)
    {
        var resident = claim.Resident!;
        var window = capability.Serving.WindowFor(resident.Target.Model);
        // Current engine observations can veto but cannot supply a missing instance proof.
        return capability.Healthy && capability.SwitchingToward is null &&
            capability.ModelRoster.Contains(resident.Target.Model, StringComparer.OrdinalIgnoreCase) &&
            resident.Fits(requiredWindow) && (window <= 0 || window >= Math.Max(requiredWindow, resident.TierWindow));
    }

    private void RejectVerifiedBinding(ExactTicketAdmission.Claim claim, VerifiedDispatchRefusal refusal)
    {
        var admission = _admission!;
        string code;
        lock (admission.Gate)
        lock (_gate)
        {
            if (_closing || _shutdownToken.IsCancellationRequested || !admission.IsCurrentBindingRefusal(claim) ||
                !_queues.TryGetValue(claim.Ticket.Model, out var queue))
                return;
            lock (queue.Gate)
            {
                code = ReadQueueEnd(claim.Request) ?? "engine_unreachable";
                if (!queue.TryRemove(claim.Ticket)) return;
                claim.Ticket.DeferredQueueEnd = code;
                RetireQueueIfEmpty(queue);
            }
            ClearQueuedScheduling(claim.Ticket);
            claim.Ticket.RevokeAdmission();
        }
        SettleQueueEnd(claim.Ticket, code, claim.Request.QueueTime, code == "engine_unreachable"
            ? new VerifiedDispatchBindingException(refusal).Message : null);
    }

    private void StartSelected(QueuedRequest candidate, EngineRuntime engine, RouterConfig settings, bool requiresSwitch,
                               ServingProfile? targetProfile, SwitchServingProof? servingProof,
                               ExactTicketAdmission.Invocation? invocation, string? routingReason)
    {
        var ticket = candidate.Ticket;
        var publishedSelection = false;
        var commercial = engine.DirectChat is not null;
        var switchRequired = invocation is null && requiresSwitch;
        try
        {
            ticket.EndQueueWait();
            var selectedAt = _clock.GetTimestamp();
            if (!ticket.WriterDurable) ApplySelection();
            // No cancellation token on Task.Run here: with an already-cancelled token Task.Run hands
            // back a task that never runs the delegate, which would strand the thread slot and the
            // engine slot reserved at pop. ExecuteAsync links its own CTS to _shutdown.
            _ = Task.Run(async () =>
            {
                if (ticket.WriterDurable)
                {
                    // The scoped ticket and response relay can only see this selection after the
                    // separately anchored head confirms the same destination.
                    if (_writerJournal?.Select(ticket.Id, engine.Name, _clock.GetUtcNow(), commercial, ticket.SelectedModel) != true)
                    {
                        await AbortBeforeExecutionAsync(candidate, engine, invocation, writerUnavailable: true).ConfigureAwait(false);
                        return;
                    }
                    try { ApplySelection(); }
                    catch (Exception)
                    {
                        await AbortBeforeExecutionAsync(candidate, engine, invocation).ConfigureAwait(false);
                        return;
                    }
                }
                await ExecuteAsync(candidate, engine, settings, switchRequired, targetProfile, servingProof, selectedAt, invocation)
                    .ConfigureAwait(false);
            });
        }
        catch (Exception)
        {
            if (!ticket.WriterDurable && !publishedSelection) PublishSelection();
            _ = AbortBeforeExecutionAsync(candidate, engine, invocation);
        }

        void ApplySelection()
        {
            if (ticket.IsHttpStream && ticket.HttpDelivery is null && (invocation?.IsCommissioned == true || engine.DirectChat is not null))
                ticket.HttpDelivery = new HttpStreamDelivery(engine.DirectChat is null ? HttpStreamDelivery.CommissionedDefaultLimit :
                    DirectChatDefaultStreamLimitBytes, candidate.CallerToken, _shutdownToken);
            if (invocation?.IsRemote == true && ticket.IsHttpRequest && !candidate.Request.Stream)
                ticket.RemoteBufferedDelivery = new(TaskCreationOptions.RunContinuationsAsynchronously);
            if (candidate.Request.Stream && ticket.StreamChannel is null)
            {
                // Publish the channel with the state change: a listener that sees Executing must be
                // able to read the stream from that moment, not only after the engine call starts.
                ticket.StreamChannel = Channel.CreateUnbounded<ReadOnlyMemory<byte>>(
                    new UnboundedChannelOptions { SingleReader = true, SingleWriter = true });
            }

            lock (_ticketGate)
            {
                ticket.State = switchRequired ? TicketState.WaitingForModel : TicketState.Executing;
                ticket.Engine = engine.Name;
                ticket.SelectedCommercial = commercial;
                ticket.IsPrivateCostRoute = engine.IsPrivateCostRoute;
                ticket.IsExplicitlyUnmetered = engine.IsExplicitlyUnmetered;
                if (ticket.OwnedPolicy is null && !switchRequired) ticket.DispatchedProfile = engine.ActiveProfile;
            }
            Previews?.UpdateState(ticket);
            PublishSelection();
            BeforeSelectedExecutionForTests?.Invoke(ticket);
        }

        void PublishSelection()
        {
            publishedSelection = true;
            _events.Append(new RouterEvent
            {
                Kind = "request.selected",
                CommercialLiability = ticket.CommercialLiability,
                Reason = routingReason,
                ThreadId = ticket.ThreadId, OwnerGroup = ticket.OwnedPolicy?.Key,
                TicketId = ticket.Id,
                Engine = engine.Name,
                Model = ticket.Model,
            });
        }
    }

    private async Task AbortBeforeExecutionAsync(QueuedRequest candidate, EngineRuntime engine,
                                                  ExactTicketAdmission.Invocation? invocation, bool writerUnavailable = false)
    {
        try
        {
            await AbortUnstartedInvocationAsync(candidate.Ticket, invocation).ConfigureAwait(false);
        }
        finally
        {
            EndEngineRequest(candidate, engine, invocation);
            lock (_gate) candidate.Thread.DecrementInflight();
            RetireOwnedPreparation(candidate.Ticket);
            Fail(candidate.Ticket, writerUnavailable ? WriterAuthorityUnavailable : "cancelled",
                writerUnavailable ? "the protected writer could not confirm selection" : "router is shutting down");
            ReleaseToolContinuationPhysical(candidate, engine);
            ReleaseExecutionCancellation(candidate.Ticket);
            SignalDispatch();
        }
    }

    private void EndEngineRequest(QueuedRequest candidate, EngineRuntime engine,
                                         ExactTicketAdmission.Invocation? invocation)
    {
        candidate.CommercialAttempt?.Finish(upstreamRetired: false);
        if (candidate.CommercialAttempt is not null) RetireCommercialPreparation(candidate.Ticket);
        var named = candidate.HasProfileSelection;
        if (candidate.ReservedProfileUse) engine.ReleaseNamedUse();
        if (invocation is null || named || candidate.ReservedSwitch)
        {
            lock (_gate)
            {
                if (named || candidate.ReservedSwitch)
                {
                    var uses = _profileUsers[engine];
                    uses.Named -= named ? 1 : 0;
                    uses.Switching -= candidate.ReservedSwitch ? 1 : 0;
                    if (uses == default) _profileUsers.Remove(engine);
                    else _profileUsers[engine] = uses;
                }
                // A predecessor can compete for a last thread slot from a different engine.
                // Ordinary engine release and the cross-engine exact cut share the router gate.
                if (invocation is null)
                {
                    engine.EndRequest(candidate.PromptChars);
                    MarkToolContinuationCapacityReleased(candidate);
                }
            }
        }
        invocation?.EndOrdinaryUse(engine, candidate.PromptChars);
    }

    // The router creates this source before enqueue. Detaching it transfers the router's
    // ownership to this scope and prevents either terminal path from disposing it twice.
    private static void ReleaseExecutionCancellation(RouterTicket ticket)
    {
        using var owned = Interlocked.Exchange(ref ticket.ExecCts, null);
    }

    private async ValueTask AbortUnstartedInvocationAsync(RouterTicket ticket, ExactTicketAdmission.Invocation? invocation)
    {
        if (invocation is null) return;
        try
        {
            await invocation.AbortAsync().ConfigureAwait(false);
        }
        catch (InvalidOperationException ex)
        {
            // A failed cleanup keeps the submitted use counted. Settling the logical ticket
            // must not strand its thread or replace a terminal outcome it already published.
            Fail(ticket, "engine_unreachable", ex.Message);
        }
    }

    private Selection OrderEligibleSwitches(QueueRound[] round, ref int through, Selection baseline,
                                            SwitchComparison comparison, ConfigurationGeneration generation)
    {
        var order = new SwitchCostOrder<Selection>();
        Consider(baseline);
        while (through + 1 < round.Length)
        {
            var next = through + 1;
            if (round[next].Snapshot.Depth != round[baseline.QueueIndex].Snapshot.Depth) break;
            var request = Array.Find(round[next].Snapshot.Requests, request => IsPendingAndThreadAdmissible(request) &&
                !IsFairnessOverdue(request));
            if (request is null)
            {
                through = next;
                continue;
            }
            var view = new SchedulerView(BuildEngineInfos(request, generation, comparison), comparison.UtcNow);
            var decision = _scheduler.SelectNext(request, view, generation.Settings);
            if (decision.Engine is not null && (!decision.SwitchRequired ||
                request.PriorityNode.Priority.CompareTo(baseline.Request.PriorityNode.Priority) != 0)) break;
            through = next;
            if (decision.Engine is not null) Consider(new Selection(next, request, decision));
        }
        return order.Selected ?? baseline;

        void Consider(Selection selection)
        {
            var request = selection.Request;
            var estimate = comparison.Engine.EstimateVerifiedTransition(comparison.Incumbent, selection.Model,
                selection.Decision.TargetProfile, comparison.Timestamp);
            var age = _clock.GetElapsedTime(request.EnqueuedAtTimestamp, comparison.Timestamp);
            order.Consider(selection, request.EnqueuedSeq, age, estimate);
        }
    }

    private RouteProbe ProbeRoute(QueuedRequest candidate, EngineRuntime engine, SchedulerDecision decision,
                                  EngineRuntime.DispatchObservation observation, ConfigurationGeneration generation,
                                  GroupOrder? groupOrder = null) =>
        ProbeRoute(candidate, engine, new PrefixAwareScheduler.Target(decision.SwitchRequired, decision.TargetProfile),
            observation, generation, decision.ConcreteModel ?? candidate.Ticket.Model, groupOrder);

    private string? ReadPreferredProfile(QueuedRequest candidate, EngineRuntime engine, EngineCapability capability, string model)
    {
        if (candidate.PreferredProfile is not { } preference || !engine.AllowsLegacyPreferredProfile ||
            _hostManager?.Owns(engine.Name) == true) return null;
        var required = Math.Max(1L, candidate.RequiredContextTokens);
        if (capability.Healthy && capability.Serving.WindowFor(model) >= required) return preference;
        if (engine.CanSwitchTo(model))
        {
            foreach (var profile in engine.ProfilesForModel(model))
                if (profile.MaxContext >= required && engine.SupportsNamedProfile(model, profile)) return preference;
        }
        return null;
    }

    // Read only. Each mutation is a separate exact-take or explicit drain-intent commit.
    private RouteProbe ProbeRoute(QueuedRequest candidate, EngineRuntime engine, PrefixAwareScheduler.Target target,
                                  EngineRuntime.DispatchObservation observation, ConfigurationGeneration generation, string model,
                                  GroupOrder? groupOrder = null)
    {
        var profile = PreferConcurrencyForColdLaunch(candidate, engine, model, engine.GetProfile(model, target.Profile), target.SwitchRequired);
        var group = LocalGroup(engine.Name);
        if (ConcurrencyFenced(engine)) return new(profile, group, new("concurrency_draining", engine.Name));
        var named = candidate.Request.Options?.Profile;
        var preferred = ReadPreferredProfile(candidate, engine, observation.Capability, model);
        var useProfileGuard = named is not null || preferred is not null;
        var serving = observation.Capability.Serving;
        if (candidate.AutomaticFit is not null && (target.SwitchRequired ||
                !SupportsNumericCandidate(engine, model, candidate.Ticket.OwnedPolicy, automatic: true) ||
                ReadAutomaticFit(candidate, engine, observation.Capability, generation) is null) ||
            candidate.AutomaticFit is null && candidate.Request.Options?.NumericContextMinimum is not null &&
                !SupportsNumericCandidate(engine, model, candidate.Ticket.OwnedPolicy))
            return new(profile, group, new("context_fit_unavailable", engine.Name));
        if (candidate.Ticket.CommercialPreparation is { } metered && (!ReferenceEquals(metered.Engine, engine) || metered.Model != model))
            return new(profile, group, new("commercial_spend_preparing"));
        if (engine.DirectChat is { } provider && ProbeCommercial(candidate, engine, model, provider) is { } commercial)
            return new(profile, group, commercial);
        if (named is not null && (profile is null || engine.GetProfile(model, named) != profile ||
            !engine.SupportsNamedProfile(model, profile) || profile.MaxContext < candidate.RequiredContextTokens ||
            (!target.SwitchRequired && !engine.MatchesNamedResident(model, profile, observation.Capability))))
            return new(profile, group, new("engine_profile_unavailable", engine.Name));
        var uses = _profileUsers.GetValueOrDefault(engine);
        var commissionedSwitch = target.SwitchRequired && _hostManager?.OwnsCommissioned(engine.Name) == true;
        if (!commissionedSwitch && ((uses.Switching != 0 && (useProfileGuard || uses.Named != 0)) ||
            ((uses.Named != 0 || engine.HasNamedUse) && target.SwitchRequired) ||
            (useProfileGuard && target.SwitchRequired && group is null && (observation.Inflight != 0 || engine.InferenceUses != 0))))
            return new(profile, group, new("engine_profile_in_use", engine.Name));
        var hosted = named is null && engine.UsesHostedModelWindows;
        if (hosted && (target.SwitchRequired || engine.ReadHostedModelWindow(observation.Capability, model) <
            Math.Max(1L, candidate.RequiredContextTokens)))
            return new(profile, group, new("hosted_context_unavailable", engine.Name));

        var requiredWindow = EngineRuntime.RequiredWindow(profile, candidate.ExplicitContextMinimum);
        if (preferred is not null) requiredWindow = Math.Max(requiredWindow, Math.Max(1, candidate.RequiredContextTokens));
        var activeWindow = engine.DirectChat?.Models.GetValueOrDefault(model)?.MaxContext ?? serving.WindowFor(model);
        if (!hosted && !UsesExactAdmission(engine) && requiredWindow > activeWindow &&
            !WillWaitForModel(generation.Settings, target.SwitchRequired, profile))
            return new(profile, group, new("engine_context_unavailable", engine.Name));

        var drainMember = false;
        var replacement = false;
        if (group is not null)
        {
            var drain = group.ReadModelDrain();
            if (drain.Resident is { } resident && drain.Swap is { } swap &&
                !target.SwitchRequired && resident == (engine.Name, model))
            {
                drainMember = candidate.EnqueuedSeq < swap.EnqueuedSeq ||
                    IsResidentContinuation(group, candidate, engine, model, swap.EnqueuedSeq) ||
                    ReadToolOffer(engine, candidate.Thread) is { } offer && offer.ChainOrigin < swap.EnqueuedSeq &&
                    MatchesToolOffer(offer, candidate, engine, model, requiresSwitch: false);
            }

            var availability = group.Probe(candidate, engine, profile, target.SwitchRequired, model, drainMember);
            if (!target.SwitchRequired && availability is LocalLifecycleGroup.Availability.Cold or LocalLifecycleGroup.Availability.Draining)
                return new(profile, group, new("lifecycle_group_residency_changed", group.Name));
            replacement = drain.Resident is not null &&
                availability is LocalLifecycleGroup.Availability.Cold or LocalLifecycleGroup.Availability.Draining;
            var startsSwap = drain.Swap is null && drain.Resident is { } incumbent && incumbent.Model != model &&
                candidate.Ticket.OwnedPolicy is null && replacement;
            if (startsSwap || ReferenceEquals(drain.Swap, candidate) && availability == LocalLifecycleGroup.Availability.Cold &&
                drain.Resident is { } outgoing && HasPreSwapResidentWork(candidate, outgoing, generation, groupOrder))
                return new(profile, group, new("lifecycle_group_draining", group.Name), Drain: true, StartModelDrain: startsSwap,
                    Replacement: replacement, IdleDrain: availability == LocalLifecycleGroup.Availability.Cold);
            if (availability == LocalLifecycleGroup.Availability.Warm &&
                !CanUseContestedResident(group, candidate, engine, model))
                return new(profile, group, new("lifecycle_group_reserved", group.Name, "resident_chain_open"));

            switch (availability)
            {
                case LocalLifecycleGroup.Availability.Draining:
                    return new(profile, group, new("lifecycle_group_draining", group.Name), Drain: true, Replacement: replacement);
                case LocalLifecycleGroup.Availability.Owned:
                    var cause = drain.Swap is { } owner && candidate.EnqueuedSeq >= owner.EnqueuedSeq &&
                        drain.Resident is { } held && held == (engine.Name, model)
                        ? DescribeToolDrainRejection(candidate, engine, model, target.SwitchRequired)
                        : null;
                    // The drain reserves the whole group. A blocked peer must leave its
                    // owner visible to the custom scan of this queue.
                    var skipCustomHead = _scheduler is not PrefixAwareScheduler &&
                        ReadAcceptedResidencyReplacement(group) is { } acceptedOwner &&
                        !ReferenceEquals(acceptedOwner, candidate.Ticket) && _queues.Comparer.Equals(acceptedOwner.Model, candidate.Ticket.Model);
                    return new(profile, group, new("lifecycle_group_reserved", group.Name, cause, skipCustomHead));
                case LocalLifecycleGroup.Availability.Switching:
                    return new(profile, group, new("lifecycle_group_switching", group.Name));
            }
        }
        var hasCapacity = observation.HasCapacity || target.SwitchRequired && observation.SlotLimit == 0 &&
            observation.Inflight < engine.OrdinarySlotLimit(observation.Capability);
        return new(profile, group, commissionedSwitch || hasCapacity ? null : new("engine_concurrency_limit", engine.Name),
            DrainMember: drainMember, Replacement: replacement);
    }

    private bool HasPreSwapResidentWork(QueuedRequest swap, (string Engine, string Model) resident,
                                        ConfigurationGeneration generation, GroupOrder? order)
    {
        if (!generation.Engines.TryGetValue(resident.Engine, out var engine)) return false;
        var observed = engine.ReadDispatchObservation();
        foreach (var queue in _queues.Values)
            if (queue.HasCompetitor(request => request.EnqueuedSeq < swap.EnqueuedSeq &&
                order?.DefersPredecessor(swap, request) != true &&
                !request.Ticket.PendingEnqueuePublication && !request.Ticket.IsTerminal && ReadQueueEnd(request) is null &&
                AllowsOwnedRoute(request.Ticket, engine, resident.Model) &&
                ReadModelRoutes(generation, request).Contains(new ModelRoute(engine, resident.Model)) &&
                PrefixAwareScheduler.DescribeTarget(request, ReadRouteFit(request, engine, observed, resident.Model),
                    generation.Settings) is { SwitchRequired: false } target &&
                ProbeRoute(request, engine, target, observed, generation, resident.Model).Blocker is null))
                return true;
        return false;
    }

    private Blocker DescribeUnavailable(EngineRuntimeInfo[] infos, QueuedRequest request)
    {
        foreach (var engine in infos)
        {
            if (engine.WaitEvidence is null) continue;
            if (engine.TuningBlocked) return TuningBlocker(request, engine.Name);
            if (engine.Switching)
            {
                var group = LocalGroup(engine.Name);
                return group is null ? new("engine_switching", engine.Name) : new("lifecycle_group_switching", group.Name);
            }
            if (!engine.Healthy) return new("engine_unhealthy", engine.Name);
            if (!engine.LoadedModels.Contains(engine.ConcreteModel ?? request.Ticket.Model, StringComparer.OrdinalIgnoreCase))
                return new("engine_model_not_ready", engine.Name);
            if (engine.HostedModelWindows && engine.ActiveContextWindow == 0)
                return new("hosted_context_unavailable", engine.Name);
        }
        return new("no_available_engine");
    }

    private static string FormatBlocker(Blocker blocker) => blocker.Scope is { } scope
        ? $"{blocker.Reason} ({WireText.Ident(scope)})" : blocker.Reason;

    private static bool WillWaitForModel(RouterConfig settings, bool switchRequired, ServingProfile? profile) =>
        settings.AutoSwitch && (switchRequired || profile is not null);

    private PrefixAwareScheduler.RouteFit ReadRouteFit(QueuedRequest request, EngineRuntime engine,
                                                        EngineRuntime.DispatchObservation observation, string model)
    {
        var capability = observation.Capability;
        var group = LocalGroup(engine.Name);
        var automatic = request.AutomaticFit is not null;
        var numeric = automatic || request.Request.Options?.NumericContextMinimum is not null;
        var numericEligible = !numeric || SupportsNumericCandidate(engine, model, request.Ticket.OwnedPolicy, automatic) &&
            (!automatic || ReadAutomaticFit(request, engine, capability, CurrentGeneration) is not null);
        var managed = _hostManager?.Owns(engine.Name) == true;
        var resident = managed ? _hostManager!.Admission.ReadManagedResident(engine.Name) : null;
        PrefixAwareScheduler.NamedRoute? named = null;
        if (request.Request.Options?.Profile is { } spelling)
        {
            var profile = engine.GetProfile(model, spelling);
            if (profile is not null && SupportsNamedEngineProfile(engine, model, profile))
                named = new(profile, managed
                    ? resident is not null && resident.Target == _hostManager!.Recipe(engine.Name, model, profile.Name) &&
                        capability.Serving.Matches(model, profile)
                    : engine.MatchesNamedResident(model, profile, capability));
            else named = new(null, false);
        }
        var hosted = request.Request.Options?.Profile is null && engine.UsesHostedModelWindows;
        var preferred = ReadPreferredProfile(request, engine, capability, model);
        var profiles = engine.ProfilesForModel(model);
        var coldTarget = preferred is not null && EngineRuntime.UniqueNamedProfile(profiles, preferred) is { } configured &&
            engine.SupportsNamedProfile(model, configured) ? configured : null;
        return new(capability.Healthy, capability.SwitchingToward is not null, numericEligible && engine.CanServeModel(model, capability),
            !automatic && (group is not null || managed && CanSwitchEngine(engine, model)),
            (request.Request.Options?.Profile is not null || preferred is not null) && CanSwitchEngine(engine, model),
            (group is null || group.IsResident(engine.Name, model)) && (!managed || resident is not null)
                ? capability.ModelRoster : [],
            hosted ? engine.ReadHostedModelWindow(capability, model) :
                engine.DirectChat?.Models.GetValueOrDefault(model)?.MaxContext ?? capability.Serving.WindowFor(model),
            profiles, observation, named, resident, managed ? _hostManager!.SupportedProfiles(engine.Name, model) : null,
            engine.DefaultServingTier(model), hosted, preferred, coldTarget, model);
    }

    private bool CanSwitchEngine(EngineRuntime engine, string model) => engine.CanSwitchTo(model) ||
        _hostManager?.CanReachRemote(engine.Name) == true && _hostManager.SupportedProfiles(engine.Name, model).Count > 0;

    private bool SupportsNamedEngineProfile(EngineRuntime engine, string model, ServingProfile profile) =>
        _hostManager?.OwnsRemote(engine.Name) == true ? _hostManager.Recipe(engine.Name, model, profile.Name) is not null
            : engine.SupportsNamedProfile(model, profile);

    private EngineRuntimeInfo[] BuildEngineInfos(QueuedRequest request, ConfigurationGeneration generation,
        SwitchComparison? comparison, DispatchEvaluation? evaluation = null, bool inspectionOnly = false)
    {
        var includeAffinity = !inspectionOnly && request.Ticket.OwnedPolicy is null && request.LogicalIntent is null;
        var messages = includeAffinity ? request.Messages() : [];
        var infos = new EngineRuntimeInfo[request.LogicalIntent?.Candidates.Length ?? generation.Engines.Count];
        var index = 0;
        var ordinal = 0;
        foreach (var (engine, model) in ReadModelRoutes(generation, request))
        {
            ordinal++;
            if (!AllowsOwnedRoute(request.Ticket, engine, model)) continue;
            var tuning = ReadTuningAdvice(request, engine);
            if (!tuning.Allowed && evaluation is null) continue;
            // The loaded roster, switch marker, and fit come from one published capability.
            var group = LocalGroup(engine.Name);
            var groupRevision = group?.Revision ?? 0;
            var observation = comparison?.Observation ?? engine.ReadDispatchObservation();
            var namedUse = engine.HasNamedUse;
            var inferenceUses = engine.InferenceUses;
            var fit = ReadRouteFit(request, engine, observation, model);
            var wait = evaluation is null ? null : ReadWaitEvidence(request, engine, generation.Settings, fit,
                ordinal, groupRevision, tuning, fullThread: !evaluation.HasThreadCapacity);
            var switching = observation.Capability.SwitchingToward;
            infos[index++] = new EngineRuntimeInfo
            {
                Name = engine.Name,
                ConcreteModel = request.LogicalIntent is null ? null : model,
                LoadedModels = fit.LoadedModels,
                CanLoad = fit.CanLoad,
                CanSwitchProfile = fit.CanSwitchProfile,
                CatalogModels = engine.CatalogModelNames.ToArray(),
                SwitchingToward = switching is null ? [] : [switching],
                CanServeModel = fit.CanServeModel,
                Inflight = observation.Inflight,
                InflightTokenProxy = observation.InflightTokenProxy,
                Healthy = fit.Healthy,
                Switching = fit.Switching,
                MatchedPrefixChars = includeAffinity ? engine.MatchedPrefixChars(messages) : 0,
                ActiveContextWindow = fit.ActiveContextWindow,
                ServingProfiles = fit.ServingProfiles,
                DispatchObservation = observation,
                DispatchGroup = group,
                DispatchGroupRevision = groupRevision,
                NamedPhysicalUse = namedUse,
                DispatchInferenceUses = inferenceUses,
                NamedProfile = fit.NamedProfile,
                ManagedResident = fit.ManagedResident,
                ManagedColdProfiles = fit.ManagedColdProfiles,
                DefaultProfile = fit.DefaultProfile,
                HostedModelWindows = fit.HostedModelWindows,
                PreferredProfile = fit.PreferredProfile,
                PreferredColdTarget = fit.PreferredColdTarget,
                CommercialRank = inspectionOnly ? null : DescribeCommercialRank(request, engine, model),
                WaitEvidence = wait,
                TuningBlocked = !tuning.Allowed,
            };
        }
        return index == infos.Length ? infos : infos[..index];
    }

    // ── execution ───────────────────────────────────────────────────────────

    private async Task ExecuteAsync(QueuedRequest candidate, EngineRuntime engine, RouterConfig settings, bool switchRequired,
                                    ServingProfile? targetProfile, SwitchServingProof? servingProof, long selectedAt,
                                    ExactTicketAdmission.Invocation? invocation)
    {
        var ticket = candidate.Ticket;
        var thread = candidate.Thread;
        var execCts = ticket.ExecCts ??= new CancellationTokenSource();
        var decremented = false;
        var ended = false;
        var optInOwnsInvocation = false;
        var lateForwardOwnsLocalLease = false;
        bool? writerWinsAnswerPhase = null;
        var journalOwned = UsesOwnedJournal(ticket, engine);
        void DecrementOnce()
        {
            if (decremented) return;
            decremented = true;
            lock (_gate) thread.DecrementInflight();
        }
        void EndEngineOnce()
        {
            if (ended) return;
            ended = true;
            EndEngineRequest(candidate, engine, invocation);
        }
        try
        {

            if (invocation is null && (candidate.LocalLease is { Cold: true } ||
                (WillWaitForModel(settings, switchRequired, targetProfile) && (switchRequired || candidate.Request.Options?.Profile is null))))
            {
                ticket.State = TicketState.WaitingForModel;
                Previews?.UpdateState(ticket);
                // A ticket's own deadline bounds only its time in the queue, so the wait for a model
                // switch needs its own ceiling: without one a request is parked through a model load as
                // long as the engine's lifecycle wait allows (two hours for a strata select). 0 = no
                // ceiling, which is the old behaviour.
                var ceilingMs = settings.Scheduler.SwitchWaitTimeoutMs;
                var switchWait = candidate.LocalLease?.Budget.Remaining ??
                    (ceilingMs <= 0 ? Timeout.InfiniteTimeSpan : TimeSpan.FromMilliseconds(ceilingMs));
                // The caller's token bounds only its own wait: the switch transaction runs on the engine's
                // token, so giving up here never leaves the engine half-switched with nothing loaded.
                EngineRuntime.ObservedSwitchResult observed;
                if (candidate.LocalLease is { Cold: true } localOwner)
                {
                    using var localWait = CancellationTokenSource.CreateLinkedTokenSource(execCts.Token, candidate.CallerToken, _shutdownToken);
                    var preparation = localOwner.PrepareAsync(execCts.Token, _shutdownToken);
                    try
                    {
                        observed = await preparation.WaitAsync(switchWait, localWait.Token).ConfigureAwait(false);
                    }
                    catch (TimeoutException)
                    {
                        observed = new(new EngineRuntime.SwitchResult(EngineRuntime.SwitchOutcome.TimedOut, null));
                    }
                    localWait.Token.ThrowIfCancellationRequested();
                }
                else
                {
                    observed = await engine.EnsureLoadedAsync(ticket.DispatchModel, targetProfile, switchWait,
                        new SwitchQueueTiming(candidate.EnqueuedAtTimestamp, selectedAt), execCts.Token,
                        explicitContextMinimum: candidate.ExplicitContextMinimum,
                        exactProfile: candidate.RequiresExactProfile(targetProfile)).ConfigureAwait(false);
                }
                var switchResult = observed.Result;
                AfterModelReadinessForTests?.Invoke(ticket.Id, switchResult.Outcome);
                if (switchResult.Outcome == EngineRuntime.SwitchOutcome.RouterStopped)
                {
                    Fail(ticket, "cancelled", "cancelled");
                    return;
                }
                if (!switchResult.IsReady)
                {
                    var what = targetProfile is null
                        ? WireText.Ident(ticket.Model)
                        : $"{WireText.Ident(ticket.Model)} @ {WireText.Ident(targetProfile.Name)}";
                    // Failed and TimedOut answer the only question the caller has — retry now and hit the
                    // same wall, or retry later and probably get through — so the message keeps them apart. A
                    // completed attempt names one token from the closed set in parentheses; an expired wait names
                    // its own ceiling and no category, because nothing of the attempt ended (§5.5).
                    var detail = switchResult.Detail is { Length: > 0 } d ? $" ({d})" : "";
                    Fail(ticket, "switch_failed", switchResult.Outcome == EngineRuntime.SwitchOutcome.TimedOut
                        ? $"engine {WireText.Ident(engine.Name)} did not become ready to serve {what} within {ceilingMs} ms" +
                          (candidate.LocalLease is null ? " — the switch is still running, retry once it completes" : "") + detail
                        : $"engine {WireText.Ident(engine.Name)} could not serve {what}{detail}");
                    return;
                }
                if (candidate.ReservedSwitch)
                {
                    lock (_gate)
                    {
                        var uses = _profileUsers[engine];
                        if (--uses.Switching == 0 && uses.Named == 0) _profileUsers.Remove(engine);
                        else _profileUsers[engine] = uses;
                        candidate.ReservedSwitch = false;
                    }
                    SignalDispatch();
                }
                servingProof = observed.Proof;
                ticket.State = TicketState.Executing;
                if (ticket.OwnedPolicy is null) ticket.DispatchedProfile = engine.ActiveProfile;
                Previews?.UpdateState(ticket);
            }

            Interlocked.Increment(ref thread.Enqueued);
            if (candidate.Request.Stream)
            {
                ticket.StreamChannel ??= Channel.CreateUnbounded<ReadOnlyMemory<byte>>(
                    new UnboundedChannelOptions { SingleReader = true, SingleWriter = true });
            }
            if (ticket.IsHttpStream && (ticket.HttpDelivery is not null || engine.StreamIdleTimeout is not null))
            {
                optInOwnsInvocation = true;
                await ExecuteOptInStreamAsync(candidate, engine, servingProof, invocation, execCts.Token)
                    .ConfigureAwait(false);
                return;
            }
            if (invocation?.IsCommissioned == true)
            {
                optInOwnsInvocation = true;
                await ExecuteCommissionedAsync(candidate, engine, invocation, execCts.Token).ConfigureAwait(false);
                return;
            }
            var ownsForward = false;
            try
            {
                var executionToken = execCts.Token;
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(_shutdownToken, executionToken, candidate.CallerToken);
                if (engine.DirectChat is not null)
                {
                    await RunControlledDirectChatAsync(candidate, engine, cts.Token).ConfigureAwait(false);
                    return;
                }
                var upstreamModel = engine.CanonicalModel(ticket.DispatchModel) ?? ticket.DispatchModel;
                var choices = candidate.AutomaticFit?.Choices ?? ticket.PrivatePreparation?.ExpectedChoices ?? 0;
                var body = journalOwned ? [] : candidate.AutomaticFit?.Body ??
                    ModelRewriter.Rewrite(candidate.Request.Body, upstreamModel, candidate.Request.Stream, out choices);
                var suffix = CompletionSuffix(candidate);

                if (invocation is not null)
                {
                    using var request = MakeUpstreamRequest(engine, body, suffix, ticket);
                    await invocation.RunAsync(request, response =>
                    {
                        cts.Token.ThrowIfCancellationRequested();
                        return FinishWithResponseAsync(engine, candidate, response, upstreamModel, choices, gate: null,
                            executionToken, cts.Token);
                    }, ReportExecutionFailure, cts.Token, invocation.VerifiedCredentialEpoch).ConfigureAwait(false);
                    return;
                }

                if (BeforeForwardAdmissionForTests is { } beforeForward)
                    await beforeForward(ticket, cts.Token).ConfigureAwait(false);
                if (!engine.TryBeginForward(cts.Token, candidate.HasProfileSelection))
                {
                    Fail(ticket, "cancelled", "cancelled");
                    return;
                }
                ownsForward = true;
                if (engine.AfterForwardAdmissionForTests is { } afterAdmission)
                    await afterAdmission().ConfigureAwait(false);

                await engine.VerifyRequestedProfileAsync(candidate, cts.Token).ConfigureAwait(false);
                StartToolContinuationForward(candidate, engine, suffix);

                // The cap bounds the wait for the engine to *answer*: the whole response body for a
                // non-stream call, the first byte of the body for a stream. Response headers are not an
                // answer — an engine may send 200 and then go quiet, and holding a slot, a ticket and a
                // caller through that is what this cap exists to prevent. Once the owed bytes are in hand
                // the gate is disarmed and a long generation runs to its end: one gate per request, not
                // per token.
                var responseTimeout = engine.ResponseTimeout;
                if (responseTimeout is null)
                {
                    using var res = await SendAsync(engine, body, suffix, candidate, servingProof, cts.Token)
                        .ConfigureAwait(false);
                    await FinishWithResponseAsync(engine, candidate, res, upstreamModel, choices, gate: null,
                        executionToken, cts.Token).ConfigureAwait(false);
                }
                else
                {
                    // The gate must NOT share the caller's token: cancelling that token would complete the
                    // delay, Task.WhenAny would report the delay as the winner, and a caller who hung up
                    // would be answered `engine_timeout` instead of `cancelled`. It runs on its own source,
                    // which is disarmed when the request ends or when the engine delivers what it owed.
                    using var gate = new ResponseGate(responseTimeout.Value, ResponseTimeoutClockForTests, AutomaticWriterBudget(candidate));
                    var delay = Task.Delay(Timeout.Infinite, gate.Token);
                    var send = SendAsync(engine, body, suffix, candidate, servingProof, cts.Token, gate);
                    HttpResponseMessage? res = null;
                    bool silent;
                    try
                    {
                        if (await Task.WhenAny(send, delay).ConfigureAwait(false) == send)
                        {
                            try
                            {
                                res = await send.ConfigureAwait(false);
                                await FinishWithResponseAsync(engine, candidate, res, upstreamModel, choices, gate,
                                    executionToken, cts.Token).ConfigureAwait(false);
                                silent = false;
                            }
                            catch (Exception error) when (error is not RouterRequestException { Code: "deadline_exceeded" } &&
                                gate.Tripped && !cts.IsCancellationRequested &&
                                (res is not null || candidate.AutomaticFit is not null || candidate.Request.Options?.NumericContextMinimum is not null))
                            {
                                // The gate tripped while the body was still owed. The caller did not go
                                // away and the engine is not unreachable: it answered and then stalled.
                                // Whether the read reports that as cancellation or as a broken connection
                                // depends on the handler, so the ceiling — not the exception type — decides.
                                silent = true;
                            }
                        }
                        else
                        {
                            silent = true;
                        }
                    }
                    finally
                    {
                        writerWinsAnswerPhase = AutomaticWriterDeadlineWins(candidate, gate);
                        gate.Dispose();      // always disarm: no pending timer outlives the request
                        _ = delay.ContinueWith(static t => _ = t.Exception, TaskScheduler.Default);
                        res?.Dispose();
                        if (res is null)
                        {
                            ownsForward = false;
                            lateForwardOwnsLocalLease = true;
                            _ = DisposeLateForwardAsync(engine, send, candidate, journalOwned);
                        }
                    }

                    if (silent)
                    {
                        cts.Cancel();          // release the connection to the engine that never answered
                        if (execCts.IsCancellationRequested || _shutdownToken.IsCancellationRequested ||
                            candidate.AutomaticFit is not null && candidate.CallerToken.IsCancellationRequested &&
                            !AutomaticWriterDeadlineElapsed(candidate))
                        {
                            // Somebody upstream gave up before the ceiling did, and their reason is the
                            // honest one: a request the caller abandoned stays `cancelled` even when the
                            // engine's handler ignored the cancellation we sent and the ceiling fired first.
                            Fail(ticket, "cancelled", "cancelled");
                            return;
                        }
                        if (writerWinsAnswerPhase == true)
                        {
                            var expired = ProtectedFitDeadline();
                            Fail(ticket, expired.Code, expired.Message);
                            return;
                        }

                        ticket.ObserveStreamRefusal();
                        Fail(ticket, "engine_timeout", ResponseTimeoutMessage(engine, ticket, responseTimeout.Value));
                        return;
                    }
                }
            }
            finally
            {
                if (ownsForward) engine.EndForward(candidate.HasProfileSelection);
                if (ticket.OwnedPolicy is null && engine.DirectChat is null) engine.RecordPrefix(candidate.Messages());
            }
        }
        catch (Exception ex)
        {
            ReportExecutionFailure(ex);
        }
        finally
        {
            try
            {
                if (!lateForwardOwnsLocalLease && !optInOwnsInvocation) ReleaseToolContinuationPhysical(candidate, engine);
                if (!optInOwnsInvocation)
                    await AbortUnstartedInvocationAsync(ticket, invocation).ConfigureAwait(false);
            }
            finally
            {
                ReleaseLogical();
            }
        }

        void ReportExecutionFailure(Exception error)
        {
            if (candidate.AutomaticFit is not null && (execCts.IsCancellationRequested || _shutdownToken.IsCancellationRequested) &&
                error is OperationCanceledException or RouterRequestException { Code: "deadline_exceeded" })
                Fail(ticket, "cancelled", "cancelled");
            else if (error is OperationCanceledException && (writerWinsAnswerPhase ?? AutomaticWriterDeadlineElapsed(candidate)))
            {
                var expired = ProtectedFitDeadline();
                Fail(ticket, expired.Code, expired.Message);
            }
            else if (error is OperationCanceledException) Fail(ticket, "cancelled", "cancelled");
            else if (error is RouterRequestException refusal) Fail(ticket, refusal.Code, refusal.Message);
            else Fail(ticket, "engine_unreachable", engine.DirectChat is not null ? "the configured chat exchange failed" :
                ticket.OwnedPolicy is not null ? "the private upstream exchange failed" : error.Message);
        }

        void ReleaseLogical()
        {
            var transportOwnsEngine = (journalOwned || engine.DirectChat is not null) && optInOwnsInvocation;
            if (!transportOwnsEngine && !(journalOwned && lateForwardOwnsLocalLease)) EndEngineOnce();
            if (!optInOwnsInvocation && (!journalOwned || !lateForwardOwnsLocalLease))
                ReleaseExecutionCancellation(ticket);
            DecrementOnce();
            SignalDispatch();          // a retained physical sender issues its own wake after release
            if (!lateForwardOwnsLocalLease && !optInOwnsInvocation) RetireOwnedPreparation(ticket);
        }
    }

    private void ReportAdmissionCleanupFailure(ExactTicketAdmission.Claim claim, Exception error) =>
        _events.Append(new RouterEvent
        {
            Kind = "request.cleanup_failed",
            ThreadId = claim.Ticket.ThreadId, OwnerGroup = claim.Ticket.OwnedPolicy?.Key,
            TicketId = claim.Ticket.Id,
            Engine = claim.Target.Engine,
            Model = claim.Target.Model,
            Reason = error.Message,
        });

    private async Task DisposeLateForwardAsync(EngineRuntime engine, Task<HttpResponseMessage> send,
        QueuedRequest candidate, bool keepOwnedSlot)
    {
        try
        {
            using var response = await send.ConfigureAwait(false);
        }
        catch (Exception)
        {
            // The logical ticket already owns the timeout/error outcome. Observe this late
            // send and retain the local client through response disposal.
        }
        finally
        {
            engine.EndForward(candidate.HasProfileSelection);
            ReleaseToolContinuationPhysical(candidate, engine);
            if (keepOwnedSlot)
            {
                EndEngineRequest(candidate, engine, invocation: null);
                ReleaseExecutionCancellation(candidate.Ticket);
                SignalDispatch();
            }
            RetireOwnedPreparation(candidate.Ticket);
        }
    }

    private async Task<HttpResponseMessage> SendAsync(
        EngineRuntime engine, byte[] body, string suffix, QueuedRequest candidate, SwitchServingProof? proof,
        CancellationToken ct, ResponseGate? gate = null)
    {
        var automatic = candidate.AutomaticFit;
        var floor = automatic is null ? candidate.Request.Options?.NumericContextMinimum : candidate.ExplicitContextMinimum;
        var writerBudget = AutomaticWriterBudget(candidate);
        using var writerCutoff = writerBudget is { } remaining
            ? new CancellationTokenSource(remaining <= TimeSpan.Zero ? TimeSpan.Zero : remaining, _clock)
            : null;
        using var fitLifetime = floor is not null && gate is not null
            ? writerCutoff is null ? CancellationTokenSource.CreateLinkedTokenSource(ct, gate.Token)
                : CancellationTokenSource.CreateLinkedTokenSource(ct, gate.Token, writerCutoff.Token)
            : null;
        var forwardToken = fitLifetime?.Token ?? ct;
        RequireOwnedDispatchRoute(candidate, engine);
        if (UsesOwnedJournal(candidate.Ticket, engine))
        {
            if (Volatile.Read(ref candidate.Ticket.PrivatePreparation) is not { Ready: true, Attempt: { } attempt } prepared ||
                !ReferenceEquals(prepared.Engine, engine))
                throw new RouterRequestException("policy_route_denied", "the owned private route preparation is no longer eligible");
            if (_workstationRoute is not null)
                attempt.BindLocalLease(candidate.LocalLease ?? throw new RouterRequestException(
                    "policy_route_denied", "the shared private request has no active local lease"));
            return await ForwardAsync(attempt.Request).ConfigureAwait(false);
        }
        using var direct = MakeUpstreamRequest(engine, body, suffix, candidate.Ticket, freezeBody: automatic is not null);
        try { return await ForwardAsync(direct).ConfigureAwait(false); }
        catch (OperationCanceledException) when (WriterFitExpired()) { throw ProtectedFitDeadline(); }

        bool WriterFitExpired() =>
            (writerCutoff?.IsCancellationRequested == true || AutomaticWriterDeadlineElapsed(candidate)) &&
            (gate?.HasElapsed != true || gate.WriterDeadlineFirst);

        void RequireFitTime()
        {
            if (WriterFitExpired()) throw ProtectedFitDeadline();
            if (!AutomaticWriterDeadlineElapsed(candidate)) ct.ThrowIfCancellationRequested();
            if (gate?.HasElapsed == true)
                throw new RouterRequestException("engine_timeout",
                    ResponseTimeoutMessage(engine, candidate.Ticket, engine.ResponseTimeout!.Value));
            forwardToken.ThrowIfCancellationRequested();
        }

        async Task<HttpResponseMessage> ForwardAsync(HttpRequestMessage request)
        {
            var ticket = candidate.Ticket;
            MayaFitEvidence? bound = null;
            if (floor is { } minimum)
            {
                if (!SupportsNumericCandidate(engine, ticket.DispatchModel, ticket.OwnedPolicy, automatic is not null) ||
                    suffix != "chat/completions" || request.Content is null)
                    throw MayaContextFit.Unavailable();
                RequireFitTime();
                var selected = candidate.SelectedFit;
                if (automatic is not null && (selected?.NativePlan is null || !engine.HasCurrentMayaFit(ticket.DispatchModel, selected, candidate.LocalLease)))
                    throw MayaContextFit.Unavailable();
                var frozen = automatic?.Body ?? await request.Content.ReadAsByteArrayAsync(forwardToken).ConfigureAwait(false);
                if (automatic is not null) await engine.EnterMayaPlanAsync(forwardToken).ConfigureAwait(false);
                MayaFitEvidence fit;
                try
                {
                    fit = await engine.ProveMayaFitAsync(ticket.DispatchModel, minimum, frozen, ticket.OwnedPolicy, candidate.LocalLease,
                        RequireFitAuthority, forwardToken, automatic, selected?.Capability).ConfigureAwait(false);
                }
                finally
                {
                    if (automatic is not null)
                    {
                        engine.ExitMayaPlan();
                        SignalDispatch();
                    }
                }
                RequireFitTime();
                RequireOwnedDispatchRoute(candidate, engine);
                if (!engine.HasCurrentMayaFit(ticket.DispatchModel, fit, candidate.LocalLease)) throw MayaContextFit.Unavailable();
                if (automatic is not null)
                {
                    if (fit.NativePlan is not { } plan || selected!.NativePlan != plan || selected.Required != fit.Required)
                        throw MayaContextFit.Unavailable();
                    request.Headers.Add(MayaContextFit.NativeHeader, plan);
                    bound = fit;
                }
                Volatile.Write(ref ticket.ContextFit, automatic is null ? fit : fit with { NativePlan = null });
            }
            if (RecordWriterDirectUse(ticket, engine.Name, request.RequestUri!, body) is not null)
            {
                try
                {
                    ct.ThrowIfCancellationRequested();
                    RequireOwnedDispatchRoute(candidate, engine);
                }
                catch (Exception)
                {
                    FinishWriterDirectUse(ticket);
                    throw;
                }
            }
            try
            {
                var client = floor is not null ? engine.MayaFitHttp : ticket.OwnedPolicy is not null
                    ? engine.OwnedInferenceHttp : ticket.PrivateOnly ? engine.PrivateInferenceHttp : engine.InferenceHttp;
                if (bound is not null)
                {
                    BeforeAutomaticFitSendForTests?.Invoke(ticket);
                    RequireFitAuthority();
                    if (!engine.HasCurrentMayaFit(ticket.DispatchModel, bound, candidate.LocalLease)) throw MayaContextFit.Unavailable();
                    RequireFitTime();
                }
                else if (floor is not null) RequireFitTime();
                if (candidate.UsesPreferredProfile && !engine.RequestedProfileReady(candidate))
                    throw EngineRuntime.ProfileNoLongerReady();
                if (candidate.Request.Options?.Profile is null)
                    engine.RequireHostedModelFit(ticket.DispatchModel, candidate.RequiredContextTokens);
                var measured = ObservePhysicalForward(candidate, engine, proof, forwardToken);
                try
                {
                    var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, forwardToken).ConfigureAwait(false);
                    if (measured is not null) ticket.BindUsefulWorkResponse(measured, response);
                    return response;
                }
                catch
                {
                    if (measured is not null)
                        SettlePhysicalUsefulWork(ticket, ct.IsCancellationRequested ? TicketState.Cancelled : TicketState.Failed, measured);
                    throw;
                }
            }
            catch (Exception error) when (error is HttpRequestException or IOException && !ct.IsCancellationRequested)
            {
                candidate.Ticket.ObserveStreamRefusal();
                throw;
            }
        }

        void RequireFitAuthority()
        {
            RequireFitTime();
            if (automatic is not null)
            {
                RequireOwnedDispatchRoute(candidate, engine);
                if (!SupportsNumericCandidate(engine, candidate.Ticket.Model, candidate.Ticket.OwnedPolicy, automatic: true))
                    throw MayaContextFit.Unavailable();
            }
        }
    }

    private static string CompletionSuffix(QueuedRequest candidate) => !candidate.PrivateOnly &&
        (candidate.Ticket.OwnedPolicy is { } policy
            ? policy.Capability == PrivateDestinationCapability.Text : LooksLikeCompletion(candidate.Request.Body))
        ? "completions" : "chat/completions";

    private HttpRequestMessage MakeUpstreamRequest(EngineRuntime engine, byte[] body, string suffix, RouterTicket ticket,
        bool freezeBody = false)
    {
        // The suffix is composed against the endpoint path (EngineRuntime.Combine), so an endpoint
        // mounted under /v1 keeps it.
        var req = new HttpRequestMessage(HttpMethod.Post, engine.CompletionUri(suffix));
        if (engine.ApiKey is not null)
            req.Headers.TryAddWithoutValidation("Authorization", $"Bearer {engine.ApiKey}");
        var maySendThreadHint = ticket.OwnedPolicy is null ? engine.SendsThreadCacheHint :
            _ownedPolicy?.SendsThreadCacheHint(engine.Name) == true;
        if (maySendThreadHint &&
            !ticket.IsStateless && !string.IsNullOrWhiteSpace(ticket.ThreadId) && ticket.ThreadId != "anon")
            req.Headers.Add("X-Inference-Thread", ThreadCacheHint(engine.Name, ticket.ScopedThreadKey ?? ticket.ThreadId));
        req.Content = freezeBody ? new ReadOnlyMemoryContent(body) : new ByteArrayContent(body);
        req.Content.Headers.TryAddWithoutValidation("Content-Type", "application/json");
        engine.ApplyInferenceHeaders(req);
        return req;
    }

    private static string ThreadCacheHint(string engine, string threadId)
    {
        ReadOnlySpan<byte> domain = "AIR local inference thread v1"u8;
        int engineBytes = Encoding.UTF8.GetByteCount(engine);
        var input = new byte[checked(domain.Length + sizeof(int) + engineBytes + Encoding.UTF8.GetByteCount(threadId))];
        domain.CopyTo(input);
        BinaryPrimitives.WriteInt32BigEndian(input.AsSpan(domain.Length), engineBytes);
        var fields = input.AsSpan(domain.Length + sizeof(int));
        Encoding.UTF8.GetBytes(engine, fields);
        Encoding.UTF8.GetBytes(threadId, fields[engineBytes..]);
        Span<byte> digest = stackalloc byte[SHA256.HashSizeInBytes];
        SHA256.HashData(input, digest);
        return Convert.ToHexStringLower(digest);
    }

    /// <summary>What happens once the engine has answered: an error status becomes the router's own
    /// error contract, a stream is relayed frame by frame, a normal completion is returned as bytes.
    /// Split out so the capped and uncapped send paths cannot drift apart. `gate` is the response cap;
    /// for a non-streaming call it stays armed across the body read, and for a stream the pump disarms it
    /// at the first byte so a generation in progress is never truncated.</summary>
    private async Task FinishWithResponseAsync(EngineRuntime engine, QueuedRequest candidate,
        HttpResponseMessage res, string upstreamModel, ulong expectedChoices, ResponseGate? gate,
        CancellationToken? defaultExecutionToken, CancellationToken ct)
    {
        var ticket = candidate.Ticket;
        // The body is the answer, so the cap covers the body: linked with the caller's token so an abort
        // still ends as cancelled rather than as a timeout.
        using var bodyLink = gate is null
            ? null
            : CancellationTokenSource.CreateLinkedTokenSource(ct, gate.Token);
        var bodyCt = bodyLink?.Token ?? ct;

        if (!res.IsSuccessStatusCode)
        {
            ticket.ObserveStreamRefusal();
            if (ticket.OwnedPolicy is not null)
            {
                // Response status alone is not proof that an ambiguous private attempt settled.
                gate?.Pass();
                Fail(ticket, "engine_error", "the private upstream refused the request");
                return;
            }
            const int errorBodyCeiling = 256;
            var errBody = new byte[errorBodyCeiling];
            using var errorStream = await res.Content.ReadAsStreamAsync(bodyCt).ConfigureAwait(false);
            var errorBytesRead = await errorStream.ReadAtLeastAsync(errBody, errorBodyCeiling,
                throwOnEndOfStream: false, cancellationToken: bodyCt).ConfigureAwait(false);
            // The excerpt is in hand, so pass the response gate *before* the terminal call. Otherwise a
            // failure inside Fail/event work could be caught by the ceiling filter and blamed on the engine.
            gate?.Pass();
            Fail(ticket, "engine_error",
                $"{(int)res.StatusCode}: {System.Text.Encoding.UTF8.GetString(errBody.AsSpan(0, errorBytesRead))}");
            return;
        }

        var cost = engine.Accounting is { } plan ? new ProviderCostObservation(plan, res.Headers) : null;
        if (ticket.IsStreamingRequest)
        {
            var channel = ticket.StreamChannel!;
            DefaultStreamShutdown? shutdown = null;
            if (defaultExecutionToken is { } execution && ticket.IsHttpStream &&
                ticket.HttpDelivery is null && engine.StreamIdleTimeout is null)
            {
                var observe = DefaultStreamReadObservedForTests;
                shutdown = new DefaultStreamShutdown(ct, _shutdownToken, execution, candidate.CallerToken,
                    observe is null ? null : (arm, observation) => observe(ticket.Id, arm, observation));
            }
            using var registration = shutdown?.Register() ?? default;
            var observer = StartStreamObservation(ticket, upstreamModel, expectedChoices,
                candidate.ToolContinuationAttempt?.Resident is not null, ticket.HasUsefulWorkFor(res));
            var error = await PumpStreamAsync(engine, ticket, res.Content, channel, observer, gate, ct, shutdown: shutdown, cost: cost)
                .ConfigureAwait(false);
            // The ticket's terminal transition closes the channel after the safe prefix is queued.
            if (shutdown?.Qualified == true) Fail(ticket, "cancelled", "cancelled", defaultStreamReadShutdown: true);
            else if (error is not null) Fail(ticket, "engine_error", error);
            else if (observer.SawError) Fail(ticket, "engine_error", SemanticStreamObserver.ReportedError, suppressTerminalFrame: true);
            else
            {
                if (!ct.IsCancellationRequested) StageToolContinuation(candidate, observer.GetToolContinuationOutput(), observer.ReportedToolFinish);
                Complete(ticket, continuationParent: candidate);
            }
        }
        else
        {
            var bytes = await res.Content.ReadAsByteArrayAsync(bodyCt).ConfigureAwait(false);
            if (ticket.HasUsefulWorkFor(res))
            {
                var endedAt = _clock.GetTimestamp();
                ticket.AddBufferedUsefulWork(InferenceWorkEvidence.ReadBuffered(bytes, upstreamModel) with { UpstreamEndedAt = endedAt });
            }
            if (cost is not null && bytes.Length <= 1024 * 1024)
                ObserveBufferedCost(ticket, engine.Name, upstreamModel, cost, bytes);
            FinishWriterDirectUse(ticket);
            ticket.PrivateAttempt?.ObserveTerminal();
            gate?.Pass();      // owed bytes delivered: the ceiling is spent before any terminal work
            if (!ct.IsCancellationRequested && candidate.ToolContinuationAttempt?.Resident is not null)
            {
                var proof = ToolContinuationTranscript.Buffered(bytes, upstreamModel, out var reportedToolFinish);
                StageToolContinuation(candidate, proof, reportedToolFinish);
            }
            Complete(ticket, bytes, continuationParent: candidate);
        }
    }

    private SemanticStreamObserver StartStreamObservation(RouterTicket ticket, string upstreamModel, ulong expectedChoices,
        bool observeToolContinuation = false, bool observeUsefulWork = false)
    {
        var observer = new SemanticStreamObserver(_clock, upstreamModel, expectedChoices,
            observeToolContinuation: observeToolContinuation, observeUsefulWork: observeUsefulWork);
        ticket.AttachStreamObserver(observer);
        return observer;
    }

    /// <summary>The response cap as a gate on the bytes the engine owes. Armed with the configured
    /// ceiling; <see cref="Pass"/> disarms it once those bytes are in hand. Disarming is a cancel, so
    /// <see cref="Tripped"/> is what tells "the engine went quiet" apart from "we let the timer go" —
    /// and a caller's own cancellation lives on a different token entirely, which is what keeps a client
    /// that hangs up reported as cancelled.</summary>
    private static string ResponseTimeoutMessage(EngineRuntime engine, RouterTicket ticket, TimeSpan duration) =>
        $"engine {WireText.Ident(engine.Name)} sent no response to {WireText.Ident(ticket.Model)} within " +
        $"{duration.TotalMilliseconds.ToString(CultureInfo.InvariantCulture)} ms";

    private sealed class ResponseGate : IDisposable
    {
        private readonly CancellationTokenSource _cts;
        private readonly TimeProvider _clock;
        private readonly long _started;
        private readonly TimeSpan _duration;
        private int _passed;

        public ResponseGate(TimeSpan dueIn, TimeProvider clock, TimeSpan? writerBudget = null)
        {
            _clock = clock;
            _started = clock.GetTimestamp();
            _duration = dueIn;
            _cts = new CancellationTokenSource(dueIn, clock);
            WriterDeadlineFirst = writerBudget <= dueIn;
        }
        public bool HasElapsed => Volatile.Read(ref _passed) == 0 && _clock.GetElapsedTime(_started) >= _duration;
        public bool WriterDeadlineFirst { get; }
        public CancellationToken Token => _cts.Token;
        public void Pass() { Interlocked.Exchange(ref _passed, 1); _cts.Cancel(); }
        public bool Tripped => Volatile.Read(ref _passed) == 0 && _cts.IsCancellationRequested;
        public void Dispose() => _cts.Dispose();
    }

    private async Task<string?> PumpStreamAsync(EngineRuntime engine, RouterTicket ticket, HttpContent content,
        Channel<ReadOnlyMemory<byte>> channel, SemanticStreamObserver observer, ResponseGate? gate, CancellationToken ct,
        StreamReadLifetime? lifetime = null, DefaultStreamShutdown? shutdown = null, DirectChatResponse? directChat = null,
        ProviderCostObservation? cost = null)
    {
        var firstToken = false;
        // The response ceiling applies to the first raw byte. The first complete SSE block can
        // arrive later, after the gate is disarmed, while the HTTP relay still sends keepalives.
        using var firstReadLink = gate is null
            ? null
            : CancellationTokenSource.CreateLinkedTokenSource(ct, gate.Token);
        var firstReadCt = directChat?.Token ?? firstReadLink?.Token ?? ct;
        var relayToken = directChat?.Token ?? ct;
        var buffer = new byte[16384];
        var writerHeldDone = false;
        var blocks = new SseBlockBuffer(observer: observer, filter: directChat is not null ? directChat.Filter :
            ticket.WriterDurable ? FilterWriterTerminal : cost is not null ? cost.ObserveBlock : null);
        // Stream acquisition is inside the ceiling too: with ResponseHeadersRead the content object exists
        // before any byte does, and a handler that builds the stream lazily must not be able to stall the
        // request before the first gated read happens.
        Stream stream;
        try
        {
            stream = lifetime is null
                ? await content.ReadAsStreamAsync(firstReadCt).ConfigureAwait(false)
                : await lifetime.AcquireAsync(content, firstReadCt).ConfigureAwait(false);
        }
        catch (Exception error) when (!ct.IsCancellationRequested &&
            (error is not OperationCanceledException || gate?.Tripped == true))
        {
            observer.End(StreamInputEnd.Fault);
            throw;
        }
        using var ownedStream = lifetime is null ? stream : null;
        var delivery = ticket.HttpDelivery;
        var readCancelled = false;
        while (true)
        {
            if (delivery is not null)
                await delivery.WaitForSpaceAsync(relayToken).ConfigureAwait(false);
            int read;
            long arm = 0;
            try
            {
                var readToken = directChat?.Token ?? (firstToken ? ct : firstReadCt);
                if (lifetime is null)
                {
                    var pending = stream.ReadAsync(buffer, readToken);
                    if (shutdown is { PublishedBlock: true } && !pending.IsCompleted)
                        arm = shutdown.TryArm();
                    read = await pending.ConfigureAwait(false);
                }
                else
                {
                    read = await lifetime.ReadAsync(stream, buffer, firstToken, readToken).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException error)
            {
                if (directChat?.TimedOut == true && !ct.IsCancellationRequested) throw directChat.Timeout();
                if (arm != 0 && shutdown!.ObserveResult(arm, 0, error)) return null;
                // Preserve the first-byte deadline path. Otherwise a stopped read still has to
                // account for any bytes already staged, after checking caller cancellation below.
                if (!firstToken && gate is not null && gate.Tripped)
                {
                    if (!ct.IsCancellationRequested) observer.End(StreamInputEnd.Fault);
                    throw;
                }
                readCancelled = true;
                break;
            }
            catch (Exception error)
            {
                if (arm != 0) shutdown!.ObserveResult(arm, 0, error);
                if (!ct.IsCancellationRequested) observer.End(StreamInputEnd.Fault);
                throw;
            }
            if (arm != 0 && shutdown!.ObserveResult(arm, read)) return null;
            if (read == 0) break;
            if (!firstToken)
            {
                firstToken = true;
                var firstRawByte = observer.ObserveRawByte();
                directChat?.ObserveRaw();
                gate?.Pass();
                _events.Append(new RouterEvent
                {
                    Kind = "request.streaming_first_token",
                    ThreadId = ticket.ThreadId, OwnerGroup = ticket.OwnedPolicy?.Key,
                    TicketId = ticket.Id,
                    Engine = engine.Name,
                    Value = (long)firstRawByte.TotalMilliseconds,
                });
            }
            var heldTerminal = directChat?.HasTerminal == true;
            var heldWriterTerminal = writerHeldDone;
            var (complete, limitExceeded) = blocks.Append(buffer.AsSpan(0, read));
            if (directChat is not null)
            {
                await directChat.RelayAsync(blocks, complete, heldTerminal, PublishAsync).ConfigureAwait(false);
                if (limitExceeded) throw DirectChatProtocol.BadResponse();
                continue;
            }
            if (ticket.OwnedPolicy is not null && observer.SawError)
            {
                observer.End(StreamInputEnd.Fault);
                return SemanticStreamObserver.ReportedError;
            }
            // A recoverable response publishes the semantic terminal only after the
            // downstream prefix flushed and the outcome was anchored. Keep its frame
            // outside the relay and reject any subsequent semantic output.
            if (ticket.WriterDurable)
            {
                if (blocks.RefusedBlock) return "upstream emitted data after the stream terminator";
                if (heldWriterTerminal) complete = default;
                else if (blocks.TerminalOffset is { } terminal) complete = complete[..terminal];
            }
            if (!complete.IsEmpty)
            {
                await PublishAsync(complete).ConfigureAwait(false);
                if (shutdown is not null) shutdown.PublishedBlock = true;
            }
            if (limitExceeded)
            {
                ct.ThrowIfCancellationRequested();
                observer.End(StreamInputEnd.Fault);
                return "upstream SSE block exceeded 1 MiB before its blank delimiter";
            }
        }

        // Caller cancellation takes precedence over classifying the upstream ending.
        ct.ThrowIfCancellationRequested();
        if (blocks.HasIncompleteBlock)
        {
            observer.End(StreamInputEnd.Torn);
            return "upstream SSE stream ended before a blank delimiter";
        }
        if (directChat is not null)
        {
            if (readCancelled) throw DirectChatProtocol.BadResponse();
            if (ticket.WriterDurable) ticket.WriterStreamTail = directChat.StageWriterTerminal();
            else
            {
                var terminal = directChat.PublishTerminalAsync(channel.Writer, delivery);
                OnDirectTerminalPublishForTests?.Invoke();
                await terminal.ConfigureAwait(false);
            }
        }
        if (!readCancelled)
        {
            ticket.WriterStreamDone = writerHeldDone;
            FinishWriterDirectUse(ticket);
        }
        observer.End(readCancelled ? StreamInputEnd.UpstreamCancelledRead : StreamInputEnd.Eof);
        if (cost is not null && !readCancelled && observer.Snapshot() is
            { Outcome: SemanticStreamOutcome.Complete, ModelIdentity: not (StreamModelIdentity.Mismatch or StreamModelIdentity.Conflicting) } observed)
            ticket.InferenceCost = cost.Complete(ticket.Id, engine.Name,
                observed.ModelIdentity == StreamModelIdentity.Matched ? observed.ObservedModel : null);
        return null;

        async ValueTask PublishAsync(ReadOnlyMemory<byte> bytes)
        {
            if (delivery is null) await channel.Writer.WriteAsync(bytes, relayToken).ConfigureAwait(false);
            else await delivery.PublishAsync(channel.Writer, bytes, relayToken).ConfigureAwait(false);
            Previews?.Observe(ticket, bytes.Span);
        }

        SseBlockDecision FilterWriterTerminal(ReadOnlySpan<byte> payload, bool _)
        {
            if (writerHeldDone && !payload.IsEmpty) return SseBlockDecision.Refuse;
            if (!payload.SequenceEqual("[DONE]"u8)) return SseBlockDecision.Allow;
            writerHeldDone = true;
            return SseBlockDecision.HoldTerminal;
        }
    }

    private void Complete(RouterTicket ticket, byte[]? body = null, QueuedRequest? continuationParent = null)
    {
        if (!ticket.TryEnterTerminal()) return;
        if (!CommitWriterTerminal(ticket, TicketState.Completed, null)) return;
        ticket.DetachWaitHooks();
        RetainTerminalTicket(ticket);
        if (continuationParent is not null) SettleToolContinuationEvidence(continuationParent);
        ticket.StoreTerminalState(TicketState.Completed);
        SettlePhysicalUsefulWork(ticket, TicketState.Completed);
        Previews?.UpdateState(ticket);
        // Settle residency before the terminal event and before the caller is woken, so a reader that wakes
        // on its own ticket sees the claim already released or renewed.
        NoteResidencyEnd(ticket, body, failure: null);
        // Count the ticket finished BEFORE waking the caller: a caller that awaits its own ticket and
        // then reads /admin/status must see its own request accounted for, not a stale snapshot.
        var thread = TicketThread(ticket);
        if (thread is not null) Interlocked.Increment(ref thread.Completed);
        // And the same rule for the feed (§10): the terminal event is appended before the caller is
        // woken, so a client that awaits its own ticket and then replays its history (or tails
        // /admin/events) finds its ending already there instead of racing it.
        _events.Append(new RouterEvent
        {
            Kind = "request.completed",
            CommercialLiability = ticket.CommercialLiability,
            ThreadId = ticket.ThreadId, OwnerGroup = ticket.OwnedPolicy?.Key,
            TicketId = ticket.Id,
            Engine = ticket.Engine,
            Model = ticket.Model,
            UpstreamOutcome = ticket.StreamObservation?.OutcomeName,
            UpstreamEndReason = ticket.StreamObservation?.EndReasonName,
        });
        ticket.SignalTerminalStream();
        ticket.StreamChannel?.Writer.TryComplete();
        ticket.CompletionTcs.TrySetResult(body ?? []);
        SignalDispatch();
    }

    private void Fail(RouterTicket ticket, string code, string message, bool suppressTerminalFrame = false,
        bool defaultStreamReadShutdown = false, bool queueEndClaimed = false)
    {
        if (ticket.HttpDelivery is { } delivery)
        {
            if (ticket.IsTerminal) return;
            var outcome = delivery.Decide(new HttpStreamOutcome(code, message, suppressTerminalFrame), execution: ticket.ExecCts,
                queueEndClaimed: queueEndClaimed);
            if (!queueEndClaimed)
            {
                if (outcome.Code is not { } chosenCode) return;
                code = chosenCode;
                message = outcome.Message;
                suppressTerminalFrame = outcome.SuppressTerminalFrame;
            }
        }
        if (!ticket.TryEnterTerminal()) return;
        var terminal = code == "cancelled" ? TicketState.Cancelled : TicketState.Failed;
        if (!CommitWriterTerminal(ticket, terminal, code)) return;
        NoteResidencyEnd(ticket, default, code);
        ticket.SuppressTerminalFrame = suppressTerminalFrame;
        ticket.DefaultStreamReadShutdown = defaultStreamReadShutdown;
        // One terminal path, one ceiling. From here the same string is three caller-visible things at once —
        // <c>ticket.Error</c>, the <see cref="RouterRequestException"/> the HTTP writer turns into an error body,
        // and the error frame of a stream that already committed its 200 — plus the feed reason below. Some of it
        // the router wrote and cut piece by piece; some of it it did not write at all (an HTTP client's exception
        // text, an upstream sentence), so the ceiling goes on the finished sentence here, where it is true of every
        // consumer, rather than at one writer (§10).
        message = WireText.Bound(message, WireText.ReasonChars);
        ticket.DetachWaitHooks();
        RetainTerminalTicket(ticket);
        // Setting a terminal state can resolve StreamReady without a channel. Publish the error
        // details first so an HTTP relay woken by that path sees the same error as a channel reader.
        ticket.ErrorCode = code;
        ticket.Error = message;
        ticket.StoreTerminalState(terminal);
        SettlePhysicalUsefulWork(ticket, terminal);
        Previews?.UpdateState(ticket);
        _events.Append(new RouterEvent
        {
            Kind = code is "cancelled" ? "request.cancelled" : "request.failed",
            ThreadId = ticket.ThreadId, OwnerGroup = ticket.OwnedPolicy?.Key,
            TicketId = ticket.Id,
            Engine = ticket.Engine,
            Model = ticket.Model,
            Reason = message,
            UpstreamOutcome = ticket.StreamObservation?.OutcomeName,
            UpstreamEndReason = ticket.StreamObservation?.EndReasonName,
        });
        ticket.SignalTerminalStream();
        ticket.StreamChannel?.Writer.TryComplete();
        ticket.CompletionTcs.TrySetException(new RouterRequestException(code, message));
        SignalDispatch();
    }

    /// <summary>Terminal tickets stay lookups-able for a bounded window (the admin surface reads
    /// them after the fact), then the oldest are evicted so the dictionary cannot grow with traffic.</summary>
    private void RetainTerminalTicket(RouterTicket ticket)
    {
        lock (_ticketGate)
        {
            _terminalTickets.Enqueue(ticket.Id);
            while (_terminalTickets.Count > TicketRetention)
                _tickets.Remove(_terminalTickets.Dequeue());
        }
    }

    private RouterThread? TicketThread(RouterTicket ticket)
    {
        if (ticket.IsStateless) return null;
        lock (_gate) return _threads.GetValueOrDefault(ticket.ScopedThreadKey ?? ticket.ThreadId);
    }

    // ── helpers ─────────────────────────────────────────────────────────────

    private string NewTicketId() => $"t{Interlocked.Increment(ref _seq):x8}-{Random.Shared.Next(0xffff):x4}";

    internal static long? ReadOrdinaryModelWindow(ConfigurationGeneration generation, EngineRuntime engine,
        EngineCapability capability, string model)
    {
        if (!capability.Healthy || capability.SwitchingToward is not null ||
            !capability.ModelContextWindows.TryGetValue(model, out var window) || !CanForwardExactModel(engine, model)) return null;
        if (!generation.ModelListNames.TryGetValue(model, out var spelling) ||
            spelling.Equals(model, StringComparison.OrdinalIgnoreCase)) return window;
        // Keep the legacy collision suppression for ordinary rows. Explicit placements
        // can expose their own evidence because they bind both the engine and concrete model.
        var placement = new ModelPlacement(engine.Name, engine.CanonicalModel(model) ?? model);
        return generation.Settings.LogicalModels.Values.Any(selector => selector.Placements.Contains(placement)) ? window : null;
    }

    private static IReadOnlyDictionary<string, long>? ReadOrdinaryModelWindows(ConfigurationGeneration generation,
        EngineRuntime engine, EngineCapability capability)
    {
        Dictionary<string, long>? windows = null;
        foreach (var (model, _) in capability.ModelContextWindows)
            if (ReadOrdinaryModelWindow(generation, engine, capability, model) is { } window)
                (windows ??= new(StringComparer.Ordinal)).Add(model, window);
        return windows;
    }

    internal static long? ReadScopedModelWindow(EngineRuntime engine, EngineCapability capability, string model)
    {
        if (!capability.Healthy || capability.SwitchingToward is not null || engine.DirectChat is not null ||
            !capability.ModelRoster.Contains(model, StringComparer.OrdinalIgnoreCase) ||
            !CanForwardExactModel(engine, model)) return null;
        var tokens = engine.UsesHostedModelWindows ? engine.ReadHostedModelWindow(capability, model) : capability.Serving.WindowFor(model);
        return tokens > 0 ? tokens : null;
    }

    private static string ResolveCanonical(string requested, ConfigurationGeneration generation, bool privateOnly = false)
    {
        var exactNames = privateOnly ? generation.PrivateExactNames : generation.ExactNames;
        var aliases = privateOnly ? generation.PrivateAliases : generation.Aliases;
        if (exactNames.TryGetValue(requested, out var exact)) return exact;
        if (aliases.TryGetValue(requested, out var mapped)) return mapped ??
            throw new RouterRequestException("model_unavailable", "the model alias is ambiguous; use an exact model or declared logical selector");
        foreach (var e in generation.Engines.Values)
        {
            if (privateOnly && !e.AllowsPrivateInference(requested)) continue;
            var canonical = e.CanonicalModel(requested);
            if (canonical is not null) return canonical;
        }
        return requested;
    }

    /// <summary>Cheap context-demand estimate when the client does not declare one:
    /// prompt chars / chars_per_token_estimate, rounded up (excludes requested output; the
    /// scheduler ladder decision is deliberately conservative on the prompt side).</summary>
    internal static long EstimateContextTokens(long promptChars, double charsPerToken)
    {
        if (promptChars <= 0) return 0;
        var divisor = charsPerToken < 1.0 ? 1.0 : charsPerToken;
        var estimate = promptChars / divisor;
        if (estimate >= long.MaxValue) return long.MaxValue;
        return (long)Math.Ceiling(estimate);
    }

        /// <summary>Token-proxy: total prompt chars (messages content or legacy prompt), from the raw body.</summary>
    internal static long PromptCharsProbe(ReadOnlyMemory<byte> body) => PromptCharsProbe(body, false, out _);

    private static long PromptCharsProbe(ReadOnlyMemory<byte> body, bool stream, out string? preview)
    {
        preview = null;
        try
        {
            using var doc = JsonDocument.Parse(body);
            long total = 0;
            if (doc.RootElement.ValueKind == JsonValueKind.Object)
            {
                if (doc.RootElement.TryGetProperty("messages", out var msgs) && msgs.ValueKind == JsonValueKind.Array)
                {
                    var latest = stream ? new StringBuilder() : null;
                    total += SumContent(msgs, latest);
                    preview = latest?.ToString();
                }
                if (doc.RootElement.TryGetProperty("prompt", out var prompt))
                {
                    if (prompt.ValueKind == JsonValueKind.String) total += prompt.GetString()?.Length ?? 0;
                    else if (prompt.ValueKind == JsonValueKind.Array) total += SumContent(prompt);
                }
            }
            return total;
        }
        catch
        {
            return 0;
        }
    }

    private static long SumContent(JsonElement array, StringBuilder? latest = null)
    {
        long total = 0;
        foreach (var m in array.EnumerateArray())
        {
            if (m.ValueKind != JsonValueKind.Object) continue;
            bool capture = latest is not null && m.TryGetProperty("role", out var role) &&
                role.ValueKind == JsonValueKind.String && role.ValueEquals("user");
            if (capture) latest!.Clear();
            if (m.TryGetProperty("content", out var content))
            {
                if (content.ValueKind == JsonValueKind.String)
                    total += CountText(content, capture ? latest : null);
                else if (content.ValueKind == JsonValueKind.Array)
                {
                    foreach (var part in content.EnumerateArray())
                    {
                        if (part.ValueKind == JsonValueKind.Object &&
                            part.TryGetProperty("text", out var text) &&
                            text.ValueKind == JsonValueKind.String)
                            total += CountText(text, capture ? latest : null);
                    }
                }
            }
        }
        return total;
    }

    private static int CountText(JsonElement element, StringBuilder? preview)
    {
        var value = element.GetString()!;
        if (preview is not null && value.Length > 0)
        {
            const int limit = 2048;
            int room = limit - preview.Length;
            preview.Append(value.AsSpan(0, Math.Min(room, value.Length)));
            if (value.Length > room)
            {
                preview.Length = limit - 1;
                if (char.IsHighSurrogate(preview[^1])) preview.Length--;
                preview.Append('…');
            }
        }
        return value.Length;
    }

    internal static bool LooksLikeCompletion(ReadOnlyMemory<byte> body)
    {
        try
        {
            using var doc = JsonDocument.Parse(body);
            return doc.RootElement.ValueKind == JsonValueKind.Object &&
                   doc.RootElement.TryGetProperty("prompt", out _);
        }
        catch
        {
            return false;
        }
    }

    public ValueTask DisposeAsync()
    {
        // A queued ticket has no execution to cancel, so it needs an explicit terminal transition;
        // without this its relays sit open until the process exits.
        List<QueuedRequest> pending;
        ConfigurationGeneration generation;
        Task? housekeeping;
        Task[] expansions;
        ConcurrencyIdleResident[] idleResidents;
        TaskCompletionSource completion;
        lock (_gate)
        {
            if (_shutdownCompletion is { } wait) return new ValueTask(wait.Task);
            completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _shutdownCompletion = completion;
            Volatile.Write(ref _closing, true);
            CloseToolContinuations();
            CloseResidency();
            CloseToolReturnSamples();
            _fairnessTimer?.Dispose();
            _fairnessTimer = null;
            _concurrencyDrainTimer?.Dispose();
            generation = CurrentGeneration;
            housekeeping = _reloadHousekeeping?.Task;
            expansions = [.. _concurrencyStartup.Values, .. _laneExpansions.Values.Select(static expansion => expansion.Work).OfType<Task>()];
            idleResidents = CaptureCleanConcurrencyResidents(generation);
            pending = [];
            foreach (var q in _queues.Values) pending.AddRange(q.DrainAll());
            _queues.Clear();
            foreach (var queued in pending)
            {
                ClearQueuedScheduling(queued.Ticket);
                queued.Ticket.DeferredQueueEnd ??= "cancelled";
            }
            pending.RemoveAll(queued => queued.Ticket.PendingEnqueuePublication);
        }
        _ = CompleteShutdownAsync(generation, housekeeping, expansions, idleResidents, pending, completion);
        return new ValueTask(completion.Task);
    }

    private async Task CompleteShutdownAsync(ConfigurationGeneration generation, Task? housekeeping, Task[] expansions,
        ConcurrencyIdleResident[] idleResidents, List<QueuedRequest> pending, TaskCompletionSource completion)
    {
        try
        {
            BeforeShutdownCancellationForTests?.Invoke();
            _admission?.Stop();
            _commercialCapacity?.Dispose();
            _commercialSpend?.Stop();
            _shutdown.Cancel();
            foreach (var queued in pending)
            {
                Fail(queued.Ticket, "cancelled", "router shutting down", queueEndClaimed: true);
                RetireOwnedPreparation(queued.Ticket, queued: true);
                RetireCommercialPreparation(queued.Ticket);
                ReleaseExecutionCancellation(queued.Ticket);
            }
            if (housekeeping is not null) await housekeeping.ConfigureAwait(false);
            if (expansions.Length != 0) await Task.WhenAll(expansions).ConfigureAwait(false);
            BeforeShutdownUnsubscribeForTests?.Invoke();
            _events.Unsubscribe(_wakeOnEngineState);
            foreach (var engine in generation.Engines.Values) await engine.DisposeAsync().ConfigureAwait(false);
            _shutdown.Dispose();
            if (_physicalTiming is { } history) await history.CloseAsync().ConfigureAwait(false);
            try { _concurrency?.SaveIdleResidents(idleResidents); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                // Restart remains conservative if shutdown could not record its idle proof.
            }
        }
        catch (Exception error)
        {
            completion.TrySetException(error);
            return;
        }
        completion.TrySetResult();
    }
}

public sealed class RouterRequestException(string code, string message) : Exception(message)
{
    public string Code { get; } = code;
}

public sealed record EngineStats
{
    public required string Engine { get; init; }
    public required bool Healthy { get; init; }
    public required string[] LoadedModels { get; init; }
    public required int Inflight { get; init; }
    public required string? SwitchingToward { get; init; }
    /// <summary>Serving profile inferred from the live context window (null = unknown).</summary>
    public string? ActiveProfile { get; init; }
    /// <summary>Context window the engine currently serves in tokens (0 = unreported).</summary>
    public long ActiveContextWindow { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyDictionary<string, long>? ObservedModelWindows { get; init; }
    /// <summary>Slots the engine advertises (0 = fall back to max_inflight_per_engine).</summary>
    public int ActiveSlots { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public TicketSnapshot[]? Requests { get; init; }
}

public sealed record ThreadStats
{
    public required string ThreadId { get; init; }
    public required ThreadPriority Priority { get; init; }
    public required double Weight { get; init; }
    public required long Enqueued { get; init; }
    public required long Completed { get; init; }
}

public sealed record RouterStats(
    EngineStats[] Engines,
    IReadOnlyDictionary<string, int> QueueDepths,
    ThreadStats[] Threads)
{
    /// <summary>Feed observer invocations that have thrown since startup (§6.1). A subscriber's exception is
    /// isolated by design — it must not reach the engine that emitted the event — so a broken observer is otherwise
    /// invisible: this count is what tells an operator that a live tail has stopped being delivered.</summary>
    public long FeedSubscriberFaults { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public CommercialCapacityStatus? CommercialCapacity { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public CommercialLiabilityStatus? CommercialLiability { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public HostInventoryRow[]? Hosts { get; init; }
}

/// <summary>Immutable projection of one ticket for the admin API (AOT-safe DTO).</summary>
public sealed record TicketSnapshot
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? CompletedSwitchSteps { get; init; }
    public required string Id { get; init; }
    public required string ThreadId { get; init; }
    public required string Model { get; init; }
    public required DateTimeOffset QueuedAt { get; init; }
    /// <summary>TicketState as string (avoids enum source-gen pitfalls in metadata mode).</summary>
    public required string State { get; init; }
    public string? Engine { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ModelVariant { get; init; }
    public string? ErrorCode { get; init; }
    public string? Error { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? QueueWaitReason { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? QueueWaitScope { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public QueueDispatchObservation? QueueDispatch { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? UpstreamOutcome { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? UpstreamEndReason { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public long? CurrentPolicyRevision { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? CurrentSensitivity { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? PolicyAdmissionState { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? PrivateAttemptMayHaveSent { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? WriterPhysicalState { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? CommercialMayHaveSent { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DirectChatEvidence? CommercialEvidence { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public TicketCostEvidence? InferenceCost { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? CommercialAttemptState { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public CommercialAttemptLiability? CommercialLiability { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public long? AttemptPolicyRevision { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? Sensitive { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? DestinationTrust { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ThreadTitle { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? TmuxSession { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ExactProfile { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? PreferredProfile { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? DispatchedProfile { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public long? RequiredContext { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public long? AllocatedContext { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? PhysicalSlots { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? AdmissionTarget { get; init; }
}

public interface IInferenceRouter : IAsyncDisposable
{
    RouterThread RegisterThread(string threadId, ThreadPriority priority, RouterThreadOptions? options = null);
    void SetThreadPriority(string threadId, ThreadPriority priority);
    ValueTask<RouterTicket> EnqueueAsync(string threadId, InferenceRequest request, CancellationToken ct = default);
    bool TryCancel(string ticketId);
    RouterStats GetStats();
    IAsyncEnumerable<RouterEvent> SubscribeEvents(RouterEventFilter? filter = null, CancellationToken ct = default);
}

/// <summary>Top-level "model" rewrite in a raw JSON body without reflection: parse, re-serialize
/// substituting the model property. Used to map aliases onto the engine's canonical id.</summary>
public static class ModelRewriter
{
    public static byte[] Rewrite(ReadOnlyMemory<byte> body, string model) => Rewrite(body, model, stream: false, out _);

    internal static byte[] Rewrite(ReadOnlyMemory<byte> body, string model, bool stream, out ulong expectedChoices)
    {
        expectedChoices = 0;
        try
        {
            using var doc = JsonDocument.Parse(body);
            using var ms = new MemoryStream(body.Length + 16);
            using (var writer = new Utf8JsonWriter(ms))
            {
                expectedChoices = WriteWithModel(doc.RootElement, writer, model, stream);
            }
            return ms.ToArray();
        }
        catch
        {
            expectedChoices = 0;
            return body.ToArray();
        }
    }

    private static ulong WriteWithModel(JsonElement element, Utf8JsonWriter writer, string model, bool stream)
    {
        if (element.ValueKind != JsonValueKind.Object)
        {
            element.WriteTo(writer);
            return 0;
        }
        writer.WriteStartObject();
        var wrote = false;
        var expectedChoices = stream ? 1UL : 0UL;
        var sawChoices = false;
        foreach (var p in element.EnumerateObject())
        {
            if (stream && p.NameEquals("n"))
            {
                expectedChoices = sawChoices ? 0 : SemanticStreamObserver.ExpectedChoices(p.Value);
                sawChoices = true;
            }
            if (p.Name == "model" && p.Value.ValueKind == JsonValueKind.String)
            {
                writer.WritePropertyName(p.Name);
                writer.WriteStringValue(model);
                wrote = true;
            }
            else
            {
                p.WriteTo(writer);
            }
        }
        if (!wrote)
        {
            writer.WritePropertyName("model");
            writer.WriteStringValue(model);
        }
        writer.WriteEndObject();
        return expectedChoices;
    }
}

internal static class QueuedRequestExtensions
{
    public static IReadOnlyList<string> Messages(this QueuedRequest q)
    {
        try
        {
            using var doc = JsonDocument.Parse(q.Request.Body);
            var messages = new List<string>();
            if (doc.RootElement.ValueKind == JsonValueKind.Object &&
                doc.RootElement.TryGetProperty("messages", out var msgs) &&
                msgs.ValueKind == JsonValueKind.Array)
            {
                foreach (var m in msgs.EnumerateArray())
                {
                    if (m.ValueKind == JsonValueKind.Object &&
                        m.TryGetProperty("content", out var c) &&
                        c.ValueKind == JsonValueKind.String)
                        messages.Add(c.GetString() ?? "");
                }
            }
            return messages;
        }
        catch
        {
            return [];
        }
    }
}
