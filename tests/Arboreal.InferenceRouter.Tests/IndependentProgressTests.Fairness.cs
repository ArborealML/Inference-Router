using System.Threading.Channels;

namespace Arboreal.InferenceRouter.Tests;

public sealed partial class IndependentProgressTests
{
    [Theory(Timeout = 20_000)]
    [InlineData("below-threshold")]
    [InlineData("before-probe")]
    [InlineData("after-probe")]
    [InlineData("before-removal")]
    public async Task FairnessPrecedenceRechecksTheThresholdAtExactTake(string cut)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var ct = timeout.Token;
        var clock = new ReadinessDeadlineTests.ManualClock();
        using var local = new FakeEngineHandler { LoadedModels = ["shared"] };
        using var remote = new FakeEngineHandler { LoadedModels = ["other"] };
        await using var router = MakeRouter(local, remote, null, ["shared"], ["other"], 1, clock);
        await ProbeAllAsync(router, ct);

        var low = router.RegisterThread("older", ThreadPriority.Background());
        var high = router.RegisterThread("younger", ThreadPriority.Interactive());
        var older = await router.EnqueueAsync(low.ThreadId, Request("shared", "older"), ct);
        clock.AdvanceTo(119_999);
        var younger = await router.EnqueueAsync(high.ThreadId, Request("shared", "younger"), ct);
        low.SetPriority(ThreadPriority.Low());
        if (cut == "before-probe")
            router.BeforeAdmissionCommitForTests = ticket =>
            {
                if (ticket == younger) clock.AdvanceTo(120_000, fireTimers: false);
            };
        if (cut == "after-probe")
            router.AfterPredecessorProbeForTests = () => clock.AdvanceTo(120_000, fireTimers: false);
        if (cut == "before-removal")
            router.BeforeQueueTakeForTests = ticket =>
            {
                if (ticket == younger) clock.AdvanceTo(120_000, fireTimers: false);
            };

