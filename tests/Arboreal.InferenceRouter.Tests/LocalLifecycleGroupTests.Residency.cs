using System.Collections.Concurrent;
using System.Collections.Frozen;

namespace Arboreal.InferenceRouter.Tests;

public sealed partial class LocalLifecycleGroupTests
{
    private const string UnmatchedResidencyToolFinish =
        """{"choices":[{"index":0,"finish_reason":"tool_calls","message":{"content":null}}]}""";

    [Theory(Timeout = 20_000)]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task SameModelReturnPassesAProtectedProfileReplacement(bool customScheduler, bool activeUse)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        var ct = timeout.Token;
        var clock = new ReadinessDeadlineTests.ManualClock();
        using var backend = new ContinuationBackend(2, "model") { NCtx = 1024 };
        var parentAnswer = backend.Plan(UnmatchedResidencyToolFinish);
        var peerAnswer = activeUse ? backend.Plan(OrdinaryFinish) : null;
        var returnAnswer = backend.Plan(OrdinaryFinish);
        var replacementAnswer = backend.Plan(OrdinaryFinish);
        var launches = new ConcurrentQueue<string>();
        var provider = new Provider { OnLaunch = target =>
        {
            var profile = target.Profile!;
            launches.Enqueue(profile.Name);
            backend.NCtx = profile.MaxContext;
            backend.TotalSlots = profile.MaxSlots;
        } };
        var engine = new EngineDefinition
        {
            Name = "model", Endpoint = new Uri("http://localhost:12750/v1"),
            Lifecycle = EngineLifecycleKind.Docker, LifecycleOwner = EngineLifecycleOwner.Router, LifecycleGroup = "shared",
            Docker = new DockerLifecycleConfig { Image = "fixture", RouterId = "fixture" },
            Health = new HealthProbeDefinition { Path = "/props", IntervalMs = 10_000 },
            Catalog = new Dictionary<string, EngineModelDefinition>
            {
                ["model"] = new() { Name = "model", Profile = "small", ServingProfiles =
                    [new() { Name = "small", MaxContext = 1024, MaxSlots = 2 },
                     new() { Name = "wide", MaxContext = 2048, MaxSlots = 2 }] },
            },
            ResponseTimeoutMs = 0, ToolContinuationGraceMs = 500,
        };
        await using var router = new RouterCore(new RouterConfig
        {
            AutoSwitch = true, Engines = new Dictionary<string, EngineDefinition> { ["model"] = engine },
            Scheduler = new() { MaxInflightPerEngine = 2 }, HttpHandlerFactory = _ => backend,
        }, customScheduler ? new DelegatingResidencyScheduler() : null, null, clock, lifecycleFactory: _ => provider);
        router.Start();
        var feed = new ContinuationFeed(router);
        var group = router.LocalGroup("model")!;

        var parent = await Enqueue("parent", 1024);
        await parentAnswer.Entered.Task.WaitAsync(ct);
        parentAnswer.Release();
        await parent.CompletionTask.WaitAsync(ct);
        await ConfigReloadWireTests.WaitUntilAsync(() => group.IsIdle && router.Engines["model"].Inflight == 0, ct);
        Assert.Equal("small", router.Engines["model"].ActiveProfile);
        var selected = new List<string> { parent.Id };
        RouterTicket? peer = null;
        if (peerAnswer is not null)
        {
            peer = await Enqueue(null, 1024);
            await peerAnswer.Entered.Task.WaitAsync(ct);
            selected.Add(peer.Id);
        }

        var grantProbed = 0;
        router.BeforeLocalDrainGrantForTests = _ => Interlocked.Increment(ref grantProbed);
        var replacement = await Enqueue("wide", 2048);
        await feed.WaitAsync(replacement, "resident_chain_open", ct);
        Assert.Equal(activeUse, Volatile.Read(ref grantProbed) != 0);
        Assert.Null(group.ReadDrainInterest().Owner);
        Assert.Equal("small", Assert.Single(launches));

        var child = await Enqueue("parent", 1024);
        await returnAnswer.Entered.Task.WaitAsync(ct);
        selected.Add(child.Id);
        Assert.Equal(selected.ToArray(), feed.Selections());
        Assert.Equal(0L, clock.GetTimestamp());
        Assert.Null(group.ReadDrainInterest().Owner);
        Assert.Equal(TicketState.Queued, replacement.State);
        Assert.DoesNotContain(router.Events.Replay(0), row => row.TicketId == replacement.Id &&
            row.QueueDispatch?.AcceptedDrainScope is not null);

