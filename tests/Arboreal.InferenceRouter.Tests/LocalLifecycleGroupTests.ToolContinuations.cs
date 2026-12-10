using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Threading.Channels;

namespace Arboreal.InferenceRouter.Tests;

public sealed partial class LocalLifecycleGroupTests
{
    private const string ParentMessage = """{"role":"user","content":"call a tool"}""";
    private const string AssistantMessage = """
        {"role":"assistant","content":null,"tool_calls":[{"id":"call_0","type":"function","function":{"name":"lookup","arguments":"{\"a\":1,\"b\":2}"}}]}
        """;
    private const string ToolResult = """{"role":"tool","tool_call_id":"call_0","content":""}""";
    private const string BufferedToolFinish = """
        {"model":"model","choices":[{"index":0,"finish_reason":"tool_calls","message":{"role":"assistant","content":null,"tool_calls":[{"id":"call_0","type":"function","function":{"name":"lookup","arguments":"{\"b\":2,\"a\":1}"}}]}}]}
        """;
    private const string OrdinaryFinish = """{"choices":[{"index":0,"finish_reason":"stop","message":{"role":"assistant","content":"ok"}}]}""";
    private static readonly string s_streamedToolFinish = """
        data: {"model":"model","choices":[{"index":0,"delta":{"role":"assistant","tool_calls":[{"index":0,"id":"call_0","type":"function","function":{"name":"look","arguments":"{\"a\""}}]},"finish_reason":null}]}

        data: {"choices":[{"index":0,"delta":{"tool_calls":[{"index":0,"id":null,"type":null,"function":{"name":"up","arguments":":1,\"b\":2}"}}]},"finish_reason":null}]}

        data: {"choices":[{"index":0,"delta":{},"finish_reason":"tool_calls"}]}

        data: {"choices":[],"usage":{"prompt_tokens":2,"completion_tokens":3,"total_tokens":5}}

        data: [DONE]
        """ + "\n\n";

    [Theory(Timeout = 20_000)]
    [InlineData(false, "1.0", "1", false, true)]
    [InlineData(true, "1.0", "1", false, true)]
    [InlineData(false, "1e0", "1", false, true)]
    [InlineData(true, "1e0", "1", false, true)]
    [InlineData(false, "9007199254740993", "9007199254740992", false, false)]
    [InlineData(true, "9007199254740993", "9007199254740992", false, false)]
    [InlineData(false, "-0.0", "0", false, false)]
    [InlineData(true, "-0.0", "0", false, false)]
    [InlineData(false, "1.0", "1", true, false)]
    [InlineData(true, "1.0", "1", true, false)]
    public async Task ToolContinuationMatchesPiReserializedArgumentNumbers(bool stream, string emitted, string returned,
        bool changedHistory, bool qualifies)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        var ct = timeout.Token;
        var clock = new ReadinessDeadlineTests.ManualClock();
        using var backend = new ContinuationBackend(1, "model");
        using var alternate = new ContinuationBackend(1, "alternate");
        var originalResponse = stream ? s_streamedToolFinish : BufferedToolFinish;
        var response = stream
            ? originalResponse.Replace(""":1,\"b""", $$""":{{emitted}},\"b""", StringComparison.Ordinal)
            : originalResponse.Replace("""\"a\":1""", $$"""\"a\":{{emitted}}""", StringComparison.Ordinal);
        Assert.NotEqual(originalResponse, response);
        var parentAnswer = backend.Plan(response, stream);
        var nextAnswer = backend.Plan(OrdinaryFinish);
        await using var router = StartContinuationRouter(clock, backend, alternate: alternate);
        var feed = new ContinuationFeed(router);

