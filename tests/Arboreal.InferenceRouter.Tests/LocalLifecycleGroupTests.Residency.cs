using System.Collections.Concurrent;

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

    private sealed class DelegatingResidencyScheduler : IRequestScheduler
    {
        private readonly PrefixAwareScheduler _policy = new();

        public SchedulerDecision SelectNext(QueuedRequest request, SchedulerView view, RouterConfig config) =>
            _policy.SelectNext(request, view, config);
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

    private static async Task AssertSameModelColdHandoffAsync(bool customScheduler, bool activeUse, bool lateColdPeer)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        var ct = timeout.Token;
        var clock = new ReadinessDeadlineTests.ManualClock();
        using var backend = new ContinuationBackend(3, "model") { NCtx = 1024 };
        var parentAnswer = backend.Plan(UnmatchedResidencyToolFinish);
        var peerAnswer = activeUse ? backend.Plan(OrdinaryFinish) : null;
        var returnAnswer = backend.Plan(OrdinaryFinish);
        var coldAnswer = backend.Plan(OrdinaryFinish);
        var freshAnswer = backend.Plan(OrdinaryFinish);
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
                    [new() { Name = "small", MaxContext = 1024, MaxSlots = 3 },
                     new() { Name = "wide", MaxContext = 2048, MaxSlots = 3 }] },
            },
            ResponseTimeoutMs = 0, ToolContinuationGraceMs = 500,
        };
        await using var router = new RouterCore(new RouterConfig
        {
            AutoSwitch = true, Engines = new Dictionary<string, EngineDefinition> { ["model"] = engine },
            Scheduler = new() { MaxInflightPerEngine = 3 }, HttpHandlerFactory = _ => backend,
        }, customScheduler ? new DelegatingResidencyScheduler() : null, null, clock, lifecycleFactory: _ => provider);
        var runtime = router.Engines["model"];
        Assert.True(await runtime.ProbeHealthOnceAsync(ct));
        var group = router.LocalGroup("model")!;
        var feed = new ContinuationFeed(router);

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

        var cold = await Enqueue("wide", 2048);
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
            if (lateColdPeer)
            {
                coldPeer = await Enqueue("fresh", 2048, ThreadPriority.Interactive());
                Assert.False(router.TryDispatchRound());
                Assert.Contains(router.Events.Replay(0), row => row.TicketId == coldPeer.Id &&
                    row.QueueDispatch is { Reason: "lifecycle_group_reserved", AcceptedDrainScope: null });
                Assert.Same(cold, group.ReadDrainInterest().Owner);
                Assert.Equal(selected.ToArray(), feed.Selections());
                Assert.False(coldAnswer.Entered.Task.IsCompleted);
            }
            peerAnswer.Release();
            await peer!.CompletionTask.WaitAsync(ct);
            await WaitForUsesAsync(0);
        }

        var fresh = Assert.IsType<RouterTicket>(coldPeer ?? warmPeer);
        Assert.True(router.TryDispatchRound(), $"Cold wait: {router.TryGetTicket(cold.Id)?.QueueWaitReason}; " +
            $"fresh wait: {router.TryGetTicket(fresh.Id)?.QueueWaitReason}");
        await coldAnswer.Entered.Task.WaitAsync(ct);
        selected.Add(cold.Id);
        Assert.Equal(selected.ToArray(), feed.Selections());
        Assert.Equal(["small", "wide"], launches.ToArray());
        Assert.Equal(TicketState.Queued, fresh.State);
        Assert.Equal(0L, clock.GetTimestamp());
        coldAnswer.Release();
        await cold.CompletionTask.WaitAsync(ct);
        await WaitForUsesAsync(0);
        Assert.True(router.TryDispatchOnce());
        await freshAnswer.Entered.Task.WaitAsync(ct);
        selected.Add(fresh.Id);
        Assert.Equal(selected.ToArray(), feed.Selections());
        freshAnswer.Release();
        await fresh.CompletionTask.WaitAsync(ct);

        Task WaitForUsesAsync(int count) => ConfigReloadWireTests.WaitUntilAsync(() => runtime.Inflight == count &&
            runtime.InferenceUses == count && (count != 0 || group.IsIdle), ct);

        ValueTask<RouterTicket> Enqueue(string? thread, long context, ThreadPriority? priority = null) => router.EnqueueHttpAsync(thread,
            new InferenceRequest { Model = "model", Body = RequestBytes(ParentMessage),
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