        returnAnswer.Release();
        await child.CompletionTask.WaitAsync(ct);
        if (peerAnswer is not null)
        {
            await feed.WaitAsync(replacement, "lifecycle_group_draining", ct, accepted: "shared");
            Assert.Same(replacement, group.ReadDrainInterest().Owner);
            Assert.False(replacementAnswer.Entered.Task.IsCompleted);
            peerAnswer.Release();
            await peer!.CompletionTask.WaitAsync(ct);
        }
        await replacementAnswer.Entered.Task.WaitAsync(ct);
        selected.Add(replacement.Id);
        Assert.Equal(selected.ToArray(), feed.Selections());
        Assert.Equal(["small", "wide"], launches.ToArray());
        Assert.Equal(0L, clock.GetTimestamp());
        replacementAnswer.Release();
        await replacement.CompletionTask.WaitAsync(ct);

        ValueTask<RouterTicket> Enqueue(string? thread, long context) => router.EnqueueHttpAsync(thread,
            new InferenceRequest { Model = "model", Body = RequestBytes(ParentMessage), Options = new() { RequiredContext = context } }, ct);
    }

    private sealed class DelegatingResidencyScheduler(string? coldPeerEngine = null, string? coldOwnerEngine = null) : IRequestScheduler
    {
        private readonly PrefixAwareScheduler _policy = new();

        public SchedulerDecision SelectNext(QueuedRequest request, SchedulerView view, RouterConfig config)
        {
            if (coldPeerEngine is not null)
            {
                var engine = request.Ticket.ThreadId switch
                {
                    "wide" when request.Request.Options?.Priority is not null => coldPeerEngine,
                    "fresh" => coldPeerEngine,
                    "wide" when coldOwnerEngine is not null => coldOwnerEngine,
                    _ => "model",
                };
                view = view with { Engines = [Assert.Single(view.Engines, route => route.Name == engine)] };
            }
            return _policy.SelectNext(request, view, config);
        }
    }

    [Theory(Timeout = 20_000)]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public Task SameModelColdHandoffPassesAHigherPriorityPeerExcludedByTheCutoff(bool customScheduler, bool activeUse) =>
        AssertSameModelColdHandoffAsync(customScheduler, activeUse, lateColdPeer: false);

    [Theory(Timeout = 20_000)]
    [InlineData(false)]
    [InlineData(true)]
    public Task SameModelColdHandoffKeepsTheAcceptedOwnerAheadOfALaterColdPeer(bool customScheduler) =>
        AssertSameModelColdHandoffAsync(customScheduler, activeUse: true, lateColdPeer: true);

    [Theory(Timeout = 20_000)]
    [InlineData("model", false)]
    [InlineData("alias", false)]
    [InlineData("alias", true)]
    public Task SameModelColdHandoffRespectsTheAcceptedGroupAndAnIndependentRoute(string peerModel, bool independent) =>
        AssertSameModelColdHandoffAsync(customScheduler: true, activeUse: true, lateColdPeer: true,
            alternatePeerModel: peerModel, independentPeer: independent);

    [Fact(Timeout = 20_000)]
    public Task SameModelColdHandoffTakesTheAcceptedOwnerTargetingASibling() =>
        AssertSameModelColdHandoffAsync(customScheduler: true, activeUse: true, lateColdPeer: true,
            alternatePeerModel: "alias", ownerOnAlternate: true);

    [Fact(Timeout = 20_000)]
    public Task SameModelColdHandoffUsesTheQueueKeyAcrossLogicalPlacements() =>
        AssertSameModelColdHandoffAsync(customScheduler: true, activeUse: true, lateColdPeer: true,
            alternatePeerModel: "selector", ownerOnAlternate: true);

    [Fact(Timeout = 20_000)]
    public Task SameModelColdHandoffKeepsAReadyPredecessorOnTheLastThreadSlot() =>
        AssertSameModelColdHandoffAsync(customScheduler: true, activeUse: true, lateColdPeer: true,
            alternatePeerModel: "alias", independentPeer: true, exactPredecessor: true);

    private static async Task AssertSameModelColdHandoffAsync(bool customScheduler, bool activeUse, bool lateColdPeer,
        string? alternatePeerModel = null, bool independentPeer = false, bool ownerOnAlternate = false, bool exactPredecessor = false)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        var ct = timeout.Token;
        var clock = new ReadinessDeadlineTests.ManualClock();
        using var backend = new ContinuationBackend(3, "model") { NCtx = 1024 };
        var logicalQueue = alternatePeerModel == "selector";
        var alternateModel = logicalQueue ? "sibling-model" : "model";
        using var alternate = alternatePeerModel is null ? null : new ContinuationBackend(3, alternateModel) { NCtx = 2048 };
        const string alternateName = "alternate";
        var parentAnswer = backend.Plan(UnmatchedResidencyToolFinish);
        var peerAnswer = activeUse ? backend.Plan(OrdinaryFinish) : null;
        var returnAnswer = backend.Plan(OrdinaryFinish);
        var coldAnswer = (ownerOnAlternate ? alternate! : backend).Plan(OrdinaryFinish);
        var freshAnswer = (ownerOnAlternate ? backend : alternate ?? backend).Plan(OrdinaryFinish);
        var launches = new ConcurrentQueue<string>();
        var provider = new Provider { OnLaunch = target =>
        {
            var profile = target.Profile!;
            launches.Enqueue(profile.Name);
            var handler = target.EngineName == alternateName ? alternate! : backend;
            handler.NCtx = profile.MaxContext;
            handler.TotalSlots = profile.MaxSlots;
        } };
        EngineDefinition MakeEngine(string name, Uri endpoint, string model, bool external = false) => new()
        {
            Name = name, Endpoint = endpoint,
            Lifecycle = external ? EngineLifecycleKind.Delegated : EngineLifecycleKind.Docker,
            LifecycleOwner = external ? EngineLifecycleOwner.External : EngineLifecycleOwner.Router,
            LifecycleGroup = external ? null : "shared",
            Docker = external ? null : new DockerLifecycleConfig { Image = "fixture", RouterId = "fixture" },
            Health = new HealthProbeDefinition { Path = "/props", IntervalMs = 10_000 },
            Catalog = new Dictionary<string, EngineModelDefinition>
            {
                [model] = new() { Name = model, Aliases = ["alias"], Profile = "small", ServingProfiles =
                    [new() { Name = "small", MaxContext = 1024, MaxSlots = 3 },
                     new() { Name = "wide", MaxContext = 2048, MaxSlots = 3 }] },
            },
            ResponseTimeoutMs = 0, ToolContinuationGraceMs = 500,
        };
        var engines = new Dictionary<string, EngineDefinition>
        {
            ["model"] = MakeEngine("model", new Uri("http://localhost:12750/v1"), "model"),
        };
        if (alternate is not null)
            engines.Add(alternateName, MakeEngine(alternateName, new Uri("http://localhost:12751/v1"), alternateModel, external: independentPeer));
        var config = new RouterConfig
        {
            AutoSwitch = true, Engines = engines,
            Scheduler = new() { MaxInflightPerEngine = 3 },
            HttpHandlerFactory = definition => definition.Name == alternateName ? alternate! : backend,
        };
        if (logicalQueue)
            config.LogicalModels = new Dictionary<string, LogicalModel>
            {
                ["selector"] = new("selector", [new("model", "model"), new(alternateName, alternateModel)]),
            }.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase);
        await using var router = new RouterCore(config, customScheduler ? new DelegatingResidencyScheduler(
            alternate is null ? null : ownerOnAlternate ? "model" : alternateName, ownerOnAlternate ? alternateName : null) : null,
            null, clock, lifecycleFactory: _ => provider);
        var runtime = router.Engines["model"];
        Assert.True(await runtime.ProbeHealthOnceAsync(ct));
        var group = router.LocalGroup("model")!;
        if (alternate is not null)
        {
            Assert.True(await router.Engines[alternateName].ProbeHealthOnceAsync(ct));
            Assert.Same(independentPeer ? null : group, router.LocalGroup(alternateName));
        }
        var feed = new ContinuationFeed(router);
        var sharedThread = exactPredecessor ? router.RegisterThread("wide", ThreadPriority.Normal()) : null;

        var parent = await Enqueue("parent", 1024);
        Assert.True(router.TryDispatchOnce());
        await parentAnswer.Entered.Task.WaitAsync(ct);
        parentAnswer.Release();
        await parent.CompletionTask.WaitAsync(ct);
        await WaitForUsesAsync(0);
        var selected = new List<string> { parent.Id };
        RouterTicket? peer = null;
        if (peerAnswer is not null)
        {
            peer = await Enqueue(null, 1024);
            Assert.True(router.TryDispatchOnce());
            await peerAnswer.Entered.Task.WaitAsync(ct);
            selected.Add(peer.Id);
        }

        var cold = await Enqueue("wide", 2048, model: logicalQueue ? "selector" : "model");
        Assert.False(router.TryDispatchRound());
        await feed.WaitAsync(cold, "resident_chain_open", ct);
        Assert.Null(group.ReadDrainInterest().Owner);
        var child = await Enqueue("parent", 1024);
        Assert.True(router.TryDispatchOnce());
        await returnAnswer.Entered.Task.WaitAsync(ct);
        selected.Add(child.Id);
        RouterTicket? warmPeer = null;
        if (!lateColdPeer)
        {
            warmPeer = await Enqueue("fresh", 1024, ThreadPriority.Interactive());
            Assert.False(router.TryDispatchRound());
            Assert.Contains(router.Events.Replay(0), row => row.TicketId == warmPeer.Id &&
                row.QueueDispatch is { Reason: "lifecycle_group_reserved", ToolContinuation: "resident_chain_open" });
        }
        Assert.Equal(selected.ToArray(), feed.Selections());
        Assert.Null(group.ReadDrainInterest().Owner);

        returnAnswer.Release();
        await child.CompletionTask.WaitAsync(ct);
        await WaitForUsesAsync(activeUse ? 1 : 0);
        Assert.Contains(router.Events.Replay(0), row => row.TicketId == child.Id &&
            row.Kind == "residency.release" && row.Reason == "stop");
        RouterTicket? coldPeer = null;
        if (peerAnswer is not null)
        {
            Assert.False(router.TryDispatchRound());
            Assert.Same(cold, group.ReadDrainInterest().Owner);
            Assert.Contains(router.Events.Replay(0), row => row.TicketId == cold.Id &&
                row.QueueDispatch?.AcceptedDrainScope == "shared");
            Assert.False(coldAnswer.Entered.Task.IsCompleted);
            if (lateColdPeer && !exactPredecessor)
            {
                coldPeer = await Enqueue("fresh", 2048, ThreadPriority.Interactive(), alternatePeerModel ?? "model");
                Assert.Equal(cold.Model, coldPeer.Model);
                if (independentPeer)
                {
                    await AssertIndependentPeerRunsAsync(coldPeer);
                }
                else
                {
                    Assert.False(router.TryDispatchRound());
                    Assert.Contains(router.Events.Replay(0), row => row.TicketId == coldPeer.Id &&
                        row.QueueDispatch is { Reason: "lifecycle_group_reserved", AcceptedDrainScope: null });
                    Assert.False(freshAnswer.Entered.Task.IsCompleted);
                }
                Assert.Same(cold, group.ReadDrainInterest().Owner);
                Assert.Equal(selected.ToArray(), feed.Selections());
                Assert.False(coldAnswer.Entered.Task.IsCompleted);
            }
            peerAnswer.Release();
            await peer!.CompletionTask.WaitAsync(ct);
            await WaitForUsesAsync(0);
        }

        if (exactPredecessor)
        {
            using var cut = new ConfigReloadRaceTests.Cut();
            router.BeforeAdmissionCommitForTests = ticket =>
            {
                if (ReferenceEquals(ticket, cold)) cut.Hold();
            };
            var round = Task.Run(router.TryDispatchRound, ct);
            try
            {
                await cut.Entered.Task.WaitAsync(ct);
                coldPeer = await Enqueue("wide", 2048, ThreadPriority.Interactive(), alternatePeerModel!);
                Assert.Equal(cold.Model, coldPeer.Model);
            }
            finally
            {
                cut.Release();
                router.BeforeAdmissionCommitForTests = null;
            }
            Assert.False(await round.WaitAsync(ct));
            Assert.Contains(router.Events.Replay(0), row => row.TicketId == cold.Id &&
                row.QueueDispatch is { Reason: "route_admission_wait", AcceptedDrainScope: "shared" });
            Assert.Equal(selected.ToArray(), feed.Selections());
            Assert.Same(cold, group.ReadDrainInterest().Owner);
            Assert.False(coldAnswer.Entered.Task.IsCompleted);
            await AssertIndependentPeerRunsAsync(coldPeer);
            await ConfigReloadWireTests.WaitUntilAsync(() => sharedThread!.Inflight == 0, ct);
        }

        var fresh = Assert.IsType<RouterTicket>(coldPeer ?? warmPeer);
        Assert.True(router.TryDispatchRound(), $"Cold wait: {router.TryGetTicket(cold.Id)?.QueueWaitReason}; " +
            $"fresh wait: {router.TryGetTicket(fresh.Id)?.QueueWaitReason}");
        await coldAnswer.Entered.Task.WaitAsync(ct);
        Assert.Equal(ownerOnAlternate ? alternateName : "model", cold.Engine);
        Assert.Equal(ownerOnAlternate ? alternateModel : "model", cold.DispatchModel);
        selected.Add(cold.Id);
        Assert.Equal(selected.ToArray(), feed.Selections());
        Assert.Equal(["small", "wide"], launches.ToArray());
        Assert.Equal(independentPeer ? TicketState.Completed : TicketState.Queued, fresh.State);
        Assert.Equal(0L, clock.GetTimestamp());
        coldAnswer.Release();
        await cold.CompletionTask.WaitAsync(ct);
        await WaitForUsesAsync(0);
        if (independentPeer) return;
        Assert.True(router.TryDispatchOnce());
        await freshAnswer.Entered.Task.WaitAsync(ct);
        Assert.Equal(alternate is null || ownerOnAlternate ? "model" : alternateName, fresh.Engine);
        Assert.Equal(alternate is null || ownerOnAlternate ? "model" : alternateModel, fresh.DispatchModel);
        Assert.Equal(0L, clock.GetTimestamp());
        selected.Add(fresh.Id);
        Assert.Equal(selected.ToArray(), feed.Selections());
        freshAnswer.Release();
        await fresh.CompletionTask.WaitAsync(ct);

        async Task AssertIndependentPeerRunsAsync(RouterTicket ticket)
        {
            Assert.True(router.TryDispatchOnce());
            await freshAnswer.Entered.Task.WaitAsync(ct);
            Assert.Equal(alternateName, ticket.Engine);
            selected.Add(ticket.Id);
            freshAnswer.Release();
            await ticket.CompletionTask.WaitAsync(ct);
        }

        Task WaitForUsesAsync(int count) => ConfigReloadWireTests.WaitUntilAsync(() => runtime.Inflight == count &&
            runtime.InferenceUses == count && (count != 0 || group.IsIdle), ct);

        ValueTask<RouterTicket> Enqueue(string? thread, long context, ThreadPriority? priority = null, string model = "model") =>
            router.EnqueueHttpAsync(thread, new InferenceRequest { Model = model, Body = RequestBytes(ParentMessage),
                Options = new() { RequiredContext = context, Priority = priority } }, ct);
    }

    [Theory(Timeout = 20_000)]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task UnknownFinishReleasesResidencyBeforeALateTranscriptArrives(bool stream, bool alreadyDraining)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        var ct = timeout.Token;
        var clock = new ReadinessDeadlineTests.ManualClock();
        using var backend = new ContinuationBackend(1, "model");
        using var alternate = new ContinuationBackend(1, "alternate");
        const string body = """{"choices":[{"index":0,"delta":{"content":"no finish metadata"}}]}""";
        var parentAnswer = backend.Plan(stream ? "data: " + body + "\n\ndata: [DONE]\n\n" : body, stream);
        var replacementAnswer = alternate.Plan(OrdinaryFinish);
        await using var router = StartContinuationRouter(clock, backend, alternate: alternate);
        var feed = new ContinuationFeed(router);

        var parent = await QueueContinuation(router, "parent", ParentMessage, ct, stream);
        await parentAnswer.Entered.Task.WaitAsync(ct);
        var replacement = await QueueContinuation(router, "swap", ParentMessage, ct, model: "alternate");
        await AssertProvisionalResidencyWaitAsync(router, feed, replacement, ct, parent);
        if (alreadyDraining)
        {
            clock.AdvanceTo(500);
            await feed.WaitAsync(replacement, "lifecycle_group_draining", ct, accepted: "shared");
            Assert.Same(replacement, router.LocalGroup("model")!.ReadDrainInterest().Owner);
            Assert.Equal(TicketState.Executing, parent.State);
        }
        parentAnswer.Release();
        await parent.CompletionTask.WaitAsync(ct);
        await replacementAnswer.Entered.Task.WaitAsync(ct);
        Assert.Contains(router.Events.Replay(0), row => row.TicketId == parent.Id &&
            row.Kind == "residency.release" && row.Reason == (alreadyDraining ? "contested_window" : "unknown_finish"));

        var late = await QueueContinuation(router, "parent", ChildMessages(), ct);
        Assert.Equal([parent.Id, replacement.Id], feed.Selections());
        Assert.Equal(TicketState.Queued, late.State);
        Assert.Equal(TimeSpan.FromMilliseconds(alreadyDraining ? 500 : 0).Ticks, clock.GetTimestamp());

        replacementAnswer.Release();
        await Task.WhenAll(replacement.CompletionTask, late.CompletionTask).WaitAsync(ct);
        Assert.Equal([parent.Id, replacement.Id, late.Id], feed.Selections());
    }

    [Theory(Timeout = 20_000)]
    [InlineData(0, 0, "grace_disabled")]
    [InlineData(500, 100, "idle_window")]
    [InlineData(500, 0, "contested_window")]
    public Task ResidencyIdleExpiryWakesAReplacementWithoutAnotherRequest(int grace, int replacementAt,
        string expectedReleaseCause) =>
        AssertResidencyExpiryAsync(grace, replacementAt, expectedReleaseCause, crossAtExactGrant: false);

    [Fact(Timeout = 20_000)]
    public Task ResidencyExpiryBetweenRoundPruneAndDrainGrantKeepsIdleCause() =>
        AssertResidencyExpiryAsync(500, 100, "idle_window", crossAtExactGrant: true);

    private static async Task AssertResidencyExpiryAsync(int grace, int replacementAt, string expectedReleaseCause,
        bool crossAtExactGrant)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        var ct = timeout.Token;
        var clock = new ReadinessDeadlineTests.ManualClock();
        using var backend = new ContinuationBackend(1, "model");
        using var alternate = new ContinuationBackend(1, "alternate");
        var parentAnswer = backend.Plan(UnmatchedResidencyToolFinish);
        var replacementAnswer = alternate.Plan(OrdinaryFinish);
        await using var router = StartContinuationRouter(clock, backend, grace: grace, alternate: alternate);
        var feed = new ContinuationFeed(router);

        var parent = await QueueContinuation(router, "parent", ParentMessage, ct);
        await parentAnswer.Entered.Task.WaitAsync(ct);
        parentAnswer.Release();
        await parent.CompletionTask.WaitAsync(ct);

        if (replacementAt > 0) clock.AdvanceTo(replacementAt);
        var replacement = await QueueContinuation(router, "swap", ParentMessage, ct, model: "alternate");
        if (grace > 0)
        {
            await feed.WaitAsync(replacement, "resident_chain_open", ct);
            clock.AdvanceTo(grace - 1);
            Assert.False(replacementAnswer.Entered.Task.IsCompleted);
            Assert.Null(router.LocalGroup("model")!.ReadDrainInterest().Owner);
            if (!crossAtExactGrant) clock.AdvanceTo(grace);
            else
            {
                var crossed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                router.BeforeLocalDrainGrantForTests = ticket =>
                {
                    if (!ReferenceEquals(ticket, replacement)) return;
                    // The current round already pruned at grace - 1. Suppress the timer wake
                    // so only the exact grant can observe expiry before reporting the release.
                    clock.AdvanceTo(grace, fireTimers: false);
                    crossed.TrySetResult();
                };
                try
                {
                    _ = router.TryDispatchRound();
                    await crossed.Task.WaitAsync(ct);
                }
                finally { router.BeforeLocalDrainGrantForTests = null; }
            }
        }
        await replacementAnswer.Entered.Task.WaitAsync(ct);
        var events = router.Events.Replay(0);
        var release = Assert.Single(events, row => row.TicketId == parent.Id && row.Kind == "residency.release");
        Assert.Equal(expectedReleaseCause, release.Reason);
        var selection = Assert.Single(events, row => row.TicketId == replacement.Id && row.Kind == "request.selected");
        Assert.True(release.Seq < selection.Seq);
        Assert.Equal(TimeSpan.FromMilliseconds(grace).Ticks, clock.GetTimestamp());
        Assert.Equal([parent.Id, replacement.Id], feed.Selections());

        replacementAnswer.Release();
        await replacement.CompletionTask.WaitAsync(ct);
    }

    [Fact(Timeout = 20_000)]
    public async Task ResidencyContestExpiresWhileTheReturnStillOwnsItsPhysicalLease()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        var ct = timeout.Token;
        var clock = new ReadinessDeadlineTests.ManualClock();
        using var backend = new ContinuationBackend(1, "model");
        using var alternate = new ContinuationBackend(1, "alternate");
        var parentAnswer = backend.Plan(UnmatchedResidencyToolFinish);
        var returnAnswer = backend.Plan(OrdinaryFinish);
        var replacementAnswer = alternate.Plan(OrdinaryFinish);
        await using var router = StartContinuationRouter(clock, backend, alternate: alternate);
        var feed = new ContinuationFeed(router);

        var parent = await QueueContinuation(router, "parent", ParentMessage, ct);
        await parentAnswer.Entered.Task.WaitAsync(ct);
        var replacement = await QueueContinuation(router, "swap", ParentMessage, ct, model: "alternate");
        await AssertProvisionalResidencyWaitAsync(router, feed, replacement, ct, parent);
        parentAnswer.Release();
        await parent.CompletionTask.WaitAsync(ct);
        clock.AdvanceTo(181);

        var child = await QueueContinuation(router, "parent", ParentMessage, ct);
        await returnAnswer.Entered.Task.WaitAsync(ct);
        clock.AdvanceTo(499);
        Assert.Null(router.LocalGroup("model")!.ReadDrainInterest().Owner);
        clock.AdvanceTo(500);
        await feed.WaitAsync(replacement, "lifecycle_group_draining", ct, accepted: "shared");
        Assert.Same(replacement, router.LocalGroup("model")!.ReadDrainInterest().Owner);
        Assert.Contains(router.Events.Replay(0), row => row.TicketId == child.Id &&
            row.Kind == "residency.release" && row.Reason == "contested_window");
        Assert.Equal(TicketState.Executing, child.State);
        Assert.Equal(1, router.Engines["model"].InferenceUses);
        Assert.False(replacementAnswer.Entered.Task.IsCompleted);

        returnAnswer.Release();
        await replacementAnswer.Entered.Task.WaitAsync(ct);
        Assert.Equal([parent.Id, child.Id, replacement.Id], feed.Selections());
        replacementAnswer.Release();
        await Task.WhenAll(child.CompletionTask, replacement.CompletionTask).WaitAsync(ct);
    }

    [Fact(Timeout = 20_000)]
    public async Task ResidencyOverlappingTurnsRetirePhysicalUseWithoutClosingTheNewerClaim()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        var ct = timeout.Token;
        var clock = new ReadinessDeadlineTests.ManualClock();
        using var backend = new ContinuationBackend(2, "model");
        using var alternate = new ContinuationBackend(1, "alternate");
        var olderAnswer = backend.Plan(OrdinaryFinish);
        var latestAnswer = backend.Plan(UnmatchedResidencyToolFinish);
        var returnAnswer = backend.Plan(OrdinaryFinish);
        var replacementAnswer = alternate.Plan(OrdinaryFinish);
        await using var router = StartContinuationRouter(clock, backend, alternate: alternate);
        router.RegisterThread("parent", ThreadPriority.Normal(), new() { Weight = 2 });
        var feed = new ContinuationFeed(router);

        var older = await QueueContinuation(router, "parent", ParentMessage, ct);
        await olderAnswer.Entered.Task.WaitAsync(ct);
        var latest = await QueueContinuation(router, "parent", ParentMessage, ct);
        await latestAnswer.Entered.Task.WaitAsync(ct);
        var replacement = await QueueContinuation(router, "swap", ParentMessage, ct, model: "alternate");
        await feed.WaitAsync(replacement, "resident_chain_open", ct);
        Assert.Equal(2, router.Engines["model"].InferenceUses);
        olderAnswer.Release();
        await older.CompletionTask.WaitAsync(ct);
        await ConfigReloadWireTests.WaitUntilAsync(() => router.Engines["model"].InferenceUses == 1, ct);
        Assert.DoesNotContain(router.Events.Replay(0), row => row.TicketId == latest.Id && row.Kind == "residency.release");
        Assert.Null(router.LocalGroup("model")!.ReadDrainInterest().Owner);

        latestAnswer.Release();
        await latest.CompletionTask.WaitAsync(ct);
        var child = await QueueContinuation(router, "parent", ParentMessage, ct);
        await returnAnswer.Entered.Task.WaitAsync(ct);
        Assert.Equal([older.Id, latest.Id, child.Id], feed.Selections());
        Assert.False(replacementAnswer.Entered.Task.IsCompleted);
        returnAnswer.Release();
        await replacementAnswer.Entered.Task.WaitAsync(ct);
        Assert.Equal([older.Id, latest.Id, child.Id, replacement.Id], feed.Selections());
        replacementAnswer.Release();
        await Task.WhenAll(child.CompletionTask, replacement.CompletionTask).WaitAsync(ct);
    }

    [Fact(Timeout = 20_000)]
    public async Task CancelledResidentReleasesItsClaimAndLetsTheReplacementTake()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        var ct = timeout.Token;
        using var parentLifetime = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var clock = new ReadinessDeadlineTests.ManualClock();
        using var backend = new ContinuationBackend(1, "model");
        using var alternate = new ContinuationBackend(1, "alternate");
        var parentAnswer = backend.Plan(UnmatchedResidencyToolFinish);
        var replacementAnswer = alternate.Plan(OrdinaryFinish);
        await using var router = StartContinuationRouter(clock, backend, alternate: alternate);
        var feed = new ContinuationFeed(router);

        var parent = await QueueContinuation(router, "parent", ParentMessage, parentLifetime.Token);
        await parentAnswer.Entered.Task.WaitAsync(ct);
        var replacement = await QueueContinuation(router, "swap", ParentMessage, ct, model: "alternate");
        await AssertProvisionalResidencyWaitAsync(router, feed, replacement, ct, parent);
        await parentLifetime.CancelAsync();
        var cancelled = await Assert.ThrowsAsync<RouterRequestException>(() => parent.CompletionTask.WaitAsync(ct));
        Assert.Equal("cancelled", cancelled.Code);
        await replacementAnswer.Entered.Task.WaitAsync(ct);
        Assert.Contains(router.Events.Replay(0), row => row.TicketId == parent.Id &&
            row.Kind == "residency.release" && row.Reason == "cancelled");
        Assert.Equal([parent.Id, replacement.Id], feed.Selections());
        Assert.Equal(0, clock.GetTimestamp());
        replacementAnswer.Release();
        await replacement.CompletionTask.WaitAsync(ct);
    }

    [Fact(Timeout = 20_000)]
    public async Task ResidencyDoesNotHoldTheSoleClaimantsOwnReplacement()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        var ct = timeout.Token;
        var clock = new ReadinessDeadlineTests.ManualClock();
        using var backend = new ContinuationBackend(1, "model");
        using var alternate = new ContinuationBackend(1, "alternate");
        var parentAnswer = backend.Plan(UnmatchedResidencyToolFinish);
        var replacementAnswer = alternate.Plan(OrdinaryFinish);
        await using var router = StartContinuationRouter(clock, backend, alternate: alternate);
        var feed = new ContinuationFeed(router);

        var parent = await QueueContinuation(router, "parent", ParentMessage, ct);
        await parentAnswer.Entered.Task.WaitAsync(ct);
        parentAnswer.Release();
        await parent.CompletionTask.WaitAsync(ct);

        var replacement = await QueueContinuation(router, "parent", ParentMessage, ct, model: "alternate");
        await replacementAnswer.Entered.Task.WaitAsync(ct);
        Assert.Equal(0, clock.GetTimestamp());
        Assert.Equal([parent.Id, replacement.Id], feed.Selections());
        Assert.Contains(router.Events.Replay(0), row => row.TicketId == parent.Id &&
            row.Kind == "residency.release" && row.Reason == "resident_replaced");
        replacementAnswer.Release();
        await replacement.CompletionTask.WaitAsync(ct);
    }
}
