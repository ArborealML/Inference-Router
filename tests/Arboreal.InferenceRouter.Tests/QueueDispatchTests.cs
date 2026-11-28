namespace Arboreal.InferenceRouter.Tests;

public sealed class QueueDispatchTests
{
    [Fact]
    public async Task DispatchObservationReusesThePublishedRosterWithoutAllocating()
    {
        const int reads = 256;
        const int slots = 3;
        const long promptChars = 37;
        using var handler = new FakeEngineHandler { LoadedModels = ["a"], NCtx = 128, TotalSlots = slots };
        var scheduler = new RecordingScheduler { Decision = SchedulerDecision.Wait("fixture") };
        await using var router = CreateRouter(handler, scheduler);
        var engine = router.Engines["fake"];
        Assert.True(await engine.ProbeHealthOnceAsync(CancellationToken.None));
        var published = engine.Capability;
        Assert.True(published.Healthy);
        Assert.Equal("a", Assert.Single(published.ModelRoster));

        engine.BeginRequest(promptChars);
        try
        {
            var warm = MeasureDispatchReads(engine, published, reads);
            var measured = MeasureDispatchReads(engine, published, reads);

            Assert.Equal(0L, measured.AllocatedBytes);
            var checksumPerRead = published.ModelRoster.Count + 1L + promptChars + slots + 1;
            Assert.Equal(reads * checksumPerRead, warm.Checksum);
            Assert.Equal(reads * checksumPerRead, measured.Checksum);
            Assert.Equal(reads, measured.MatchingReads);

            var ticket = await router.EnqueueAsync("allocation", Request("a", context: null));
            Assert.False(router.TryDispatchOnce());
            Assert.Same(ticket, Assert.Single(scheduler.Seen).Ticket);
            Assert.Equal(TicketState.Queued, ticket.State);
            var view = Assert.IsType<SchedulerView>(scheduler.LastView);
            var info = Assert.Single(view.Engines);
            Assert.Same(published, info.DispatchObservation.Capability);
            Assert.Same(published.ModelRoster, info.LoadedModels);
            Assert.Equal(1, info.DispatchObservation.Inflight);
            Assert.Equal(promptChars, info.DispatchObservation.InflightTokenProxy);
            Assert.Equal(slots, info.DispatchObservation.SlotLimit);
            Assert.True(info.DispatchObservation.HasCapacity);
        }
        finally
        {
            engine.EndRequest(promptChars);
        }
    }