        var crosses = cut != "below-threshold";
        if (cut is "after-probe" or "before-removal")
        {
            Assert.True(router.TryDispatchOnce());
            Assert.DoesNotContain(router.Events.Replay(0), entry => entry.Kind == "request.selected");
        }
        Assert.True(router.TryDispatchOnce());
        Assert.Equal(crosses ? older.Id : younger.Id,
            Assert.Single(router.Events.Replay(0), entry => entry.Kind == "request.selected").TicketId);
        await (crosses ? older : younger).CompletionTask.WaitAsync(ct);
    }

    [Fact(Timeout = 20_000)]
    public async Task FairnessOrdersOverdueTicketsAcrossModelsOnEachAvailableLane()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var ct = timeout.Token;
        var clock = new ReadinessDeadlineTests.ManualClock();
        using var local = new FakeEngineHandler { LoadedModels = ["left", "left-other"], HoldCompletions = true };
        using var remote = new FakeEngineHandler { LoadedModels = ["right"], HoldCompletions = true };
        await using var router = MakeRouter(local, remote, null, ["left", "left-other"], ["right"], 1, clock);
        await ProbeAllAsync(router, ct);

        var low = router.RegisterThread("first", ThreadPriority.Background());
        var high = router.RegisterThread("second", ThreadPriority.Interactive());
        var left = await router.EnqueueAsync(low.ThreadId, Request("left", "first left"), ct);
        var competing = await router.EnqueueAsync(high.ThreadId, Request("left-other", "second left"), ct);
        var right = await router.EnqueueAsync("first-right", Request("right", "first right"), ct);
        clock.AdvanceTo(119_999);
        await router.EnqueueAsync(high.ThreadId, Request("right", "second right"), ct);
        clock.AdvanceTo(120_000);

        try
        {
            Assert.True(router.TryDispatchRound());
            Assert.Equal([left.Id, right.Id], router.Events.Replay(0)
                .Where(entry => entry.Kind == "request.selected").Select(entry => entry.TicketId));
            Assert.Equal(TicketState.Queued, competing.State);
        }
        finally
        {
            local.ReleaseGate();
            remote.ReleaseGate();
        }
        await Task.WhenAll(left.CompletionTask, right.CompletionTask).WaitAsync(ct);
    }

    [Fact(Timeout = 20_000)]
    public async Task FairnessWakesOnceForAgeAndParksWithTheOverdueLaneBlocked()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var ct = timeout.Token;
        var clock = new ReadinessDeadlineTests.ManualClock();
        var entered = NewBarrier();
        using var local = new FakeEngineHandler { LoadedModels = ["left"], HoldCompletions = true,
            AfterHeldCompletionEnteredForTests = () => entered.TrySetResult() };
        using var remote = new FakeEngineHandler { LoadedModels = ["right"] };
        await using var router = MakeRouter(local, remote, null, ["left"], ["right"], 1, clock);
        await ProbeAllAsync(router, ct);
        var holder = await router.EnqueueAsync("holder", Request("left", "held"), ct);
        Assert.True(router.TryDispatchOnce());
        await entered.Task.WaitAsync(ct);

        using var cancelWaiter = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var old = await router.EnqueueAsync("blocked", Request("left", "overdue"), cancelWaiter.Token);
        var parks = Channel.CreateUnbounded<Task>();
        router.AfterDispatchParkForTests = wake => parks.Writer.TryWrite(wake);
        var dispatcher = router.DispatchLoop();

        try
        {
            var before = await parks.Reader.ReadAsync(ct);
            var due = TimeSpan.FromMilliseconds(120_000).Ticks;
            Assert.True(clock.HasTimerAt(due));
            var duplicateWake = clock.CaptureCallback(due);
            clock.AdvanceTo(119_999);
            Assert.False(before.IsCompleted);
            clock.AdvanceTo(120_000);
            var after = await parks.Reader.ReadAsync(ct);
            Assert.True(before.IsCompletedSuccessfully);
            Assert.False(clock.HasTimerAt(due));
            Assert.False(after.IsCompleted);

            var independent = await router.EnqueueAsync("independent", Request("right", "independent"), ct);
            await independent.CompletionTask.WaitAsync(ct);
            await parks.Reader.ReadAsync(ct);
            duplicateWake();
            await parks.Reader.ReadAsync(ct);
            Assert.Equal(TicketState.Queued, old.State);

            await cancelWaiter.CancelAsync();
            var canceled = await Assert.ThrowsAsync<RouterRequestException>(() => old.CompletionTask.WaitAsync(ct));
            Assert.Equal("cancelled", canceled.Code);
            local.ReleaseGate();
            await holder.CompletionTask.WaitAsync(ct);
        }
        finally
        {
            local.ReleaseGate();
            await router.DisposeAsync();
            await dispatcher.WaitAsync(ct);
        }
    }

    [Fact(Timeout = 20_000)]
    public async Task FairnessDoesNotGiveAnOverdueModelSwapPrecedenceOverResidentWork()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var ct = timeout.Token;
        var clock = new ReadinessDeadlineTests.ManualClock();
        var entered = NewBarrier();
        var warmEntered = NewBarrier();
        using var local = new FakeEngineHandler { LoadedModels = ["resident"], HoldCompletions = true, TotalSlots = 2,
            AfterHeldCompletionEnteredForTests = () =>
            {
                if (!entered.TrySetResult()) warmEntered.TrySetResult();
            } };
        using var remote = new FakeEngineHandler { LoadedModels = ["other"] };
        var provider = new LocalProvider(onLaunch: target => local.LoadedModels = [target.Model]);
        await using var router = MakeRouter(local, remote, provider, ["resident", "cold"], ["other"], 2, clock);
        await ProbeAllAsync(router, ct);
        var active = await router.EnqueueAsync("active", Request("resident", "held"), ct);
        Assert.True(router.TryDispatchOnce());
        await entered.Task.WaitAsync(ct);
        var startupLaunches = provider.Launches;
        var group = Assert.IsType<LocalLifecycleGroup>(router.LocalGroup("local"));

        try
        {
            var low = router.RegisterThread("cold", ThreadPriority.Background());
            var high = router.RegisterThread("warm", ThreadPriority.Interactive());
            var warm = await router.EnqueueAsync(high.ThreadId, Request("resident", "younger"), ct);
            var oldest = await router.EnqueueAsync(low.ThreadId, Request("cold", "overdue"), ct);
            clock.AdvanceTo(150_000);
            var independent = await router.EnqueueAsync("other", Request("other", "independent"), ct);

            // Age gives the swap no precedence. The provisional claim blocks the drain, and
            // the resident request queued before the swap keeps its lane.
            Assert.True(router.TryDispatchRound());
            Assert.NotEqual(TicketState.Queued, warm.State);
            Assert.Equal(TicketState.Queued, oldest.State);
            Assert.Null(group.ReadDrainInterest().Owner);

            // The first round can observe the cold wait before the warm request acquires
            // its physical HTTP use. Refresh the evidence once both resident forwards are held.
            await warmEntered.Task.WaitAsync(ct);
            await independent.CompletionTask.WaitAsync(ct);
            Assert.Equal(2, router.Engines["local"].InferenceUses);
            Assert.False(router.TryDispatchRound());
            var waiting = Assert.IsType<TicketSnapshot>(router.TryGetTicket(oldest.Id));
            Assert.Equal("resident_chain_open", waiting.QueueWaitReason);
            var advice = Assert.IsType<QueueDispatchObservation>(waiting.QueueDispatch);
            Assert.Null(advice.AcceptedDrainScope);
            var heldEvents = router.Events.Replay(0);
            Assert.Contains(heldEvents, row => row.TicketId == oldest.Id && row.Kind == "request.waiting" &&
                row.QueueDispatch?.ObservationId == advice.ObservationId);
            Assert.DoesNotContain(heldEvents, row => row.TicketId == oldest.Id &&
                (row.Kind == "request.selected" || row.QueueDispatch?.AcceptedDrainScope is not null));
            Assert.Null(group.ReadDrainInterest().Owner);
            Assert.Equal(startupLaunches, provider.Launches);

            local.ReleaseGate();
            await Task.WhenAll(active.CompletionTask, warm.CompletionTask).WaitAsync(ct);
            while (router.Engines["local"].Inflight != 0 || !group.IsIdle)
            {
                ct.ThrowIfCancellationRequested();
                await Task.Yield();
            }
            Assert.True(router.TryDispatchOnce());
            await oldest.CompletionTask.WaitAsync(ct);
            Assert.Equal(startupLaunches + 1, provider.Launches);
            Assert.Equal([active.Id, warm.Id, oldest.Id], router.Events.Replay(0)
                .Where(row => row.Engine == "local" && row.Kind == "request.selected").Select(row => row.TicketId!));
        }
        finally
        {
            local.ReleaseGate();
        }
    }
}