        try
        {
            var parent = await QueueContinuation(router, "parent", ParentMessage, ct, stream);
            await parentAnswer.Entered.Task.WaitAsync(ct);
            parentAnswer.Release();
            await parent.CompletionTask.WaitAsync(ct);
            await ConfigReloadWireTests.WaitUntilAsync(() => router.LocalGroup("model")!.IsIdle, ct);
            var peer = await QueueContinuation(router, "peer", ParentMessage, ct, model: "alternate");
            await feed.WaitAsync(peer, "tool_continuation_grace", ct);

            var history = changedHistory ? ParentMessage.Replace("\"content\":", "\"content\": ", StringComparison.Ordinal)
                : ParentMessage;
            var messages = ChildMessages(history).Replace("""\"a\":1""", $$"""\"a\":{{returned}}""", StringComparison.Ordinal);
            var child = await QueueContinuation(router, "parent", messages, ct);
            var output = stream ? ReadStreamToolProof(response) :
                ToolContinuationTranscript.Buffered(Encoding.UTF8.GetBytes(response), "model");
            var prefix = ToolContinuationTranscript.ParentPrefix(RequestBytes(ParentMessage));
            Assert.NotNull(output);
            Assert.NotNull(prefix);
            Assert.Equal(qualifies, ToolContinuationTranscript.Continuation(RequestBytes(messages)) ==
                new ToolContinuationTranscript.Candidate(prefix, output.Value));
            if (!qualifies)
            {
                await feed.WaitAsync(child, "lifecycle_group_reserved", ct);
                clock.AdvanceTo(500);
            }
            await nextAnswer.Entered.Task.WaitAsync(ct);
            var expected = qualifies ? new[] { parent.Id, child.Id, peer.Id } : [parent.Id, peer.Id, child.Id];
            nextAnswer.Release();
            await Task.WhenAll(peer.CompletionTask, child.CompletionTask).WaitAsync(ct);
            Assert.Equal(expected, feed.Selections());
        }
        finally
        {
            parentAnswer.Release();
            nextAnswer.Release();
        }
    }

    [Theory(Timeout = 20_000)]
    [InlineData(false, 0)]
    [InlineData(false, 150_000)]
    [InlineData(true, 0)]
    public async Task ToolContinuationKeepsAnAlreadyQueuedSwapBehindConsecutiveToolCalls(bool stream, int waitMs)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        var ct = timeout.Token;
        var clock = new ReadinessDeadlineTests.ManualClock();
        using var backend = new ContinuationBackend(1, "model");
        using var alternate = new ContinuationBackend(1, "alternate");
        var parentAnswer = backend.Plan(stream ? s_streamedToolFinish : BufferedToolFinish, stream);
        var continuationAnswer = backend.Plan(BufferedToolFinish);
        var finalAnswer = backend.Plan(OrdinaryFinish);
        await using var router = StartContinuationRouter(clock, backend, alternate: alternate);
        var feed = new ContinuationFeed(router);

        var parent = await QueueContinuation(router, "parent", ParentMessage, ct, stream);
        await parentAnswer.Entered.Task.WaitAsync(ct);
        var swap = await QueueContinuation(router, "swap", ParentMessage, ct, model: "alternate");
        await AssertProvisionalResidencyWaitAsync(router, feed, swap, ct, parent);
        if (waitMs > 0)
        {
            clock.AdvanceTo(waitMs);
            await feed.WaitAsync(swap, "lifecycle_group_draining", ct, accepted: "shared");
            Assert.Equal(TicketState.Executing, parent.State);
        }
        parentAnswer.Release();
        await parent.CompletionTask.WaitAsync(ct);
        await feed.WaitAsync(swap, "tool_continuation_grace", ct);
        Assert.Contains(router.Events.Replay(0), row => row.TicketId == parent.Id &&
            row.Kind == "residency.release" && row.Reason == (waitMs == 0 ? "tool_continuation" : "contested_window"));

        var child = await QueueContinuation(router, "parent", ChildMessages(), ct);
        await continuationAnswer.Entered.Task.WaitAsync(ct);
        continuationAnswer.Release();
        await child.CompletionTask.WaitAsync(ct);
        var final = await QueueContinuation(router, "parent", ChildMessages(ChildMessages()), ct);
        await finalAnswer.Entered.Task.WaitAsync(ct);
        Assert.Equal([parent.Id, child.Id, final.Id], feed.Selections());
        Assert.Equal(TimeSpan.FromMilliseconds(waitMs).Ticks, clock.GetTimestamp());
        finalAnswer.Release();
        await Task.WhenAll(final.CompletionTask, swap.CompletionTask).WaitAsync(ct);
        Assert.Equal([parent.Id, child.Id, final.Id, swap.Id], feed.Selections());
    }

    private static async Task AssertProvisionalResidencyWaitAsync(RouterCore router, ContinuationFeed feed,
        RouterTicket replacement, CancellationToken ct, params RouterTicket[] parents)
    {
        await feed.WaitAsync(replacement, "resident_chain_open", ct);
        var active = router.Events.Replay(0);
        Assert.All(parents, parent =>
        {
            Assert.Contains(active, row => row.TicketId == parent.Id && row.Kind == "residency.claim" &&
                row.Engine == "model" && row.Model == "model" && row.Reason == "admitted");
            Assert.DoesNotContain(active, row => row.TicketId == parent.Id && row.Kind == "residency.release");
            Assert.Equal(TicketState.Executing, parent.State);
        });
        Assert.DoesNotContain(active, row => row.TicketId == replacement.Id &&
            row.QueueDispatch?.AcceptedDrainScope is not null);
        Assert.Null(router.LocalGroup("model")!.ReadDrainInterest().Owner);
        Assert.Equal(parents.Select(static parent => parent.Id).ToArray(), feed.Selections());
    }

    [Theory(Timeout = 20_000)]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ToolContinuationKeepsSuccessfulParentAcrossDisconnect(bool afterPhysicalRelease)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        var ct = timeout.Token;
        using var parentConnection = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var clock = new ReadinessDeadlineTests.ManualClock();
        using var backend = new ContinuationBackend(1, "model");
        using var alternate = new ContinuationBackend(1, "alternate");
        var parentAnswer = backend.Plan(BufferedToolFinish);
        var nextAnswer = backend.Plan(OrdinaryFinish);
        await using var router = StartContinuationRouter(clock, backend, alternate: alternate);
        var feed = new ContinuationFeed(router);

        var parent = await QueueContinuation(router, "parent", ParentMessage, parentConnection.Token);
        await parentAnswer.Entered.Task.WaitAsync(ct);
        if (!afterPhysicalRelease)
            router.Events.Subscribe(value =>
            {
                // The success event runs on the producer before it can retire its physical lease.
                if (value.Kind == "request.completed" && value.TicketId == parent.Id) parentConnection.Cancel();
            });

        parentAnswer.Release();
        await parent.CompletionTask.WaitAsync(ct);
        await ConfigReloadWireTests.WaitUntilAsync(() => router.LocalGroup("model")!.IsIdle, ct);
        var peer = await QueueContinuation(router, "peer", ParentMessage, ct, model: "alternate");
        var grace = feed.WaitAsync(peer, "tool_continuation_grace", ct);
        await Task.WhenAny(grace, nextAnswer.Entered.Task).WaitAsync(ct);
        Assert.True(grace.IsCompletedSuccessfully);
        if (afterPhysicalRelease) await parentConnection.CancelAsync();
        Assert.True(parentConnection.IsCancellationRequested);
        clock.AdvanceTo(51);

        var child = await QueueContinuation(router, "parent", ChildMessages(), ct);
        await nextAnswer.Entered.Task.WaitAsync(ct);
        Assert.Equal([parent.Id, child.Id], feed.Selections());
        nextAnswer.Release();
        await Task.WhenAll(child.CompletionTask, peer.CompletionTask).WaitAsync(ct);
        Assert.Equal([parent.Id, child.Id, peer.Id], feed.Selections());
    }

    [Fact(Timeout = 20_000)]
    public async Task ToolContinuationKeepsSuccessfulParentAcrossDisconnectOnlyAfterSettlement()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        var ct = timeout.Token;
        using var parentConnection = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var clock = new ReadinessDeadlineTests.ManualClock();
        using var backend = new ContinuationBackend(1, "model");
        var parentAnswer = backend.Plan(BufferedToolFinish);
        var peerAnswer = backend.Plan(OrdinaryFinish);
        await using var router = StartContinuationRouter(clock, backend);
        var feed = new ContinuationFeed(router);
        var parent = await QueueContinuation(router, "parent", ParentMessage, parentConnection.Token);
        await parentAnswer.Entered.Task.WaitAsync(ct);
        var peer = await QueueContinuation(router, "peer", ParentMessage, ct);
        var child = await QueueContinuation(router, "parent", ChildMessages(), ct);

        await parentConnection.CancelAsync();
        await Assert.ThrowsAsync<RouterRequestException>(() => parent.CompletionTask.WaitAsync(ct));
        Assert.Equal(TicketState.Cancelled, parent.State);
        await peerAnswer.Entered.Task.WaitAsync(ct);
        Assert.Equal([parent.Id, peer.Id], feed.Selections());
        peerAnswer.Release();
        await Task.WhenAll(child.CompletionTask, peer.CompletionTask).WaitAsync(ct);
    }

    [Theory(Timeout = 20_000)]
    [InlineData(500, "stale")]
    [InlineData(500, "ordinary")]
    [InlineData(0, "disabled")]
    public async Task ToolContinuationFallsBackAfterAHandoffOrWhenDisabled(int grace, string scenario)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        var ct = timeout.Token;
        var clock = new ReadinessDeadlineTests.ManualClock();
        using var backend = new ContinuationBackend(1, "model");
        using var alternate = new ContinuationBackend(1, "alternate");
        var parentAnswer = backend.Plan(BufferedToolFinish);
        var peerAnswer = alternate.Plan(OrdinaryFinish);
        await using var router = StartContinuationRouter(clock, backend, grace, alternate: alternate);
        var feed = new ContinuationFeed(router);

        var parent = await QueueContinuation(router, "parent", ParentMessage, ct);
        await parentAnswer.Entered.Task.WaitAsync(ct);
        var pendingBody = scenario switch
        {
            "stale" => ChildMessages(ParentMessage.Replace("call a tool", "old turn", StringComparison.Ordinal)),
            "ordinary" => ChildMessages() + "," + ParentMessage,
            _ => ChildMessages(),
        };
        parentAnswer.Release();
        await parent.CompletionTask.WaitAsync(ct);
        await ConfigReloadWireTests.WaitUntilAsync(() => router.LocalGroup("model")!.IsIdle, ct);
        var peer = await QueueContinuation(router, "peer", ParentMessage, ct, model: "alternate");
        if (grace > 0) await feed.WaitAsync(peer, "tool_continuation_grace", ct);
        var child = await QueueContinuation(router, "parent", pendingBody, ct);
        if (grace > 0)
        {
            await feed.WaitAsync(child, "lifecycle_group_reserved", ct);
            clock.AdvanceTo(grace);
        }
        await peerAnswer.Entered.Task.WaitAsync(ct);
        Assert.Equal([parent.Id, peer.Id], feed.Selections());
        peerAnswer.Release();
        await Task.WhenAll(peer.CompletionTask, child.CompletionTask).WaitAsync(ct);
    }

    [Theory(Timeout = 20_000)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ToolContinuationCanClaimImmediatelyAfterALongParent(bool advanceDuringTake)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        var ct = timeout.Token;
        var clock = new ReadinessDeadlineTests.ManualClock();
        using var backend = new ContinuationBackend(1, "model");
        using var alternate = new ContinuationBackend(1, "alternate");
        var parentAnswer = backend.Plan(BufferedToolFinish);
        var childAnswer = backend.Plan(OrdinaryFinish);
        int rolls = 0;
        await using var router = StartContinuationRouter(clock, backend, alternate: alternate, roll: () =>
        {
            Interlocked.Increment(ref rolls);
            return 0.8;
        });
        var feed = new ContinuationFeed(router);
        var parent = await QueueContinuation(router, "parent", ParentMessage, ct);
        await parentAnswer.Entered.Task.WaitAsync(ct);
        clock.AdvanceTo(60_000);
        router.SetThreadPriority("peer", ThreadPriority.Interactive());
        parentAnswer.Release();
        await parent.CompletionTask.WaitAsync(ct);
        await ConfigReloadWireTests.WaitUntilAsync(() => router.LocalGroup("model")!.IsIdle, ct);
        var peer = await QueueContinuation(router, "peer", ParentMessage, ct, model: "alternate");
        await feed.WaitAsync(peer, "tool_continuation_grace", ct);

        if (advanceDuringTake)
            router.BeforeQueueTakeForTests = ticket =>
            {
                if (ticket.ThreadId == "parent") clock.AdvanceTo(60_500, fireTimers: false);
            };
        var child = await QueueContinuation(router, "parent", ChildMessages(), ct);
        await childAnswer.Entered.Task.WaitAsync(ct);
        Assert.Equal([parent.Id, child.Id], feed.Selections());
        Assert.Equal(0, Volatile.Read(ref rolls));
        childAnswer.Release();
        await Task.WhenAll(peer.CompletionTask, child.CompletionTask).WaitAsync(ct);
        Assert.Equal([parent.Id, child.Id, peer.Id], feed.Selections());
    }

    [Fact(Timeout = 20_000)]
    public async Task ToolContinuationDoesNotPauseContentionForACancelledReturnAtExactTake()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        var ct = timeout.Token;
        using var childLifetime = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var clock = new ReadinessDeadlineTests.ManualClock();
        using var backend = new ContinuationBackend(1, "model");
        using var alternate = new ContinuationBackend(1, "alternate");
        var parentAnswer = backend.Plan(BufferedToolFinish);
        var peerAnswer = alternate.Plan(OrdinaryFinish);
        int rolls = 0;
        await using var router = StartContinuationRouter(clock, backend, alternate: alternate, roll: () =>
        {
            Interlocked.Increment(ref rolls);
            return 0.8;
        });
        long idleTicks = 0;
        router.ToolIdleMeasuredForTests = elapsed => Interlocked.Add(ref idleTicks, elapsed.Ticks);
        var feed = new ContinuationFeed(router);
        var parent = await QueueContinuation(router, "parent", ParentMessage, ct);
        await parentAnswer.Entered.Task.WaitAsync(ct);
        router.SetThreadPriority("peer", ThreadPriority.Background());
        parentAnswer.Release();
        await parent.CompletionTask.WaitAsync(ct);
        await ConfigReloadWireTests.WaitUntilAsync(() => router.LocalGroup("model")!.IsIdle, ct);
        var peer = await QueueContinuation(router, "peer", ParentMessage, ct, model: "alternate");
        await feed.WaitAsync(peer, "tool_continuation_grace", ct);

        var checkingReturn = ConfigReloadWireTests.Gate();
        var finishTake = ConfigReloadWireTests.Gate();
        router.BeforeQueueTakeForTests = ticket =>
        {
            if (ticket.ThreadId != "parent") return;
            checkingReturn.TrySetResult();
            finishTake.Task.WaitAsync(ct).GetAwaiter().GetResult();
        };
        clock.AdvanceTo(250);
        try
        {
            var child = await QueueContinuation(router, "parent", ChildMessages(), childLifetime.Token);
            await checkingReturn.Task.WaitAsync(ct);
            clock.AdvanceTo(750);
            Assert.Equal(0, Volatile.Read(ref rolls));
            var cancellation = childLifetime.CancelAsync();
            finishTake.TrySetResult();
            await cancellation.WaitAsync(ct);
            await Assert.ThrowsAsync<RouterRequestException>(() => child.CompletionTask.WaitAsync(ct));
            await peerAnswer.Entered.Task.WaitAsync(ct);
            Assert.Equal([parent.Id, peer.Id], feed.Selections());
            Assert.Equal(1, Volatile.Read(ref rolls));
            Assert.Equal(TimeSpan.FromMilliseconds(750).Ticks, Interlocked.Read(ref idleTicks));
        }
        finally
        {
            finishTake.TrySetResult();
            peerAnswer.Release();
        }
        await peer.CompletionTask.WaitAsync(ct);
    }

    [Fact(Timeout = 20_000)]
    public async Task ToolContinuationRollsOncePerTickAcrossWakesAndCompetitorChanges()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        var ct = timeout.Token;
        using var firstPeerLifetime = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var clock = new ReadinessDeadlineTests.ManualClock();
        using var backend = new ContinuationBackend(1, "model");
        using var alternate = new ContinuationBackend(1, "alternate");
        var parentAnswer = backend.Plan(BufferedToolFinish);
        var peerAnswer = alternate.Plan(OrdinaryFinish);
        double[] draws = [0.799_999, 0.7, 0.64, 0.56, 0.5];
        int rolls = 0;
        await using var router = StartContinuationRouter(clock, backend, alternate: alternate,
            roll: () => draws[Interlocked.Increment(ref rolls) - 1]);
        var feed = new ContinuationFeed(router);
        var parent = await QueueContinuation(router, "parent", ParentMessage, ct);
        await parentAnswer.Entered.Task.WaitAsync(ct);
        parentAnswer.Release();
        await parent.CompletionTask.WaitAsync(ct);
        await ConfigReloadWireTests.WaitUntilAsync(() => router.LocalGroup("model")!.IsIdle, ct);
        var firstPeer = await QueueContinuation(router, "first-peer", ParentMessage, firstPeerLifetime.Token, model: "alternate");
        await feed.WaitAsync(firstPeer, "tool_continuation_grace", ct);

        var replayWake = clock.CaptureCallback(TimeSpan.FromMilliseconds(500).Ticks);
        clock.AdvanceTo(500);
        await ConfigReloadWireTests.WaitUntilAsync(() => clock.HasTimerAt(TimeSpan.FromMilliseconds(1_000).Ticks), ct);
        Assert.Equal(1, Volatile.Read(ref rolls));
        replayWake();
        replayWake();

        clock.AdvanceTo(750);
        var secondPeer = await QueueContinuation(router, "second-peer", ParentMessage, ct, model: "alternate");
        await feed.WaitAsync(secondPeer, "lifecycle_group_reserved", ct);
        await firstPeerLifetime.CancelAsync();
        await Assert.ThrowsAsync<RouterRequestException>(() => firstPeer.CompletionTask.WaitAsync(ct));
        await feed.WaitAsync(secondPeer, "tool_continuation_grace", ct);
        Assert.Equal(1, Volatile.Read(ref rolls));

        for (int tick = 2; tick < 5; tick++)
        {
            clock.AdvanceTo(tick * 500);
            await ConfigReloadWireTests.WaitUntilAsync(() => clock.HasTimerAt(TimeSpan.FromMilliseconds((tick + 1) * 500).Ticks), ct);
            Assert.Equal(tick, Volatile.Read(ref rolls));
            Assert.False(peerAnswer.Entered.Task.IsCompleted);
        }
        clock.AdvanceTo(2_500);
        await peerAnswer.Entered.Task.WaitAsync(ct);
        Assert.Equal(5, Volatile.Read(ref rolls));
        Assert.Equal([parent.Id, secondPeer.Id], feed.Selections());
        peerAnswer.Release();
        await secondPeer.CompletionTask.WaitAsync(ct);
    }

    [Theory]
    [InlineData(0, 0.8)]
    [InlineData(1, 0.725)]
    [InlineData(2, 0.65)]
    [InlineData(3, 0.575)]
    [InlineData(4, 0.5)]
    [InlineData(5, 0.5)]
    public void ToolContinuationInterpolatesEqualWeights(long completedRolls, double keep) =>
        Assert.Equal(keep, RouterCore.ToolKeepProbability(completedRolls, 4, 4), precision: 10);

    [Theory(Timeout = 20_000)]
    [InlineData(500)]
    [InlineData(750)]
    public async Task ToolContinuationOneLateWakeMakesOneDecisionAndDuplicatePeersDoNotStack(int interval)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        var ct = timeout.Token;
        var clock = new ReadinessDeadlineTests.ManualClock();
        using var backend = new ContinuationBackend(1, "model");
        using var alternate = new ContinuationBackend(1, "alternate");
        var parentAnswer = backend.Plan(BufferedToolFinish);
        var nextAnswer = backend.Plan(OrdinaryFinish);
        int rolls = 0;
        await using var router = StartContinuationRouter(clock, backend, alternate: alternate, grace: interval,
            roll: () => Interlocked.Increment(ref rolls) == 1 ? 0.799 : 0.7);
        var feed = new ContinuationFeed(router);
        var parent = await QueueContinuation(router, "parent", ParentMessage, ct);
        await parentAnswer.Entered.Task.WaitAsync(ct);
        parentAnswer.Release();
        await parent.CompletionTask.WaitAsync(ct);
        await ConfigReloadWireTests.WaitUntilAsync(() => router.LocalGroup("model")!.IsIdle, ct);
        var first = await QueueContinuation(router, "peer", ParentMessage, ct, model: "alternate");
        var second = await QueueContinuation(router, "peer", ParentMessage, ct, model: "alternate");
        var third = await QueueContinuation(router, "peer", ParentMessage, ct, model: "alternate");
        await feed.WaitAsync(first, "tool_continuation_grace", ct);

        Assert.True(clock.HasTimerAt(TimeSpan.FromMilliseconds(interval).Ticks));
        clock.AdvanceTo(interval * 4);
        await ConfigReloadWireTests.WaitUntilAsync(() => clock.HasTimerAt(TimeSpan.FromMilliseconds(interval * 5).Ticks), ct);
        await ConfigReloadWireTests.WaitUntilAsync(() => Volatile.Read(ref rolls) == 1, ct);

        clock.AdvanceTo(interval * 5);
        await ConfigReloadWireTests.WaitUntilAsync(() => clock.HasTimerAt(TimeSpan.FromMilliseconds(interval * 6).Ticks), ct);
        await ConfigReloadWireTests.WaitUntilAsync(() => Volatile.Read(ref rolls) == 2, ct);
        Assert.False(nextAnswer.Entered.Task.IsCompleted);

        var child = await QueueContinuation(router, "parent", ChildMessages(), ct);
        await nextAnswer.Entered.Task.WaitAsync(ct);
        Assert.Equal([parent.Id, child.Id], feed.Selections());
        nextAnswer.Release();
        await Task.WhenAll(first.CompletionTask, second.CompletionTask, third.CompletionTask, child.CompletionTask).WaitAsync(ct);
    }

    [Theory(Timeout = 20_000)]
    [InlineData(0, false, true)]
    [InlineData(0, true, false)]
    [InlineData(30_000, false, false)]
    public async Task ToolContinuationLaterRollsUseLivePriorityAndOriginalWait(int wait, bool raisePriority, bool keep)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        var ct = timeout.Token;
        var clock = new ReadinessDeadlineTests.ManualClock();
        using var backend = new ContinuationBackend(1, "model");
        using var alternate = new ContinuationBackend(1, "alternate");
        var parentAnswer = backend.Plan(BufferedToolFinish);
        var nextAnswer = backend.Plan(OrdinaryFinish);
        var peerAnswer = alternate.Plan(OrdinaryFinish);
        int rolls = 0;
        var interval = 500 + wait / 5;
        await using var router = StartContinuationRouter(clock, backend, alternate: alternate, grace: interval,
            roll: () => Interlocked.Increment(ref rolls) < 5 ? 0 : 0.47);
        var feed = new ContinuationFeed(router);
        var parent = await QueueContinuation(router, "parent", ParentMessage, ct);
        await parentAnswer.Entered.Task.WaitAsync(ct);
        parentAnswer.Release();
        await parent.CompletionTask.WaitAsync(ct);
        await ConfigReloadWireTests.WaitUntilAsync(() => router.LocalGroup("model")!.IsIdle, ct);
        var peer = await QueueContinuation(router, "peer", ParentMessage, ct, model: "alternate");
        await feed.WaitAsync(peer, "tool_continuation_grace", ct);

        for (int tick = 1; tick < 5; tick++)
        {
            clock.AdvanceTo(tick * interval);
            await ConfigReloadWireTests.WaitUntilAsync(() => clock.HasTimerAt(TimeSpan.FromMilliseconds((tick + 1) * interval).Ticks), ct);
        }
        if (raisePriority) router.SetThreadPriority("peer", ThreadPriority.High());
        clock.AdvanceTo(5 * interval);
        if (keep)
            await ConfigReloadWireTests.WaitUntilAsync(() => clock.HasTimerAt(TimeSpan.FromMilliseconds(6 * interval).Ticks), ct);
        else
            await peerAnswer.Entered.Task.WaitAsync(ct);
        Assert.Equal(5, Volatile.Read(ref rolls));
        var child = await QueueContinuation(router, "parent", ChildMessages(), ct);
        var winner = keep ? nextAnswer : peerAnswer;
        await winner.Entered.Task.WaitAsync(ct);
        Assert.Equal([parent.Id, keep ? child.Id : peer.Id], feed.Selections());
        nextAnswer.Release();
        peerAnswer.Release();
        await Task.WhenAll(peer.CompletionTask, child.CompletionTask).WaitAsync(ct);
    }

    [Fact(Timeout = 20_000)]
    public async Task ToolContinuationLetsAnOverduePeerGoBeforeAMatchingReturnWithoutDrawing()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        var ct = timeout.Token;
        var clock = new ReadinessDeadlineTests.ManualClock();
        using var backend = new ContinuationBackend(1, "model");
        var parentAnswer = backend.Plan(BufferedToolFinish);
        var peerAnswer = backend.Plan(OrdinaryFinish);
        int rolls = 0;
        await using var router = StartContinuationRouter(clock, backend,
            roll: () => { Interlocked.Increment(ref rolls); return 0; });
        var feed = new ContinuationFeed(router);
        var parent = await QueueContinuation(router, "parent", ParentMessage, ct);
        await parentAnswer.Entered.Task.WaitAsync(ct);
        var peer = await QueueContinuation(router, "peer", ParentMessage, ct);
        router.SetThreadPriority("peer", ThreadPriority.Background());
        clock.AdvanceTo(120_000);
        var child = await QueueContinuation(router, "parent", ChildMessages(), ct);
        await feed.WaitAsync(child, "thread_concurrency_limit", ct);
        parentAnswer.Release();
        await parent.CompletionTask.WaitAsync(ct);
        await peerAnswer.Entered.Task.WaitAsync(ct);
        Assert.Equal([parent.Id, peer.Id], feed.Selections());
        Assert.Equal(0, Volatile.Read(ref rolls));
        peerAnswer.Release();
        await Task.WhenAll(peer.CompletionTask, child.CompletionTask).WaitAsync(ct);
    }

    [Fact(Timeout = 20_000)]
    public async Task ToolContinuationSwapDrainsBothChainsAndExcludesNewWorkFromAFinishedThread()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        var ct = timeout.Token;
        var clock = new ReadinessDeadlineTests.ManualClock();
        using var backend = new ContinuationBackend(2, "model");
        using var alternate = new ContinuationBackend(1, "alternate");
        var firstTool = backend.Plan(BufferedToolFinish);
        var secondTool = backend.Plan(BufferedToolFinish);
        var firstFinal = backend.Plan(OrdinaryFinish);
        var secondFollowUp = backend.Plan(BufferedToolFinish);
        var secondFinal = backend.Plan(OrdinaryFinish);
        var swapAnswer = alternate.Plan(OrdinaryFinish);
        await using var router = StartContinuationRouter(clock, backend, alternate: alternate);
        var feed = new ContinuationFeed(router);

        var first = await QueueContinuation(router, "first", ParentMessage, ct);
        await firstTool.Entered.Task.WaitAsync(ct);
        var second = await QueueContinuation(router, "second", ParentMessage, ct);
        await secondTool.Entered.Task.WaitAsync(ct);
        var swap = await QueueContinuation(router, "swap", ParentMessage, ct, model: "alternate");
        await AssertProvisionalResidencyWaitAsync(router, feed, swap, ct, first, second);

        firstTool.Release();
        secondTool.Release();
        await Task.WhenAll(first.CompletionTask, second.CompletionTask).WaitAsync(ct);
        await feed.WaitAsync(swap, "tool_continuation_grace", ct, accepted: "shared");
        Assert.Same(swap, router.LocalGroup("model")!.ReadDrainInterest().Owner);

        var firstReturn = await QueueContinuation(router, "first", ChildMessages(), ct);
        await firstFinal.Entered.Task.WaitAsync(ct);
        firstFinal.Release();
        await firstReturn.CompletionTask.WaitAsync(ct);
        var newFirst = await QueueContinuation(router, "first", ParentMessage, ct);
        await feed.WaitAsync(newFirst, "lifecycle_group_reserved", ct);
        Assert.Equal([first.Id, second.Id, firstReturn.Id], feed.Selections());

        var secondReturn = await QueueContinuation(router, "second", ChildMessages(), ct);
        await secondFollowUp.Entered.Task.WaitAsync(ct);
        secondFollowUp.Release();
        await secondReturn.CompletionTask.WaitAsync(ct);
        var final = await QueueContinuation(router, "second", ChildMessages(ChildMessages()), ct);
        await secondFinal.Entered.Task.WaitAsync(ct);
        Assert.False(swapAnswer.Entered.Task.IsCompleted);
        secondFinal.Release();
        await swapAnswer.Entered.Task.WaitAsync(ct);
        Assert.Equal([first.Id, second.Id, firstReturn.Id, secondReturn.Id, final.Id, swap.Id], feed.Selections());
        Assert.Equal(0, clock.GetTimestamp());
        swapAnswer.Release();
        await Task.WhenAll(final.CompletionTask, swap.CompletionTask, newFirst.CompletionTask).WaitAsync(ct);
    }

    [Theory(Timeout = 20_000)]
    [InlineData(false)]
    [InlineData(true)]
    public Task ToolContinuationSwapCutoffDrainsEarlierQueuedWorkAndClearsOnCancellation(bool cancelSwap) =>
        AssertSwapCutoffAsync(cancelSwap, protectedIncumbent: false);

    [Theory(Timeout = 20_000)]
    [InlineData(false)]
    [InlineData(true)]
    public Task ResidencyCutoffDrainsEarlierQueuedWorkAndClearsOnCancellation(bool cancelSwap) =>
        AssertSwapCutoffAsync(cancelSwap, protectedIncumbent: true);

    private static async Task AssertSwapCutoffAsync(bool cancelSwap, bool protectedIncumbent)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        var ct = timeout.Token;
        using var swapLifetime = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var clock = new ReadinessDeadlineTests.ManualClock();
        using var backend = new ContinuationBackend(1, "model");
        using var alternate = new ContinuationBackend(1, "alternate");
        var activeAnswer = backend.Plan(OrdinaryFinish);
        var earlyAnswer = backend.Plan(OrdinaryFinish);
        var lateAnswer = backend.Plan(OrdinaryFinish);
        await using var router = StartContinuationRouter(clock, backend, alternate: alternate);
        var feed = new ContinuationFeed(router);

        var active = await QueueContinuation(router, protectedIncumbent ? "active" : null, ParentMessage, ct);
        await activeAnswer.Entered.Task.WaitAsync(ct);
        var early = await QueueContinuation(router, "early", ParentMessage, ct);
        var swap = await QueueContinuation(router, "swap", ParentMessage, swapLifetime.Token, model: "alternate");
        if (protectedIncumbent) await AssertProvisionalResidencyWaitAsync(router, feed, swap, ct, active);
        else
        {
            await feed.WaitAsync(swap, "lifecycle_group_draining", ct, accepted: "shared");
            Assert.Same(swap, router.LocalGroup("model")!.ReadDrainInterest().Owner);
        }
        var late = await QueueContinuation(router, "late", ParentMessage, ct);
        await feed.WaitAsync(late, "lifecycle_group_reserved", ct);

        if (cancelSwap)
        {
            await swapLifetime.CancelAsync();
            await Assert.ThrowsAsync<RouterRequestException>(() => swap.CompletionTask.WaitAsync(ct));
        }

        activeAnswer.Release();
        await earlyAnswer.Entered.Task.WaitAsync(ct);
        Assert.Equal([active.Id, early.Id], feed.Selections());
        earlyAnswer.Release();
        await lateAnswer.Entered.Task.WaitAsync(ct);
        Assert.Equal(cancelSwap ? [active.Id, early.Id, late.Id] : new[] { active.Id, early.Id, swap.Id, late.Id },
            feed.Selections());
        Assert.Equal(0, clock.GetTimestamp());
        lateAnswer.Release();
        await Task.WhenAll(active.CompletionTask, early.CompletionTask, late.CompletionTask).WaitAsync(ct);
    }

    [Fact(Timeout = 20_000)]
    public async Task TwoResidencyClaimsKeepOnlyTheOpenThreadsAheadOfTheReplacement()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        var ct = timeout.Token;
        var clock = new ReadinessDeadlineTests.ManualClock();
        using var backend = new ContinuationBackend(2, "model");
        using var alternate = new ContinuationBackend(1, "alternate");
        const string toolFinish = """{"choices":[{"index":0,"finish_reason":"tool_calls","message":{"content":null}}]}""";
        Assert.Null(ToolContinuationTranscript.Buffered(Encoding.UTF8.GetBytes(toolFinish), "model"));
        var firstAnswer = backend.Plan(toolFinish);
        var secondAnswer = backend.Plan(toolFinish);
        var firstFinal = backend.Plan(OrdinaryFinish);
        var secondFinal = backend.Plan(OrdinaryFinish);
        var replacementAnswer = alternate.Plan(OrdinaryFinish);
        await using var router = StartContinuationRouter(clock, backend, alternate: alternate);
        var feed = new ContinuationFeed(router);

        var first = await QueueContinuation(router, "first", ParentMessage, ct);
        await firstAnswer.Entered.Task.WaitAsync(ct);
        var second = await QueueContinuation(router, "second", ParentMessage, ct);
        await secondAnswer.Entered.Task.WaitAsync(ct);
        var swap = await QueueContinuation(router, "swap", ParentMessage, ct, model: "alternate");
        await AssertProvisionalResidencyWaitAsync(router, feed, swap, ct, first, second);
        firstAnswer.Release();
        secondAnswer.Release();
        await Task.WhenAll(first.CompletionTask, second.CompletionTask).WaitAsync(ct);

        var firstReturn = await QueueContinuation(router, "first", ParentMessage, ct);
        await firstFinal.Entered.Task.WaitAsync(ct);
        firstFinal.Release();
        await firstReturn.CompletionTask.WaitAsync(ct);
        Assert.Contains(router.Events.Replay(0), row => row.TicketId == firstReturn.Id &&
            row.Kind == "residency.release" && row.Reason == "stop");

        var finishedThread = await QueueContinuation(router, "first", ChildMessages(), ct);
        await feed.WaitAsync(finishedThread, "lifecycle_group_reserved", ct);
        var newThread = await QueueContinuation(router, "new", ChildMessages(), ct);
        await feed.WaitAsync(newThread, "lifecycle_group_reserved", ct);
        var secondReturn = await QueueContinuation(router, "second", ParentMessage, ct);
        await secondFinal.Entered.Task.WaitAsync(ct);
        Assert.Equal([first.Id, second.Id, firstReturn.Id, secondReturn.Id], feed.Selections());
        Assert.Null(router.LocalGroup("model")!.ReadDrainInterest().Owner);
        secondFinal.Release();

        await replacementAnswer.Entered.Task.WaitAsync(ct);
        Assert.Equal([first.Id, second.Id, firstReturn.Id, secondReturn.Id, swap.Id], feed.Selections());
        Assert.Equal(0, clock.GetTimestamp());
        replacementAnswer.Release();
        await Task.WhenAll(secondReturn.CompletionTask, swap.CompletionTask, finishedThread.CompletionTask, newThread.CompletionTask)
            .WaitAsync(ct);
    }

    [Theory(Timeout = 20_000)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ResidencyCutoffSurvivesFinalReleaseAfterTheColdVeto(bool releaseInsideRound)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        var ct = timeout.Token;
        var clock = new ReadinessDeadlineTests.ManualClock();
        using var backend = new ContinuationBackend(2, "model");
        using var alternate = new ContinuationBackend(1, "alternate");
        var firstAnswer = backend.Plan(UnmatchedResidencyToolFinish);
        var secondAnswer = backend.Plan(UnmatchedResidencyToolFinish);
        var firstFinal = backend.Plan(OrdinaryFinish);
        var secondFinal = backend.Plan(OrdinaryFinish);
        var finishedAnswer = backend.Plan(OrdinaryFinish);
        var freshAnswer = backend.Plan(OrdinaryFinish);
        var swapAnswer = alternate.Plan(OrdinaryFinish);
        await using var router = StartContinuationRouter(clock, backend, alternate: alternate, start: false);
        foreach (var engine in router.Engines.Values)
            Assert.True(await engine.ProbeHealthOnceAsync(ct));
        var group = router.LocalGroup("model")!;
        var feed = new ContinuationFeed(router);

        var first = await QueueContinuation(router, "first", ParentMessage, ct);
        Assert.True(router.TryDispatchOnce());
        await firstAnswer.Entered.Task.WaitAsync(ct);
        var second = await QueueContinuation(router, "second", ParentMessage, ct);
        Assert.True(router.TryDispatchOnce());
        await secondAnswer.Entered.Task.WaitAsync(ct);
        var swap = await QueueContinuation(router, "swap", ParentMessage, ct, model: "alternate");
        Assert.False(router.TryDispatchRound());
        await AssertProvisionalResidencyWaitAsync(router, feed, swap, ct, first, second);

        firstAnswer.Release();
        secondAnswer.Release();
        await Task.WhenAll(first.CompletionTask, second.CompletionTask).WaitAsync(ct);
        await WaitForPhysicalIdleAsync();
        var firstReturn = await QueueContinuation(router, "first", ParentMessage, ct);
        Assert.True(router.TryDispatchOnce());
        await firstFinal.Entered.Task.WaitAsync(ct);
        firstFinal.Release();
        await firstReturn.CompletionTask.WaitAsync(ct);
        await WaitForPhysicalIdleAsync();

        var finishedThread = await QueueContinuation(router, "first", ChildMessages(), ct);
        var freshThread = await QueueContinuation(router, "fresh", ChildMessages(), ct);
        Assert.False(router.TryDispatchRound());
        foreach (var peer in new[] { finishedThread, freshThread })
            Assert.Contains(router.Events.Replay(0), row => row.TicketId == peer.Id &&
                row.QueueDispatch is { Reason: "lifecycle_group_reserved", ToolContinuation: "resident_chain_open" });

        var secondReturn = await QueueContinuation(router, "second", ParentMessage, ct);
        Assert.True(router.TryDispatchOnce());
        await secondFinal.Entered.Task.WaitAsync(ct);
        string[] beforeCold = [first.Id, second.Id, firstReturn.Id, secondReturn.Id];
        Assert.Equal(beforeCold, feed.Selections());
        Assert.Null(group.ReadDrainInterest().Owner);

        if (releaseInsideRound)
        {
            // The shallower cold queue is visited before the two post-cutoff peers. Pause
            // outside the router gate after its exact drain check and before scanning either peer.
            var vetoed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var grantReached = 0;
            router.BeforeLocalDrainGrantForTests = ticket =>
            {
                if (ReferenceEquals(ticket, swap)) Interlocked.Increment(ref grantReached);
            };
            router.BeforeDispatchWaitPublicationForTests = ticket =>
            {
                if (!ReferenceEquals(ticket, swap)) return;
                vetoed.TrySetResult();
                resume.Task.WaitAsync(ct).GetAwaiter().GetResult();
            };
            var round = Task.Run(router.TryDispatchRound, ct);
            try
            {
                Assert.Same(vetoed.Task, await Task.WhenAny(vetoed.Task, round).WaitAsync(ct));
                Assert.Equal(1, Volatile.Read(ref grantReached));
                Assert.Equal(TicketState.Executing, secondReturn.State);
                Assert.Null(group.ReadDrainInterest().Owner);
                await ReleaseFinalClaimAsync();
            }
            finally
            {
                router.BeforeDispatchWaitPublicationForTests = null;
                router.BeforeLocalDrainGrantForTests = null;
                resume.TrySetResult();
            }
            _ = await round.WaitAsync(ct);
            Assert.Equal(beforeCold, feed.Selections());
            Assert.Null(group.ReadDrainInterest().Owner);
            Assert.False(finishedAnswer.Entered.Task.IsCompleted);
            Assert.False(freshAnswer.Entered.Task.IsCompleted);
        }
        else await ReleaseFinalClaimAsync();

        Assert.True(router.TryDispatchOnce());
        await swapAnswer.Entered.Task.WaitAsync(ct);
        Assert.Equal(beforeCold.Append(swap.Id).ToArray(), feed.Selections());
        Assert.False(finishedAnswer.Entered.Task.IsCompleted);
        Assert.False(freshAnswer.Entered.Task.IsCompleted);
        Assert.Equal(0L, clock.GetTimestamp());
        swapAnswer.Release();
        await swap.CompletionTask.WaitAsync(ct);

        Task WaitForPhysicalIdleAsync() => ConfigReloadWireTests.WaitUntilAsync(() => group.IsIdle &&
            router.Engines.Values.All(engine => engine.Inflight == 0 && engine.InferenceUses == 0), ct);

        async Task ReleaseFinalClaimAsync()
        {
            secondFinal.Release();
            await secondReturn.CompletionTask.WaitAsync(ct);
            await WaitForPhysicalIdleAsync();
            Assert.Contains(router.Events.Replay(0), row => row.TicketId == secondReturn.Id &&
                row.Kind == "residency.release" && row.Reason == "stop");
            Assert.Equal(TicketState.Queued, swap.State);
            Assert.Null(group.ReadDrainInterest().Owner);
        }
    }

    [Fact(Timeout = 20_000)]
    public async Task ToolContinuationLetsOneThreadYieldWhileAnotherFinishesItsToolChain()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        var ct = timeout.Token;
        var clock = new ReadinessDeadlineTests.ManualClock();
        using var backend = new ContinuationBackend(2, "model");
        using var alternate = new ContinuationBackend(2, "alternate");
        using var independent = new ContinuationBackend(1, "independent");
        var parentAnswer = backend.Plan(BufferedToolFinish);
        var spareAnswer = backend.Plan(BufferedToolFinish);
        await using var router = StartContinuationRouter(clock, backend, alternate: alternate, independent: independent);
        var feed = new ContinuationFeed(router);
        var parent = await QueueContinuation(router, "parent", ParentMessage, ct);
        await parentAnswer.Entered.Task.WaitAsync(ct);
        parentAnswer.Release();
        await parent.CompletionTask.WaitAsync(ct);

        // Ticket settlement precedes physical release, which publishes the tool offer.
        var group = router.LocalGroup("model")!;
        await ConfigReloadWireTests.WaitUntilAsync(() => group.IsIdle && router.Engines["model"].Inflight == 0, ct);
        var spare = await QueueContinuation(router, "spare", ParentMessage, ct);
        await spareAnswer.Entered.Task.WaitAsync(ct);
        var cold = await QueueContinuation(router, "switch", ParentMessage, ct, model: "alternate");
        await feed.WaitAsync(cold, "tool_continuation_grace", ct);
        var other = await QueueContinuation(router, "independent", ParentMessage, ct, model: "independent");
        await other.CompletionTask.WaitAsync(ct);

        clock.AdvanceTo(500);
        await feed.WaitAsync(cold, "lifecycle_group_draining", ct, accepted: "shared");
        var child = await QueueContinuation(router, "parent", ChildMessages(), ct);
        await feed.WaitAsync(child, "lifecycle_group_reserved", ct);
        spareAnswer.Release();
        await spare.CompletionTask.WaitAsync(ct);
        var spareReturn = await QueueContinuation(router, "spare", ChildMessages(), ct);
        await Task.WhenAll(spareReturn.CompletionTask, cold.CompletionTask, child.CompletionTask).WaitAsync(ct);
        Assert.Equal([parent.Id, spare.Id, other.Id, spareReturn.Id, cold.Id, child.Id], feed.Selections());
    }


    [Fact(Timeout = 20_000)]
    public Task ToolContinuationSettingsRevokeAGraceAtLiveReload() =>
        AssertReloadReleasesPreferenceAsync(useResidency: false);

    [Fact(Timeout = 20_000)]
    public Task ResidencySettingsReleaseTheOldClaimAtLiveReload() =>
        AssertReloadReleasesPreferenceAsync(useResidency: true);

    private static async Task AssertReloadReleasesPreferenceAsync(bool useResidency)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        var ct = timeout.Token;
        var clock = new ReadinessDeadlineTests.ManualClock();
        using var backend = new ContinuationBackend(1, "model");
        using var alternate = new ContinuationBackend(1, "alternate");
        var parentAnswer = backend.Plan(useResidency ? UnmatchedResidencyToolFinish : BufferedToolFinish);
        var peerAnswer = alternate.Plan(OrdinaryFinish);
        const string settings = """
            auto_switch = true
            default_model = "model"
            [engine.model]
            kind = "openai-compatible"
            endpoint = "http://127.0.0.1:12750/v1"
            lifecycle = "docker"
            lifecycle_owner = "router"
            lifecycle_group = "shared"
            response_timeout_ms = 0
            tool_continuation_grace_ms = 500
            tool_continuation_service_budget_ms = 15000
            [engine.model.health_probe]
            path = "/props"
            context_path = "n_ctx"
            slots_path = "total_slots"
            interval_ms = 10000
            [engine.model.catalog.model]
            [engine.model.docker]
            image = "fixture"
            router_id = "fixture"
            [engine.alternate]
            kind = "openai-compatible"
            endpoint = "http://127.0.0.1:12751/v1"
            lifecycle = "docker"
            lifecycle_owner = "router"
            lifecycle_group = "shared"
            response_timeout_ms = 0
            [engine.alternate.catalog.alternate]
            [engine.alternate.docker]
            image = "fixture"
            router_id = "fixture"
            """;
        var config = RouterConfigLoader.LoadForReload(settings, "fixture.toml");
        config.Config.HttpHandlerFactory = definition => definition.Name == "model" ? backend : alternate;
        await using var router = new RouterCore(config.Config, null, null, clock, lifecycleFactory: _ => new Provider(), reload: config);
        router.Start();
        var feed = new ContinuationFeed(router);
        var parent = await QueueContinuation(router, "parent", ParentMessage, ct);
        await parentAnswer.Entered.Task.WaitAsync(ct);
        parentAnswer.Release();
        await parent.CompletionTask.WaitAsync(ct);
        await ConfigReloadWireTests.WaitUntilAsync(() => router.LocalGroup("model")!.IsIdle, ct);
        var peer = await QueueContinuation(router, "peer", ParentMessage, ct, model: "alternate");
        await feed.WaitAsync(peer, useResidency ? "resident_chain_open" : "tool_continuation_grace", ct);

        var disable = settings.Replace("grace_ms = 500", "grace_ms = 0", StringComparison.Ordinal);
        var applied = await router.ApplyConfigurationAsync(RouterConfigLoader.LoadForReload(disable, "fixture.toml"), 1, ct);
        Assert.Equal((ConfigReloadStatus.Applied, 2L), applied);
        await peerAnswer.Entered.Task.WaitAsync(ct);
        if (useResidency)
            Assert.Contains(router.Events.Replay(0), row => row.TicketId == parent.Id &&
                row.Kind == "residency.release" && row.Reason == "configuration_changed");
        var child = await QueueContinuation(router, "parent", ChildMessages(), ct);
        peerAnswer.Release();
        await Task.WhenAll(peer.CompletionTask, child.CompletionTask).WaitAsync(ct);
        Assert.Equal([parent.Id, peer.Id, child.Id], feed.Selections());
        Assert.Equal(0, clock.GetTimestamp());
    }


    [Fact(Timeout = 20_000)]
    public async Task ToolContinuationMeasuresIdleTimeOnlyWithDispatchableContention()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        var ct = timeout.Token;
        using var contenderLifetime = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var clock = new ReadinessDeadlineTests.ManualClock();
        using var backend = new ContinuationBackend(1, "model");
        using var alternate = new ContinuationBackend(1, "alternate");
        var firstAnswer = backend.Plan(BufferedToolFinish);
        int rolls = 0;
        await using var router = StartContinuationRouter(clock, backend, alternate: alternate, roll: () =>
        {
            Interlocked.Increment(ref rolls);
            return 0.8;
        });
        var feed = new ContinuationFeed(router);
        long idleTicks = 0;
        router.ToolIdleMeasuredForTests = duration => Interlocked.Add(ref idleTicks, duration.Ticks);

        var first = await QueueContinuation(router, "first", ParentMessage, ct);
        await firstAnswer.Entered.Task.WaitAsync(ct);
        firstAnswer.Release();
        await first.CompletionTask.WaitAsync(ct);
        await ConfigReloadWireTests.WaitUntilAsync(() => router.LocalGroup("model")!.IsIdle, ct);
        Assert.False(clock.HasTimerAt(TimeSpan.FromMilliseconds(500).Ticks));
        clock.AdvanceTo(5_000);
        var child = await QueueContinuation(router, "first", ChildMessages(), ct);
        await child.CompletionTask.WaitAsync(ct);

        var secondAnswer = backend.Plan(BufferedToolFinish);
        var second = await QueueContinuation(router, "second", ParentMessage, ct);
        await secondAnswer.Entered.Task.WaitAsync(ct);
        Assert.Equal(0, Volatile.Read(ref rolls));
        Assert.Equal(0, Interlocked.Read(ref idleTicks));
        secondAnswer.Release();
        await second.CompletionTask.WaitAsync(ct);
        await ConfigReloadWireTests.WaitUntilAsync(() => router.LocalGroup("model")!.IsIdle, ct);
        var contender = await QueueContinuation(router, "contender", ParentMessage, contenderLifetime.Token, model: "alternate");
        await feed.WaitAsync(contender, "tool_continuation_grace", ct);
        clock.AdvanceTo(5_200);
        await contenderLifetime.CancelAsync();
        await Assert.ThrowsAsync<RouterRequestException>(() => contender.CompletionTask.WaitAsync(ct));
        await ConfigReloadWireTests.WaitUntilAsync(() => !clock.HasTimerAt(TimeSpan.FromMilliseconds(5_500).Ticks), ct);
        Assert.Equal(TimeSpan.FromMilliseconds(200).Ticks, Interlocked.Read(ref idleTicks));
        clock.AdvanceTo(6_000);
        Assert.Equal(0, Volatile.Read(ref rolls));

        var replacement = await QueueContinuation(router, "replacement", ParentMessage, ct, model: "alternate");
        await replacement.CompletionTask.WaitAsync(ct);
        Assert.Equal(1, Volatile.Read(ref rolls));
        Assert.Equal(TimeSpan.FromMilliseconds(200).Ticks, Interlocked.Read(ref idleTicks));
    }

    [Fact]
    public async Task ToolContinuationCohortKeepsTemporaryIncapacityAndExcludesPermanentProfileMismatch()
    {
        var clock = new ReadinessDeadlineTests.ManualClock();
        using var backend = new ContinuationBackend(1, "model");
        await using var router = StartContinuationRouter(clock, backend);
        var group = router.LocalGroup("model")!;
        var generation = router.CurrentGeneration;
        var pendingThread = new RouterThread("contender", ThreadPriority.Normal(), 1, null);
        pendingThread.IncrementInflight();
        Assert.Equal(pendingThread.MaxInflight, pendingThread.Inflight);
        var ticket = new RouterTicket("candidate", "contender", "model", clock.GetUtcNow());

        QueuedRequest Candidate(string? profile) => new()
        {
            Ticket = ticket, Thread = pendingThread, EnqueuedSeq = 1, PromptChars = 1,
            PriorityNode = new PrioritizedRequest(ticket, pendingThread.Priority, 1),
            Request = new InferenceRequest { Model = "model", Body = RequestBytes(ParentMessage), Options = new() { Profile = profile } },
        };

        Assert.True(router.HasContinuationDomainRoute(Candidate(profile: null), group, generation));
        Assert.False(router.HasContinuationDomainRoute(Candidate(profile: "unconfigured"), group, generation));
    }

    [Fact(Timeout = 20_000)]
    public async Task ToolContinuationLeavesAnOptInStreamOnOrdinaryAdmissionWhenWriterAcknowledgesAfterRelease()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        var ct = timeout.Token;
        var clock = new ReadinessDeadlineTests.ManualClock();
        using var backend = new ContinuationBackend(1, "model");
        var parentAnswer = backend.Plan(s_streamedToolFinish, stream: true);
        var peerAnswer = backend.Plan(OrdinaryFinish);
        await using var router = StartContinuationRouter(clock, backend, bufferLimit: 64 * 1024);
        var feed = new ContinuationFeed(router);
        var parent = await QueueContinuation(router, "parent", ParentMessage, ct, stream: true);
        await parentAnswer.Entered.Task.WaitAsync(ct);
        var peer = await QueueContinuation(router, "peer", ParentMessage, ct);
        var child = await QueueContinuation(router, "parent", ChildMessages(), ct);
        var delivery = Assert.IsType<HttpStreamDelivery>(parent.HttpDelivery);
        var released = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        router.AfterDispatchParkForTests = _ =>
        {
            if (delivery.Sealed.IsCompleted && router.LocalGroup("model")!.IsIdle) released.TrySetResult();
        };
        parentAnswer.Release();
        await delivery.Sealed.WaitAsync(ct);
        await released.Task.WaitAsync(ct);
        Assert.False(parent.CompletionTask.IsCompleted);
        while (parent.StreamChannel!.Reader.TryRead(out var chunk)) delivery.Release(chunk.Length);
        delivery.AcknowledgeFlush(parent.ExecCts, ct);

        await peerAnswer.Entered.Task.WaitAsync(ct);
        peerAnswer.Release();
        await Task.WhenAll(parent.CompletionTask, peer.CompletionTask, child.CompletionTask).WaitAsync(ct);
        Assert.Equal([parent.Id, peer.Id, child.Id], feed.Selections());
    }

    [Theory]
    [InlineData(256, false, true)]
    [InlineData(257, false, false)]
    [InlineData(4, true, false)]
    public void ToolContinuationMatchesDecodedBoundsAndRejectsUnknownToolFields(int length, bool duplicateUnknown, bool qualifies)
    {
        var name = new string('a', length);
        var escaped = string.Concat(Enumerable.Repeat(@"\u0061", length));
        var unknown = duplicateUnknown ? "\"extension\":\"left\",\"extension\":\"right\"," : "";
        var tool = $$$"""{"index":0,{{{unknown}}}"id":"call_0","type":"function","function":{"name":"{{{escaped}}}","arguments":"{}"}}""";
        var observer = new SemanticStreamObserver(new ReadinessDeadlineTests.ManualClock(), "model", 1, observeToolContinuation: true);
        observer.ObserveData(Encoding.UTF8.GetBytes("{\"choices\":[{\"index\":0,\"delta\":{\"tool_calls\":[" + tool + "]},\"finish_reason\":\"tool_calls\"}]}"));
        observer.ObserveData("[DONE]"u8);
        observer.End(StreamInputEnd.Eof);

        var buffered = BufferedToolFinish.Replace("\"lookup\"", "\"" + name + "\"", StringComparison.Ordinal)
            .Replace("\"id\":\"call_0\"", unknown + "\"id\":\"call_0\"", StringComparison.Ordinal)
            .Replace("{\\\"b\\\":2,\\\"a\\\":1}", "{}", StringComparison.Ordinal);
        var bufferedProof = ToolContinuationTranscript.Buffered(Encoding.UTF8.GetBytes(buffered), "model");
        Assert.Equal(qualifies, bufferedProof.HasValue);
        Assert.Equal(bufferedProof, observer.GetToolContinuationOutput());
    }

    [Fact]
    public void ToolContinuationStreamMatchesDecodedTextAndCallFragments()
    {
        var observer = new SemanticStreamObserver(new ReadinessDeadlineTests.ManualClock(), "model", 1, observeToolContinuation: true);
        observer.ObserveData("""{"choices":[{"index":0,"delta":{"content":"caf"}}]}"""u8);
        observer.ObserveData("""{"choices":[{"index":0,"delta":{"content":"\u00e9 "}}]}"""u8);
        observer.ObserveData("""{"choices":[{"index":0,"delta":{"content":"☕"}}]}"""u8);
        foreach (var frame in s_streamedToolFinish.Split('\n'))
            if (frame.StartsWith("data: ", StringComparison.Ordinal))
                observer.ObserveData(Encoding.UTF8.GetBytes(frame[6..]));
        observer.End(StreamInputEnd.Eof);

        var buffered = BufferedToolFinish.Replace("\"content\":null", "\"content\":\"café ☕\"", StringComparison.Ordinal);
        Assert.NotNull(observer.GetToolContinuationOutput());
        Assert.Equal(ToolContinuationTranscript.Buffered(Encoding.UTF8.GetBytes(buffered), "model"), observer.GetToolContinuationOutput());
    }

    [Theory]
    [InlineData("100.000", "1e+0002", true)]
    [InlineData("-1.25000", "-125e-2", true)]
    [InlineData("0.0001", "100e-6", true)]
    [InlineData("0e-10000000000000", "0.00", true)]
    [InlineData("-0.00e+300", "-0", true)]
    [InlineData("0e20", "-0", false)]
    [InlineData("1e+0", "1.0000000000000000000000000000000000000000001", false)]
    [InlineData("9007199254740993e-1", "9007199254740992e-1", false)]
    [InlineData("1", "\"1\"", false)]
    public void ToolContinuationFingerprintPreservesExactDecimalValues(string first, string second, bool equal)
    {
        Assert.Equal(equal, NumberFingerprint(first) == NumberFingerprint(second));
    }

    [Fact]
    public void ToolContinuationFingerprintCarriesAndBorrowsAcrossLongExponents()
    {
        var nines = new string('9', 16_384);
        var next = "1" + new string('0', nines.Length);
        Assert.Equal(NumberFingerprint("10e" + nines), NumberFingerprint("1e" + next));
        Assert.Equal(NumberFingerprint("0.1e" + next), NumberFingerprint("1e" + nines));
        Assert.Equal(NumberFingerprint("0.1e-" + nines), NumberFingerprint("1e-" + next));
        Assert.Equal(NumberFingerprint("10e-" + next), NumberFingerprint("1e-" + nines));
        Assert.NotEqual(NumberFingerprint("1e" + next), NumberFingerprint("1e" + nines));
    }

    private static ToolContinuationTranscript.Output NumberFingerprint(string literal) =>
        Assert.IsType<ToolContinuationTranscript.Output>(
            ToolContinuationTranscript.Fingerprint("", [new("call_0", "lookup", $$"""{"nested":[{"value":{{literal}}}]}""")]));

    [Fact]
    public void ToolContinuationTranscriptSupportsLargeRequestsAndCompleteParallelResults()
    {
        var hugePrefix = $$"""{"role":"user","content":"{{new string('x', 1_200_000)}}"}""";
        var second = """{"id":"call_1","type":"function","function":{"name":"lookup","arguments":"{}"}}""";
        var assistant = AssistantMessage.Replace("]}", "," + second + "]}", StringComparison.Ordinal);
        const string secondResult = """{"role":"tool","tool_call_id":"call_1","content":"command failed"}""";
        var child = RequestBytes(hugePrefix + "," + assistant + "," + secondResult + "," + ToolResult);
        Assert.True(child.Length > 1_000_000);
        var matched = Assert.IsType<ToolContinuationTranscript.Candidate>(ToolContinuationTranscript.Continuation(child));
        Assert.Equal(ToolContinuationTranscript.ParentPrefix(RequestBytes(hugePrefix)), matched.Prefix);
        Assert.Null(ToolContinuationTranscript.Continuation(RequestBytes(hugePrefix + "," + assistant + "," + ToolResult)));
        Assert.Null(ToolContinuationTranscript.Continuation(RequestBytes(hugePrefix + "," + assistant + "," + ToolResult + "," + ToolResult)));
        Assert.Null(ToolContinuationTranscript.Continuation(RequestBytes(hugePrefix + "," + assistant + "," + secondResult + "," + ToolResult + "," + ParentMessage)));
    }

    [Theory]
    [InlineData("complete", true)]
    [InlineData("ordinary", false)]
    [InlineData("malformed", false)]
    [InlineData("torn", false)]
    [InlineData("cancelled", false)]
    [InlineData("error", false)]
    [InlineData("many", false)]
    public void ToolContinuationStreamRequiresItsOwnValidTerminalProof(string scenario, bool qualifies)
    {
        var clock = new ReadinessDeadlineTests.ManualClock();
        var observer = new SemanticStreamObserver(clock, "model", scenario == "many" ? 3UL : 1UL, observeToolContinuation: true);
        var stream = scenario == "ordinary" ? s_streamedToolFinish.Replace("\"finish_reason\":\"tool_calls\"", "\"finish_reason\":\"stop\"", StringComparison.Ordinal) : s_streamedToolFinish;
        foreach (var frame in stream.Split('\n'))
            if (frame.StartsWith("data: ", StringComparison.Ordinal))
                observer.ObserveData(Encoding.UTF8.GetBytes(frame[6..]));
        if (scenario == "malformed") observer.ObserveData("{"u8);
        if (scenario == "error") observer.ObserveData("""{"error":{"message":"failure"}}"""u8);
        observer.End(scenario switch { "torn" => StreamInputEnd.Torn, "cancelled" => StreamInputEnd.UpstreamCancelledRead, _ => StreamInputEnd.Eof });
        Assert.Equal(qualifies, observer.GetToolContinuationOutput().HasValue);
        if (qualifies)
            Assert.Equal(ToolContinuationTranscript.Buffered(Encoding.UTF8.GetBytes(BufferedToolFinish), "model"), observer.GetToolContinuationOutput());
    }

    [Theory]
    [InlineData("root", false, true)]
    [InlineData("root", true, true)]
    [InlineData("choice", false, true)]
    [InlineData("choice", true, true)]
    [InlineData("message", false, true)]
    [InlineData("message", true, true)]
    [InlineData("root", false, false)]
    [InlineData("choice", false, false)]
    [InlineData("message", false, false)]
    [InlineData("root", true, false)]
    [InlineData("choice", true, false)]
    [InlineData("message", true, false)]
    public void ToolContinuationRejectsDuplicateExtensionNamesWithoutChangingOrdinaryStreamObservation(
        string location, bool escaped, bool duplicate)
    {
        const string firstProperty = "\"extension\":1,";
        var secondProperty = escaped ? """
            "extensi\u006fn":2,
            """ : "\"extension\":2,";
        var properties = duplicate ? firstProperty + secondProperty : escaped ? secondProperty : firstProperty;

        var clock = new ReadinessDeadlineTests.ManualClock();
        var ordinary = new SemanticStreamObserver(clock, "model", 1);
        var observing = new SemanticStreamObserver(clock, "model", 1, observeToolContinuation: true);
        bool initial = true;
        foreach (var frame in s_streamedToolFinish.Split('\n'))
        {
            if (!frame.StartsWith("data: ", StringComparison.Ordinal)) continue;
            var payload = initial ? InsertExtension(frame[6..], stream: true) : frame[6..];
            initial = false;
            var bytes = Encoding.UTF8.GetBytes(payload);
            ordinary.ObserveData(bytes);
            observing.ObserveData(bytes);
        }
        ordinary.End(StreamInputEnd.Eof);
        observing.End(StreamInputEnd.Eof);
        Assert.Equal(ordinary.Snapshot(), observing.Snapshot());

        var response = InsertExtension(BufferedToolFinish, stream: false);
        var buffered = ToolContinuationTranscript.Buffered(Encoding.UTF8.GetBytes(response), "model");
        Assert.Equal(!duplicate, buffered.HasValue);
        Assert.Equal(buffered, observing.GetToolContinuationOutput());

        string InsertExtension(string json, bool stream) => location switch
        {
            "root" => "{" + properties + json[1..],
            "choice" => json.Replace("\"choices\":[{", "\"choices\":[{" + properties, StringComparison.Ordinal),
            _ when stream => json.Replace("\"delta\":{", "\"delta\":{" + properties, StringComparison.Ordinal),
            _ => json.Replace("\"message\":{", "\"message\":{" + properties, StringComparison.Ordinal),
        };
    }

    private static ToolContinuationTranscript.Output? ReadStreamToolProof(string response)
    {
        var clock = new ReadinessDeadlineTests.ManualClock();
        var observer = new SemanticStreamObserver(clock, "model", 1, observeToolContinuation: true);
        foreach (var frame in response.Split('\n'))
            if (frame.StartsWith("data: ", StringComparison.Ordinal))
                observer.ObserveData(Encoding.UTF8.GetBytes(frame[6..]));
        observer.End(StreamInputEnd.Eof);
        return observer.GetToolContinuationOutput();
    }

    private static string ChildMessages(string original = ParentMessage) => original + "," + AssistantMessage + "," + ToolResult;

    private static byte[] RequestBytes(string messages, string model = "model") =>
        Encoding.UTF8.GetBytes($$"""{"model":"{{model}}","messages":[{{messages}}]}""");

    private static ValueTask<RouterTicket> QueueContinuation(RouterCore router, string? thread, string messages, CancellationToken ct,
        bool stream = false, string model = "model") =>
        router.EnqueueHttpAsync(thread, new InferenceRequest { Model = model, Body = RequestBytes(messages, model), Stream = stream, Options = new() }, ct);

    private static RouterCore StartContinuationRouter(ReadinessDeadlineTests.ManualClock clock, ContinuationBackend backend, int grace = 500,
        ContinuationBackend? alternate = null, ContinuationBackend? independent = null, int bufferLimit = 0, Func<double>? roll = null,
        bool start = true)
    {
        var definitions = new Dictionary<string, EngineDefinition>(StringComparer.Ordinal);
        var handlers = new Dictionary<string, ContinuationBackend>(StringComparer.Ordinal);
        Add("model", backend, "shared");
        if (alternate is not null) Add("alternate", alternate, "shared");
        if (independent is not null) Add("independent", independent, "other");
        var router = new RouterCore(new RouterConfig
        {
            Engines = definitions,
            AutoSwitch = true,
            StreamBufferLimitBytes = bufferLimit,
            Scheduler = new() { MaxInflightPerEngine = 2 },
            HttpHandlerFactory = definition => handlers[definition.Name],
        }, null, null, clock, lifecycleFactory: _ => new Provider())
        {
            ToolRollForTests = roll ?? (static () => 0.8),
        };
        if (start) router.Start();
        return router;

        void Add(string model, ContinuationBackend handler, string group)
        {
            definitions.Add(model, new EngineDefinition
            {
                Name = model, Endpoint = new Uri($"http://localhost:{12_750 + definitions.Count}/v1"),
                Lifecycle = EngineLifecycleKind.Docker, LifecycleOwner = EngineLifecycleOwner.Router, LifecycleGroup = group,
                Docker = new DockerLifecycleConfig { Image = "fixture", RouterId = "fixture" },
                Health = new HealthProbeDefinition { Path = "/props", IntervalMs = 10_000 },
                Catalog = new Dictionary<string, EngineModelDefinition> { [model] = new() { Name = model } },
                ResponseTimeoutMs = 0, ToolContinuationGraceMs = grace,
            });
            handlers.Add(model, handler);
        }
    }

    private sealed class ContinuationFeed
    {
        private readonly ConcurrentQueue<string> _selected = new();
        private readonly Channel<RouterEvent> _waiting = Channel.CreateUnbounded<RouterEvent>();

        internal ContinuationFeed(RouterCore router)
        {
            router.Events.Subscribe(value =>
            {
                if (value is { Kind: "request.selected", TicketId: { } id }) _selected.Enqueue(id);
                if (value.Kind == "request.waiting") _waiting.Writer.TryWrite(value);
            });
        }

        internal string[] Selections() => _selected.ToArray();

        internal async Task WaitAsync(RouterTicket ticket, string reason, CancellationToken ct, string? accepted = null)
        {
            while (true)
            {
                var value = await _waiting.Reader.ReadAsync(ct);
                if (value.TicketId == ticket.Id && value.QueueDispatch is { } dispatch &&
                    dispatch.Reason == reason && (accepted is null || dispatch.AcceptedDrainScope == accepted)) return;
            }
        }
    }

    private sealed class ContinuationBackend : FakeEngineHandler
    {
        private readonly ConcurrentQueue<Answer> _answers = new();

        internal ContinuationBackend(int slots, string model)
        {
            NCtx = 4_096;
            TotalSlots = slots;
            LoadedModels = [model];
        }

        internal Answer Plan(string body, bool stream = false)
        {
            var answer = new Answer(body, stream);
            _answers.Enqueue(answer);
            return answer;
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (request.Method != HttpMethod.Post) return await base.SendAsync(request, ct);
            if (_answers.TryDequeue(out var answer)) return await answer.ReplyAsync(ct);
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(OrdinaryFinish) };
        }

        internal sealed class Answer(string body, bool stream)
        {
            internal TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
            private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);

            internal void Release() => _release.TrySetResult();

            internal async Task<HttpResponseMessage> ReplyAsync(CancellationToken ct)
            {
                Entered.TrySetResult();
                await _release.Task.WaitAsync(ct);
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(body, Encoding.UTF8, stream ? "text/event-stream" : "application/json"),
                };
            }
        }
    }
}