    [Fact]
    public async Task SchedulerEvaluatesTheThreadAdmissibleTicketAndItsOwnContext()
    {
        using var handler = new FakeEngineHandler();
        var scheduler = new RecordingScheduler();
        await using var router = CreateRouter(handler, scheduler);
        await PublishServingWindowAsync(router, handler, "a", 128);
        var blocked = router.RegisterThread("blocked", ThreadPriority.High());
        blocked.IncrementInflight();
        var head = await router.EnqueueAsync("blocked", Request("a", context: 32));
        var eligible = await router.EnqueueAsync("eligible", Request("a", context: 96));

        Assert.True(router.TryDispatchOnce());
        var seen = Assert.Single(scheduler.Seen);
        Assert.Same(eligible, seen.Ticket);
        Assert.Equal(96L, seen.RequiredContextTokens);
        Assert.Equal(eligible.Id, SelectedTicket(router));
        Assert.Equal(TicketState.Queued, head.State);
        await eligible.CompletionTask.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task CancellationBetweenSelectionAndTakeRestartsThePassWithoutSubstitution()
    {
        using var handler = new FakeEngineHandler();
        var scheduler = new RecordingScheduler();
        await using var router = CreateRouter(handler, scheduler);
        await PublishServingWindowAsync(router, handler, "a", 128);
        var first = await router.EnqueueAsync("first", Request("a", context: 32));
        var remaining = await router.EnqueueAsync("remaining", Request("a", context: 96));
        await router.EnqueueAsync("other", Request("b", context: 32));
        await router.EnqueueAsync("other", Request("b", context: 32));
        scheduler.OnSelect = request =>
        {
            if (ReferenceEquals(request.Ticket, first)) Assert.True(router.TryCancel(first.Id));
        };

        Assert.True(router.TryDispatchOnce());
        Assert.Equal(0, router.Engines["fake"].Inflight);
        Assert.DoesNotContain(router.Events.Replay(0), entry => entry.Kind == "request.selected");
        Assert.Equal(TicketState.Queued, remaining.State);
        Assert.Same(first, Assert.Single(scheduler.Seen).Ticket);

        Assert.True(router.TryDispatchOnce());
        Assert.Equal(2, scheduler.Seen.Count);
        Assert.Same(remaining, scheduler.Seen[1].Ticket);
        Assert.Equal(96L, scheduler.Seen[1].RequiredContextTokens);
        Assert.Equal(remaining.Id, SelectedTicket(router));
        await remaining.CompletionTask.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact(Timeout = 20_000)]
    public async Task QueueMapLifetimeRetiresDistinctKeysWhileASentinelStaysQueued()
    {
        using var bound = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var handler = new FakeEngineHandler();
        await using var router = CreateRouter(handler, scheduler: null);
        Assert.False(router.Engines["fake"].Healthy);
        var sentinel = await router.EnqueueAsync("reuse", Request("a", context: null), bound.Token);

        for (var index = 0; index < 8; index++)
        {
            var model = FormattableString.Invariant($"unseen-{index}");
            var ticket = await router.EnqueueAsync("reuse", Request(model, context: null), bound.Token);
            var live = router.GetStats().QueueDepths;
            Assert.Equal(2, live.Count);
            Assert.Equal(1, live[model]);
            Assert.Equal("Queued", router.TryGetTicket(ticket.Id)?.State);

            Assert.True(router.TryCancel(ticket.Id));
            var error = await Assert.ThrowsAsync<RouterRequestException>(() => ticket.CompletionTask.WaitAsync(bound.Token));
            Assert.Equal("cancelled", error.Code);
            Assert.Single(router.Events.Replay(0), entry => entry.TicketId == ticket.Id && entry.Kind == "request.cancelled");

            var remaining = Assert.Single(router.GetStats().QueueDepths);
            Assert.Equal("a", remaining.Key);
            Assert.Equal(1, remaining.Value);
            Assert.Equal(TicketState.Queued, sentinel.State);
        }

        Assert.True(router.TryCancel(sentinel.Id));
        await Assert.ThrowsAsync<RouterRequestException>(() => sentinel.CompletionTask.WaitAsync(bound.Token));
        Assert.Empty(router.GetStats().QueueDepths);
        Assert.Equal(0, handler.CompletionCalls);
    }

    [Theory(Timeout = 20_000)]
    [InlineData(0)]
    [InlineData(-1)]
    public async Task QueueMapLifetimeFailedFirstInsertRetiresItsEmptyQueue(int capacity)
    {
        using var bound = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var handler = new FakeEngineHandler();
        await using var router = CreateRouter(handler, scheduler: null, maxQueuePerModel: capacity);
        var ticket = await router.EnqueueAsync("overflow", Request("a", context: null), bound.Token);
        var error = await Assert.ThrowsAsync<RouterRequestException>(() => ticket.CompletionTask.WaitAsync(bound.Token));

        Assert.Equal("queue_overflow", error.Code);
        var rejection = Assert.Single(router.Events.Replay(0), entry => entry.TicketId == ticket.Id);
        Assert.Equal("queue.rejected", rejection.Kind);
        Assert.Equal("queue_overflow", rejection.Reason);
        Assert.Empty(router.GetStats().QueueDepths);
        Assert.Equal(0, handler.CompletionCalls);
    }

    [Fact(Timeout = 20_000)]
    public async Task QueueMapLifetimeRecreatedQueueFollowsBothSurvivorsAfterTheStalePass()
    {
        using var bound = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var handler = new FakeEngineHandler { LoadedModels = ["a", "b", "c"] };
        var scheduler = new RecordingScheduler();
        await using var router = CreateRouter(handler, scheduler);
        var engine = router.Engines["fake"];
        Assert.True(await engine.ProbeHealthOnceAsync(bound.Token));
        foreach (var model in handler.LoadedModels)
        {
            Assert.True(engine.DeclaresModel(model));
            Assert.True(engine.IsReadyFor(model, null));
        }

        var threadA = router.RegisterThread("a-thread", ThreadPriority.Normal());
        var threadB = router.RegisterThread("b-thread", ThreadPriority.Normal());
        var threadC = router.RegisterThread("c-thread", ThreadPriority.Normal());
        var a1 = await router.EnqueueAsync(threadA.ThreadId, Request("a", context: null), bound.Token);
        var b1 = await router.EnqueueAsync(threadB.ThreadId, Request("b", context: null), bound.Token);
        var c1 = await router.EnqueueAsync(threadC.ThreadId, Request("c", context: null), bound.Token);
        var initial = router.GetStats().QueueDepths;
        Assert.Equal(3, initial.Count);
        Assert.All(initial, entry => Assert.Equal(1, entry.Value));

        using var cut = new ConfigReloadRaceTests.Cut();
        router.BeforeAdmissionCommitForTests = ticket =>
        {
            if (ReferenceEquals(ticket, a1))
                cut.Hold();
        };
        var stale = Task.Run(router.TryDispatchOnce, bound.Token);
        RouterTicket a2;
        bool staleReturned;
        try
        {
            await cut.Entered.Task.WaitAsync(bound.Token);
            Assert.Same(a1, Assert.Single(scheduler.Seen).Ticket);
            Assert.True(router.TryCancel(a1.Id));
            var error = await Assert.ThrowsAsync<RouterRequestException>(() => a1.CompletionTask.WaitAsync(bound.Token));
            Assert.Equal("cancelled", error.Code);
            Assert.DoesNotContain(a1.Model, router.GetStats().QueueDepths.Keys);
            a2 = await router.EnqueueAsync(threadA.ThreadId, Request("A", context: null), bound.Token);
            Assert.Equal(a1.Model, a2.Model);
        }
        finally
        {
            cut.Release();
            staleReturned = await stale.WaitAsync(TimeSpan.FromSeconds(5), CancellationToken.None);
        }

        Assert.True(staleReturned);
        Assert.Same(a1, Assert.Single(scheduler.Seen).Ticket);
        Assert.DoesNotContain(router.Events.Replay(0), entry => entry.Kind == "request.selected");
        Assert.Equal(0, handler.CompletionCalls);
        Assert.Equal(0, engine.Inflight);
        Assert.Equal(0, threadA.Inflight);
        Assert.Equal(0, threadB.Inflight);
        Assert.Equal(0, threadC.Inflight);

        var survivors = new[] { b1, c1, a2 };
        var queued = router.GetStats().QueueDepths;
        Assert.Equal(3, queued.Count);
        foreach (var ticket in survivors)
        {
            Assert.Equal(TicketState.Queued, ticket.State);
            Assert.Equal(1, queued[ticket.Model]);
            var item = Assert.Single(router.Events.Replay(0), entry => entry.TicketId == ticket.Id);
            Assert.Equal("request.enqueued", item.Kind);
        }

        router.BeforeAdmissionCommitForTests = null;
        var taken = 0;
        foreach (var ticket in survivors)
        {
            Assert.True(router.TryDispatchOnce());
            var selections = router.Events.Replay(0).Where(entry => entry.Kind == "request.selected").ToArray();
            taken++;
            Assert.Equal(taken, selections.Length);
            Assert.Equal(ticket.Id, selections[^1].TicketId);
            await ticket.CompletionTask.WaitAsync(bound.Token);
            Assert.Equal(TicketState.Completed, ticket.State);
            Assert.DoesNotContain(ticket.Model, router.GetStats().QueueDepths.Keys);
        }

        var selected = router.Events.Replay(0).Where(entry => entry.Kind == "request.selected").Select(entry => entry.TicketId);
        Assert.Equal(survivors.Select(ticket => ticket.Id), selected);
        Assert.Equal(3, handler.CompletionCalls);
        Assert.Empty(router.GetStats().QueueDepths);
    }

    [Fact]
    public async Task CustomSchedulerIsCalledOnlyForTheFirstDispatchableQueueInDepthOrder()
    {
        using var handler = new FakeEngineHandler();
        var scheduler = new RecordingScheduler();
        await using var router = CreateRouter(handler, scheduler);
        router.RegisterThread("priority", ThreadPriority.High());
        var deeperHead = await router.EnqueueAsync("priority", Request("a", context: null));
        await router.EnqueueAsync("priority", Request("a", context: null));
        var shallowHead = await router.EnqueueAsync("normal", Request("b", context: null));
        await router.EnqueueAsync("later-queue", Request("c", context: null));

        Assert.True(router.TryDispatchOnce());
        Assert.Same(shallowHead, Assert.Single(scheduler.Seen).Ticket);
        Assert.Equal(shallowHead.Id, SelectedTicket(router));
        Assert.Equal(TicketState.Queued, deeperHead.State);
        await shallowHead.CompletionTask.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Theory(Timeout = 20_000)]
    [InlineData(0L, "a")]
    [InlineData(8_192L, "b")]
    public async Task EqualInflightPressureChangesTheOrdinaryTwoEngineRoute(long firstPressure, string winner)
    {
        using var firstHandler = new FakeEngineHandler { LoadedModels = ["m"] };
        using var secondHandler = new FakeEngineHandler { LoadedModels = ["m"] };
        using var stop = new CancellationTokenSource();
        await using var router = new RouterCore(new RouterConfig
        {
            AutoSwitch = true,
            Scheduler = new SchedulerConfig { PrefillCostAlpha = 1 },
            Engines = new Dictionary<string, EngineDefinition>(StringComparer.Ordinal)
            {
                ["a"] = new() { Name = "a", Endpoint = new Uri("http://a.invalid/v1/") },
                ["b"] = new() { Name = "b", Endpoint = new Uri("http://b.invalid/v1/") },
            },
            HttpHandlerFactory = engine => engine.Name == "a" ? firstHandler : secondHandler,
        });
        var first = router.Engines["a"];
        var second = router.Engines["b"];
        var firstObserved = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondObserved = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        void Observe(RouterEvent entry)
        {
            if (entry.Kind != "engine.health") return;
            if (entry.Engine == first.Name) firstObserved.TrySetResult();
            if (entry.Engine == second.Name) secondObserved.TrySetResult();
        }

        router.Events.Subscribe(Observe);
        try
        {
            // Publish both rosters without starting the background dispatch loop.
            first.StartHealthLoop(stop.Token);
            second.StartHealthLoop(stop.Token);
            await Task.WhenAll(firstObserved.Task, secondObserved.Task).WaitAsync(TimeSpan.FromSeconds(5));
        }
        finally
        {
            router.Events.Unsubscribe(Observe);
            stop.Cancel();
        }

        Assert.True(first.IsReadyFor("m", null));
        Assert.True(second.IsReadyFor("m", null));
        first.BeginRequest(firstPressure);
        second.BeginRequest(0);
        try
        {
            Assert.Equal(1, first.Inflight);
            Assert.Equal(first.Inflight, second.Inflight);
            Assert.True(first.HasCapacity);
            Assert.True(second.HasCapacity);
            Assert.Equal(firstPressure, first.InflightTokenProxy);
            Assert.Equal(0L, second.InflightTokenProxy);
            var ticket = await router.EnqueueAsync("pressure", Request("m", context: null));

            Assert.True(router.TryDispatchOnce());

            var selection = Assert.Single(router.Events.Replay(0), entry => entry.Kind == "request.selected");
            Assert.Equal(ticket.Id, selection.TicketId);
            Assert.Equal(winner, selection.Engine);
            Assert.DoesNotContain("m", router.GetStats().QueueDepths.Keys);
            await ticket.CompletionTask.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(TicketState.Completed, ticket.State);
            Assert.Equal(winner == "a" ? 1 : 0, firstHandler.CompletionCalls);
            Assert.Equal(winner == "b" ? 1 : 0, secondHandler.CompletionCalls);
        }
        finally
        {
            first.EndRequest(firstPressure);
            second.EndRequest(0);
        }
    }

    [Theory(Timeout = 20_000)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OnlyAnExplicitMinimumRequiresAMeasuredModelOnlyWindow(bool explicitMinimum)
    {
        using var handler = new FakeEngineHandler();
        await using var router = CreateRouter(handler, scheduler: null);
        await PublishServingWindowAsync(router, handler, "a", 0);
        const long minimum = 4;
        var request = Request("a", context: explicitMinimum ? minimum : null);
        Assert.Equal(minimum, RouterCore.EstimateContextTokens(RouterCore.PromptCharsProbe(request.Body), 4));
        var ticket = await router.EnqueueAsync("context", request);

        if (explicitMinimum)
        {
            Assert.False(router.TryDispatchOnce());
            Assert.Equal(TicketState.Queued, ticket.State);
            Assert.Equal(0, handler.CompletionCalls);
            await PublishServingWindowAsync(router, handler, "a", minimum);
        }

        Assert.True(router.TryDispatchOnce());
        Assert.Equal(ticket.Id, SelectedTicket(router));
        await ticket.CompletionTask.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(1, handler.CompletionCalls);
    }

    [Fact(Timeout = 20_000)]
    public async Task AWindowShrinkBeforeExactTakeLeavesTheExplicitTicketQueued()
    {
        using var handler = new FakeEngineHandler();
        var scheduler = new RecordingScheduler();
        await using var router = CreateRouter(handler, scheduler);
        await PublishServingWindowAsync(router, handler, "a", 32);
        var ticket = await router.EnqueueAsync("context", Request("a", context: 32));
        var before = router.Engines["fake"].Capability;
        var selecting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        scheduler.OnSelect = _ =>
        {
            selecting.TrySetResult();
            release.Task.WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult();
        };

        var dispatch = Task.Run(router.TryDispatchOnce);
        try
        {
            await selecting.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await PublishServingWindowAsync(router, handler, "a", 31);
            var after = router.Engines["fake"].Capability;
            Assert.Same(before.ModelRoster, after.ModelRoster);
            Assert.Equal(31L, after.Serving.WindowFor("a"));
        }
        finally
        {
            scheduler.OnSelect = null;
            release.TrySetResult();
            await dispatch.WaitAsync(TimeSpan.FromSeconds(5));
        }

        Assert.Equal(TicketState.Queued, ticket.State);
        Assert.DoesNotContain(router.Events.Replay(0), entry => entry.Kind == "request.selected");
        Assert.False(router.TryDispatchOnce());
        Assert.Equal(0, handler.CompletionCalls);

        await PublishServingWindowAsync(router, handler, "a", 32);
        Assert.True(router.TryDispatchOnce());
        Assert.Equal(ticket.Id, SelectedTicket(router));
        await ticket.CompletionTask.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(1, handler.CompletionCalls);
    }

    [Fact(Timeout = 20_000)]
    public async Task OrdinaryExactTakeRejectsExpiryDuringSelection()
    {
        using var handler = new FakeEngineHandler();
        var scheduler = new RecordingScheduler();
        var clock = new ManualClock();
        await using var router = CreateRouter(handler, scheduler, clock);
        await PublishServingWindowAsync(router, handler, "a", 32);
        var window = TimeSpan.FromHours(1);
        var ticket = await router.EnqueueAsync("context", Request("a", context: 32, maxQueueTime: window));
        router.BeforeQueueTakeForTests = _ => clock.AdvanceToTicks(window.Ticks, fireTimers: false);

        Assert.False(router.TryDispatchOnce());

        var error = await Assert.ThrowsAsync<RouterRequestException>(() => ticket.CompletionTask);
        Assert.Equal("deadline_exceeded", error.Code);
        Assert.DoesNotContain(router.Events.Replay(0), entry => entry.Kind == "request.selected");
        Assert.Equal(0, handler.CompletionCalls);
    }

    [Fact]
    public async Task DispatchDeadlineUsesElapsedTimeWhenTheWallClockMoves()
    {
        using var handler = new FakeEngineHandler();
        var scheduler = new RecordingScheduler { Decision = SchedulerDecision.Wait("unavailable") };
        var clock = new ManualClock();
        await using var router = CreateRouter(handler, scheduler, clock);
        var request = Request("a", context: 32, maxQueueTime: TimeSpan.FromTicks(1));
        var ticket = await router.EnqueueAsync("first", request);
        Assert.Equal(1L, clock.NextDue);

        clock.UtcNow += TimeSpan.FromDays(1);
        Assert.False(router.TryDispatchOnce());
        Assert.Equal(TicketState.Queued, ticket.State);
        Assert.Equal(DateTimeOffset.UnixEpoch, ticket.QueuedAt);

        clock.UtcNow -= TimeSpan.FromDays(2);
        // Leave the due timer pending so only the scan can expire the ticket.
        clock.AdvanceToTicks(1, fireTimers: false);
        Assert.False(router.TryDispatchOnce());
        Assert.Equal(TicketState.Failed, ticket.State);
        var error = await Assert.ThrowsAsync<RouterRequestException>(() => ticket.CompletionTask);
        Assert.Equal("deadline_exceeded", error.Code);
        Assert.Equal("deadline_exceeded", ticket.ErrorCode);
        Assert.Equal(0, clock.ActiveTimers);
        var feed = router.Events.Replay(0).Where(entry => entry.TicketId == ticket.Id).ToArray();
        Assert.Single(feed, entry => entry.Kind == "request.failed");
        Assert.DoesNotContain(feed, entry => entry.Kind == "request.selected");
        Assert.Equal(0, handler.CompletionCalls);
    }

    private static (long AllocatedBytes, long Checksum, int MatchingReads) MeasureDispatchReads(
        EngineRuntime engine, EngineCapability published, int reads)
    {
        var publishedRoster = published.ModelRoster;
        long checksum = 0;
        var matchingReads = 0;
        var start = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < reads; i++)
        {
            var observation = engine.ReadDispatchObservation();
            var roster = observation.Capability.ModelRoster;
            if (ReferenceEquals(published, observation.Capability) && ReferenceEquals(publishedRoster, roster))
                matchingReads++;
            checksum += roster.Count + observation.Inflight + observation.InflightTokenProxy +
                observation.SlotLimit + (observation.HasCapacity ? 1 : 0);
        }
        var allocatedBytes = GC.GetAllocatedBytesForCurrentThread() - start;
        return (allocatedBytes, checksum, matchingReads);
    }

    private static string? SelectedTicket(RouterCore router) =>
        Assert.Single(router.Events.Replay(0), entry => entry.Kind == "request.selected").TicketId;

    private static async Task PublishServingWindowAsync(RouterCore router, FakeEngineHandler handler,
                                                        string model, long window)
    {
        using var stop = new CancellationTokenSource();
        var observed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void Observe(RouterEvent entry)
        {
            if (entry.Kind == "engine.health" && entry.Engine == "fake") observed.TrySetResult();
        }

        handler.LoadedModels = [model];
        handler.NCtx = window;
        router.Events.Subscribe(Observe);
        try
        {
            router.Engines["fake"].StartHealthLoop(stop.Token);
            await observed.Task.WaitAsync(TimeSpan.FromSeconds(5));
        }
        finally
        {
            router.Events.Unsubscribe(Observe);
            stop.Cancel();
        }
    }

    private static RouterCore CreateRouter(FakeEngineHandler handler, IRequestScheduler? scheduler,
                                           TimeProvider? clock = null, int maxQueuePerModel = 64) =>
        new(new RouterConfig
        {
            AutoSwitch = false,
            Scheduler = new SchedulerConfig { MaxQueuePerModel = maxQueuePerModel },
            Engines = new Dictionary<string, EngineDefinition>(StringComparer.Ordinal)
            {
                ["fake"] = new()
                {
                    Name = "fake",
                    Endpoint = new Uri("http://engine.invalid/v1/"),
                    Health = new HealthProbeDefinition { Path = "/props", IntervalMs = 3_600_000 },
                    Catalog = new Dictionary<string, EngineModelDefinition>(StringComparer.Ordinal)
                    {
                        ["a"] = new() { Name = "a" },
                        ["b"] = new() { Name = "b" },
                        ["c"] = new() { Name = "c" },
                    },
                },
            },
            HttpHandlerFactory = _ => handler,
        }, scheduler, events: null, clock: clock ?? TimeProvider.System);

    private static InferenceRequest Request(string model, long? context, TimeSpan? maxQueueTime = null) =>
        new()
        {
            Model = model,
            Body = """{"messages":[{"role":"user","content":"queue dispatch"}]}"""u8.ToArray(),
            Options = new RouterRequestOptions { RequiredContext = context, MaxQueueTime = maxQueueTime },
        };

    private sealed class RecordingScheduler : IRequestScheduler
    {
        internal List<QueuedRequest> Seen { get; } = [];
        internal SchedulerView? LastView { get; private set; }
        internal Action<QueuedRequest>? OnSelect { get; set; }
        internal SchedulerDecision Decision { get; init; } = new() { Engine = "fake" };

        public SchedulerDecision SelectNext(QueuedRequest request, SchedulerView view, RouterConfig config)
        {
            Seen.Add(request);
            LastView = view;
            OnSelect?.Invoke(request);
            return Decision;
        }
    }

    private sealed class ManualClock : ReadinessDeadlineTests.ManualClock
    {
        internal DateTimeOffset UtcNow { get; set; } = DateTimeOffset.UnixEpoch;

        public override DateTimeOffset GetUtcNow() => UtcNow;
    }
}
