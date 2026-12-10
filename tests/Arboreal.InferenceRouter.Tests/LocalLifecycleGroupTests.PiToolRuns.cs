using System.Diagnostics.Metrics;
using System.Net;
using System.Text;
using Arboreal.InferenceRouter.Server;

namespace Arboreal.InferenceRouter.Tests;

public sealed partial class LocalLifecycleGroupTests
{
    [Theory(Timeout = 20_000)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    public async Task PiToolRunDistinguishesASameModelPeerFromAResidentProfileChange(bool usePeer, bool overdue)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        var ct = timeout.Token;
        var clock = new ReadinessDeadlineTests.ManualClock();
        using var primary = new ContinuationBackend(1, "model");
        using var secondary = new ContinuationBackend(1, "model");
        var parentAnswer = primary.Plan(BufferedToolFinish);
        var returnAnswer = usePeer ? primary.Plan(OrdinaryFinish) : null;
        var replacementAnswer = (usePeer ? secondary : primary).Plan(OrdinaryFinish);
        var config = RouterConfigLoader.Load("""
            auto_switch = true
            default_model = "model"
            [scheduler]
            fairness_wait_ms = 100
            [engine.primary]
            kind = "openai-compatible"
            endpoint = "http://127.0.0.1:12750/v1"
            lifecycle = "docker"
            lifecycle_owner = "router"
            lifecycle_group = "shared"
            response_timeout_ms = 0
            tool_continuation_grace_ms = 500
            [engine.primary.health_probe]
            path = "/props"
            interval_ms = 10000
            [engine.primary.catalog.model]
            aliases = ["shared-model"]
            default_profile = "primary-small"
            serving = [{ name = "primary-small", max_context = 4096, max_slots = 1 },
                       { name = "primary-wide", max_context = 8192, max_slots = 1 }]
            [engine.primary.docker]
            image = "fixture-primary"
            router_id = "fixture"
            [engine.secondary]
            kind = "openai-compatible"
            endpoint = "http://127.0.0.1:12751/v1"
            lifecycle = "docker"
            lifecycle_owner = "router"
            lifecycle_group = "shared"
            response_timeout_ms = 0
            [engine.secondary.health_probe]
            path = "/props"
            interval_ms = 10000
            [engine.secondary.catalog.model]
            aliases = ["shared-model"]
            default_profile = "secondary-small"
            serving = [{ name = "secondary-small", max_context = 4096, max_slots = 1 }]
            [engine.secondary.docker]
            image = "fixture-secondary"
            router_id = "fixture"
            """, "fixture.toml");
        var launches = new System.Collections.Concurrent.ConcurrentQueue<string>();
        var rolled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var rolls = 0;
        config.HttpHandlerFactory = definition => definition.Name == "primary" ? primary : secondary;
        await using var router = new RouterCore(config, null, null, clock, lifecycleFactory: definition => new Provider
        {
            OnLaunch = target =>
            {
                var backend = definition.Name == "primary" ? primary : secondary;
                backend.NCtx = target.Profile!.MaxContext;
                launches.Enqueue(target.Profile.Name);
            },
        })
        {
            ToolRollForTests = () =>
            {
                Interlocked.Increment(ref rolls);
                rolled.TrySetResult();
                return 0;
            },
        };
        router.Start();
        var feed = new ContinuationFeed(router);
        var group = router.LocalGroup("primary")!;
        Assert.Same(group, router.LocalGroup("secondary"));
        var run = Assert.IsType<Guid>(router.OpenPiToolRun("parent"));
        var parent = await Enqueue("parent", "primary-small", run);
        await parentAnswer.Entered.Task.WaitAsync(ct);
        parentAnswer.Release();
        await parent.CompletionTask.WaitAsync(ct);
        await ConfigReloadWireTests.WaitUntilAsync(() => group.IsIdle && !router.Engines["primary"].HasNamedUse, ct);
        Assert.Equal("model", parent.Model);
        Assert.Equal("primary-small", Assert.Single(launches));
        Assert.DoesNotContain(router.Events.Replay(0), row => row.TicketId == parent.Id && row.Kind == "residency.claim");

        var replacement = await Enqueue("replacement", usePeer ? "secondary-small" : "primary-wide");
        Assert.Equal(parent.Model, replacement.Model);
        if (returnAnswer is not null)
        {
            var wait = feed.WaitAsync(replacement, "tool_continuation_grace", ct);
            Assert.Same(wait, await Task.WhenAny(wait, replacementAnswer.Entered.Task).WaitAsync(ct));
            await wait;
            if (overdue)
            {
                clock.AdvanceTo(500);
                await rolled.Task.WaitAsync(ct);
            }
            Assert.Null(group.ReadDrainInterest().Owner);
            Assert.Equal("primary-small", Assert.Single(launches));
            var child = await Enqueue("parent", "primary-small", run);
            await returnAnswer.Entered.Task.WaitAsync(ct);
            Assert.Equal([parent.Id, child.Id], feed.Selections());
            Assert.False(replacementAnswer.Entered.Task.IsCompleted);
            returnAnswer.Release();
            await child.CompletionTask.WaitAsync(ct);
            await replacementAnswer.Entered.Task.WaitAsync(ct);
            Assert.Equal([parent.Id, child.Id, replacement.Id], feed.Selections());
            Assert.Equal("secondary", replacement.Engine);
        }
        else
        {
            await replacementAnswer.Entered.Task.WaitAsync(ct);
            Assert.Equal([parent.Id, replacement.Id], feed.Selections());
            Assert.Equal("primary", replacement.Engine);
        }
        Assert.Equal(["primary-small", usePeer ? "secondary-small" : "primary-wide"], launches.ToArray());
        Assert.Equal(TimeSpan.FromMilliseconds(overdue ? 500 : 0).Ticks, clock.GetTimestamp());
        Assert.Equal(overdue ? 1 : 0, Volatile.Read(ref rolls));
        replacementAnswer.Release();
        await replacement.CompletionTask.WaitAsync(ct);

        ValueTask<RouterTicket> Enqueue(string thread, string profile, Guid? capability = null) => router.EnqueueHttpAsync(thread,
            new InferenceRequest { Model = "shared-model", Body = RequestBytes(ParentMessage, "shared-model"),
                Options = new() { Profile = profile } }, ct, capability);
    }

    [Theory(Timeout = 20_000)]
    [InlineData("tool_calls", true)]
    [InlineData("stop", false)]
    [InlineData("multiple", false)]
    public async Task PiToolRunKeepsABufferedFinishAboveTheTextFingerprintLimit(string finish, bool qualifies)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        var ct = timeout.Token;
        var clock = new ReadinessDeadlineTests.ManualClock();
        using var backend = new ContinuationBackend(1, "model");
        using var alternate = new ContinuationBackend(1, "alternate");
        var large = BufferedToolFinish.Replace("\"content\":null", $"\"content\":\"{new string('x', 65 * 1024)}\"", StringComparison.Ordinal);
        var response = finish switch
        {
            "stop" => large.Replace("\"finish_reason\":\"tool_calls\"", "\"finish_reason\":\"stop\"", StringComparison.Ordinal),
            "multiple" => large[..^2] + """,{"index":1,"finish_reason":"stop","message":{"role":"assistant","content":"other"}}]}""",
            _ => large,
        };
        Assert.Null(ToolContinuationTranscript.Buffered(Encoding.UTF8.GetBytes(response), "model"));
        var parentAnswer = backend.Plan(response);
        var returnAnswer = backend.Plan(OrdinaryFinish);
        var replacementAnswer = alternate.Plan(OrdinaryFinish);
        await using var router = StartContinuationRouter(clock, backend, alternate: alternate);
        var feed = new ContinuationFeed(router);
        var group = router.LocalGroup("model")!;
        var run = Assert.IsType<Guid>(router.OpenPiToolRun("parent"));
        var parent = await QueuePiToolRun(router, "parent", ParentMessage, run, "model", ct);
        await parentAnswer.Entered.Task.WaitAsync(ct);
        parentAnswer.Release();
        await parent.CompletionTask.WaitAsync(ct);
        await ConfigReloadWireTests.WaitUntilAsync(() => group.IsIdle, ct);
        Assert.DoesNotContain(router.Events.Replay(0), row => row.TicketId == parent.Id && row.Kind == "residency.claim");

        var replacement = await QueueContinuation(router, "replacement", ParentMessage, ct, model: "alternate");
        if (qualifies)
        {
            var wait = feed.WaitAsync(replacement, "tool_continuation_grace", ct, accepted: "shared");
            Assert.Same(wait, await Task.WhenAny(wait, replacementAnswer.Entered.Task).WaitAsync(ct));
            await wait;
            Assert.Same(replacement, group.ReadDrainInterest().Owner);
        }
        else await replacementAnswer.Entered.Task.WaitAsync(ct);

        var child = await QueuePiToolRun(router, "parent", ParentMessage, run, "model", ct);
        if (qualifies)
        {
            await returnAnswer.Entered.Task.WaitAsync(ct);
            Assert.Equal([parent.Id, child.Id], feed.Selections());
            Assert.False(replacementAnswer.Entered.Task.IsCompleted);
            returnAnswer.Release();
            await replacementAnswer.Entered.Task.WaitAsync(ct);
            replacementAnswer.Release();
        }
        else
        {
            Assert.Equal([parent.Id, replacement.Id], feed.Selections());
            replacementAnswer.Release();
            await returnAnswer.Entered.Task.WaitAsync(ct);
            returnAnswer.Release();
        }
        await Task.WhenAll(replacement.CompletionTask, child.CompletionTask).WaitAsync(ct);
        Assert.Equal(qualifies ? [parent.Id, child.Id, replacement.Id] : new[] { parent.Id, replacement.Id, child.Id }, feed.Selections());
        Assert.Equal(0L, clock.GetTimestamp());
    }

    [Theory(Timeout = 20_000)]
    [InlineData(0, "UserCancelled")]
    [InlineData(1, "Superseded")]
    [InlineData(2, "UserCancelled")]
    [InlineData(2, "Settled")]
    public async Task PiToolRunEndReleasesOnlyThePreferenceAtEveryStage(int stage, string ending)
    {
        var reason = Enum.Parse<RouterCore.PiToolRunEndReason>(ending);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        var ct = timeout.Token;
        var clock = new ReadinessDeadlineTests.ManualClock();
        using var backend = new ContinuationBackend(1, "model");
        using var alternate = new ContinuationBackend(1, "alternate");
        var parentAnswer = backend.Plan(BufferedToolFinish);
        var peerAnswer = alternate.Plan(OrdinaryFinish);
        int rolls = 0;
        await using var router = StartContinuationRouter(clock, backend, alternate: alternate, roll: () => Interlocked.Increment(ref rolls));
        var feed = new ContinuationFeed(router);
        var run = Assert.IsType<Guid>(router.OpenPiToolRun("parent"));
        if (stage == 0) router.EndPiToolRun("parent", run, reason);

        var parent = await QueuePiToolRun(router, "parent", ParentMessage, run, "model", ct);
        await parentAnswer.Entered.Task.WaitAsync(ct);
        if (stage == 1) router.EndPiToolRun("parent", run, reason);
        Assert.Equal(TicketState.Executing, parent.State);
        Assert.False(peerAnswer.Entered.Task.IsCompleted);

        parentAnswer.Release();
        await parent.CompletionTask.WaitAsync(ct);
        await ConfigReloadWireTests.WaitUntilAsync(() => router.LocalGroup("model")!.IsIdle, ct);
        var peer = await QueueContinuation(router, "peer", ParentMessage, ct, model: "alternate");
        if (stage == 2)
        {
            await feed.WaitAsync(peer, "tool_continuation_grace", ct);
            router.EndPiToolRun("unrelated", run, reason);
            router.EndPiToolRun("parent", Guid.NewGuid(), reason);
            Assert.False(peerAnswer.Entered.Task.IsCompleted);
            router.EndPiToolRun("parent", run, reason);
        }

        await peerAnswer.Entered.Task.WaitAsync(ct);
        Assert.Equal(TicketState.Completed, parent.State);
        Assert.Equal([parent.Id, peer.Id], feed.Selections());
        Assert.Equal(0, clock.GetTimestamp());
        Assert.Equal(0, Volatile.Read(ref rolls));
        peerAnswer.Release();
        await peer.CompletionTask.WaitAsync(ct);
    }

    [Theory(Timeout = 20_000)]
    [InlineData("exact", true)]
    [InlineData("projected", true)]
    [InlineData("rewritten-tool-tail", true)]
    [InlineData("missing-run", false)]
    [InlineData("unrecognized-run", false)]
    [InlineData("different-run", false)]
    [InlineData("legacy", false)]
    public async Task PiToolRunKeepsItsDrainAcrossTranscriptProjection(string mode, bool matches)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        var ct = timeout.Token;
        var clock = new ReadinessDeadlineTests.ManualClock();
        using var backend = new ContinuationBackend(1, "model");
        using var alternate = new ContinuationBackend(1, "alternate");
        var parentAnswer = backend.Plan(BufferedToolFinish);
        var childAnswer = backend.Plan(OrdinaryFinish);
        await using var router = StartContinuationRouter(clock, backend, alternate: alternate);
        var feed = new ContinuationFeed(router);
        var older = Assert.IsType<Guid>(router.OpenPiToolRun("parent"));
        router.EndPiToolRun("parent", older, RouterCore.PiToolRunEndReason.Superseded);
        var current = Assert.IsType<Guid>(router.OpenPiToolRun("parent"));

        var parentRun = mode == "legacy" ? (Guid?)null : current;
        var parent = await QueuePiToolRun(router, "parent", ParentMessage, parentRun, "model", ct);
        await parentAnswer.Entered.Task.WaitAsync(ct);
        parentAnswer.Release();
        await parent.CompletionTask.WaitAsync(ct);
        await ConfigReloadWireTests.WaitUntilAsync(() => router.LocalGroup("model")!.IsIdle, ct);
        var peer = await QueueContinuation(router, "peer", ParentMessage, ct, model: "alternate");
        await feed.WaitAsync(peer, "tool_continuation_grace", ct);
        router.EndPiToolRun("parent", older, RouterCore.PiToolRunEndReason.UserCancelled);

        var messages = mode == "exact" ? ChildMessages() : ChildMessages(ParentMessage.Replace("call a tool", "projected"))
            .Replace("\"content\":null", "\"content\":\"restored prose\"");
        if (mode == "rewritten-tool-tail") messages = ParentMessage;
        var childRun = mode switch
        {
            "different-run" => router.OpenPiToolRun("parent"),
            "missing-run" => null,
            "unrecognized-run" => Guid.NewGuid(),
            _ => parentRun,
        };
        var waits = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        router.Events.Subscribe(value =>
        {
            if (value is { ThreadId: "parent", Kind: "request.waiting", QueueDispatch.Reason: "lifecycle_group_reserved" })
                waits.TrySetResult(value.QueueDispatch.ToolContinuation);
        });
        var child = await QueuePiToolRun(router, "parent", messages, childRun, "model", ct);
        if (!matches)
        {
            var cause = await waits.Task.WaitAsync(ct);
            Assert.Equal(mode == "legacy" ? "transcript_mismatch" : mode.Replace('-', '_'), cause);
            clock.AdvanceTo(500);
        }
        await childAnswer.Entered.Task.WaitAsync(ct);
        var expected = matches ? new[] { parent.Id, child.Id, peer.Id } : [parent.Id, peer.Id, child.Id];
        childAnswer.Release();
        await Task.WhenAll(child.CompletionTask, peer.CompletionTask).WaitAsync(ct);
        Assert.Equal(expected, feed.Selections());
    }

    [Theory(Timeout = 20_000)]
    [InlineData("same-run", true)]
    [InlineData("different-run", false)]
    [InlineData("final", false)]
    public async Task PiToolRunCanDrainAfterAnExplicitStreamFinishWithoutFullEvidence(string mode, bool matches)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        var ct = timeout.Token;
        var clock = new ReadinessDeadlineTests.ManualClock();
        using var backend = new ContinuationBackend(1, "model");
        using var alternate = new ContinuationBackend(1, "alternate");
        // The same call ID repeated in a later delta invalidates the strict accumulator.
        var stream = s_streamedToolFinish.Replace("\"id\":null", "\"id\":\"call_0\"", StringComparison.Ordinal);
        if (mode == "final") stream = stream.Replace("\"finish_reason\":\"tool_calls\"", "\"finish_reason\":\"stop\"", StringComparison.Ordinal);
        Assert.Null(ReadStreamToolProof(stream));
        var parentAnswer = backend.Plan(stream, stream: true);
        var childAnswer = backend.Plan(OrdinaryFinish);
        await using var router = StartContinuationRouter(clock, backend, alternate: alternate);
        var feed = new ContinuationFeed(router);
        var run = router.OpenPiToolRun("parent");
        var parent = await QueuePiToolRun(router, "parent", ParentMessage, run, "model", ct, stream: true);
        await parentAnswer.Entered.Task.WaitAsync(ct);
        var swap = await QueueContinuation(router, "swap", ParentMessage, ct, model: "alternate");
        await feed.WaitAsync(swap, "lifecycle_group_draining", ct, accepted: "shared");
        Assert.DoesNotContain(router.Events.Replay(0), row => row.TicketId == parent.Id && row.Kind == "residency.claim");
        parentAnswer.Release();
        await parent.CompletionTask.WaitAsync(ct);
        if (mode is "same-run" or "different-run") await feed.WaitAsync(swap, "tool_continuation_grace", ct);

        var childRun = mode == "different-run" ? router.OpenPiToolRun("parent") : run;
        var child = await QueuePiToolRun(router, "parent", ChildMessages(), childRun, "model", ct);
        if (mode == "different-run")
        {
            await feed.WaitAsync(child, "lifecycle_group_reserved", ct);
            clock.AdvanceTo(500);
        }
        await childAnswer.Entered.Task.WaitAsync(ct);
        var expected = matches ? new[] { parent.Id, child.Id, swap.Id } : [parent.Id, swap.Id, child.Id];
        childAnswer.Release();
        await Task.WhenAll(child.CompletionTask, swap.CompletionTask).WaitAsync(ct);
        Assert.Equal(expected, feed.Selections());
    }

    [Theory(Timeout = 20_000)]
    [InlineData("full", true, false)]
    [InlineData("full", true, true)]
    [InlineData("full", false, false)]
    [InlineData("full", false, true)]
    [InlineData("projected", true, false)]
    [InlineData("projected", true, true)]
    [InlineData("projected", false, false)]
    [InlineData("projected", false, true)]
    [InlineData("large", true, false)]
    [InlineData("large", true, true)]
    [InlineData("large", false, false)]
    [InlineData("large", false, true)]
    public async Task UntaggedVerifiedToolFinishKeepsTheResidentUntilTheReturn(string history, bool stream, bool finishFirst)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        var ct = timeout.Token;
        var clock = new ReadinessDeadlineTests.ManualClock();
        using var backend = new ContinuationBackend(1, "model");
        using var alternate = new ContinuationBackend(1, "alternate");
        if (history == "large") backend.NCtx = 1_048_576;

        // Only the open finish is usable. Neither format can publish a strict transcript offer.
        var parentBody = stream
            ? s_streamedToolFinish.Replace("\"id\":null", "\"id\":\"call_0\"", StringComparison.Ordinal)
            : """{"model":"model","choices":[{"index":0,"finish_reason":"tool_calls","message":{"role":"assistant","content":null}}]}""";
        if (finishFirst)
            parentBody = stream
                ? parentBody.Replace("""{"index":0,"delta":{},"finish_reason":"tool_calls"}""",
                    """{"finish_reason":"tool_calls","delta":{},"index":0}""", StringComparison.Ordinal)
                : parentBody.Replace("\"index\":0,\"finish_reason\":\"tool_calls\"",
                    "\"finish_reason\":\"tool_calls\",\"index\":0", StringComparison.Ordinal);
        if (stream) Assert.Null(ReadStreamToolProof(parentBody));
        else Assert.Null(ToolContinuationTranscript.Buffered(Encoding.UTF8.GetBytes(parentBody), "model"));

        var parentAnswer = backend.Plan(parentBody, stream);
        var returnAnswer = backend.Plan(OrdinaryFinish);
        var replacementAnswer = alternate.Plan(OrdinaryFinish);
        await using var router = StartContinuationRouter(clock, backend, alternate: alternate);
        var feed = new ContinuationFeed(router);

        var parent = await QueueContinuation(router, "parent", ParentMessage, ct, stream);
        await parentAnswer.Entered.Task.WaitAsync(ct);
        var replacement = await QueueContinuation(router, "swap", ParentMessage, ct, model: "alternate");
        await AssertProvisionalResidencyWaitAsync(router, feed, replacement, ct, parent);
        parentAnswer.Release();
        await parent.CompletionTask.WaitAsync(ct);
        clock.AdvanceTo(181);

        var messages = history switch
        {
            "projected" => ParentMessage,
            "large" => ChildMessages(ParentMessage.Replace("call a tool", new string('x', 1_048_576), StringComparison.Ordinal)),
            _ => ChildMessages(),
        };
        if (history != "full") Assert.False(ToolContinuationTranscript.HasToolTail(RequestBytes(messages)));
        var child = await QueueContinuation(router, "parent", messages, ct);
        await returnAnswer.Entered.Task.WaitAsync(ct);
        Assert.Equal([parent.Id, child.Id], feed.Selections());
        Assert.Equal("model", child.Engine);
        Assert.Equal(TicketState.Queued, replacement.State);
        Assert.False(replacementAnswer.Entered.Task.IsCompleted);
        Assert.Null(router.LocalGroup("model")!.ReadDrainInterest().Owner);

        returnAnswer.Release();
        await replacementAnswer.Entered.Task.WaitAsync(ct);
        Assert.Contains(router.Events.Replay(0), row => row.TicketId == child.Id &&
            row.Kind == "residency.release" && row.Reason == "stop");
        Assert.Equal([parent.Id, child.Id, replacement.Id], feed.Selections());
        Assert.Equal("alternate", replacement.Engine);
        replacementAnswer.Release();
        await Task.WhenAll(child.CompletionTask, replacement.CompletionTask).WaitAsync(ct);
    }

    [Theory(Timeout = 20_000)]
    [InlineData(false, "tagged", false)]
    [InlineData(true, "legacy", false)]
    [InlineData(true, "older", true)]
    [InlineData(true, "ended", true)]
    public async Task PiToolRunRequiresSerialThreadAcrossRoutesButStalePostsCannotInvalidateTheCurrentRun(
        bool parentTagged, string other, bool qualifies)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        var ct = timeout.Token;
        var clock = new ReadinessDeadlineTests.ManualClock();
        using var backend = new ContinuationBackend(1, "model");
        using var alternate = new ContinuationBackend(1, "alternate");
        using var independent = new ContinuationBackend(1, "independent");
        var parentAnswer = backend.Plan(BufferedToolFinish);
        var peerAnswer = alternate.Plan(OrdinaryFinish);
        await using var router = StartContinuationRouter(clock, backend, alternate: alternate, independent: independent);
        router.RegisterThread("parent", ThreadPriority.Normal(), new() { Weight = 2 });
        var feed = new ContinuationFeed(router);
        var older = Assert.IsType<Guid>(router.OpenPiToolRun("parent"));
        if (other == "ended") router.EndPiToolRun("parent", older, RouterCore.PiToolRunEndReason.Superseded);
        var current = parentTagged ? router.OpenPiToolRun("parent") : null;

        var parent = await QueuePiToolRun(router, "parent", ParentMessage, current, "model", ct);
        await parentAnswer.Entered.Task.WaitAsync(ct);
        var overlap = await QueuePiToolRun(router, "parent", ParentMessage, other == "legacy" ? null : older, "independent", ct);
        await overlap.CompletionTask.WaitAsync(ct);
        parentAnswer.Release();
        await parent.CompletionTask.WaitAsync(ct);
        await ConfigReloadWireTests.WaitUntilAsync(() => router.LocalGroup("model")!.IsIdle, ct);
        var peer = await QueueContinuation(router, "peer", ParentMessage, ct, model: "alternate");
        if (qualifies)
        {
            await feed.WaitAsync(peer, "tool_continuation_grace", ct);
            router.EndPiToolRun("parent", current!.Value, RouterCore.PiToolRunEndReason.Settled);
        }
        await peerAnswer.Entered.Task.WaitAsync(ct);
        Assert.Equal([parent.Id, overlap.Id, peer.Id], feed.Selections());
        Assert.Equal(0, clock.GetTimestamp());
        peerAnswer.Release();
        await peer.CompletionTask.WaitAsync(ct);
    }

    [Theory(Timeout = 20_000)]
    [InlineData(false, 30_000)]
    [InlineData(true, 3_600_000)]
    public async Task PiToolRunExpiryLeavesInferenceOnOrdinaryAdmission(bool bound, int expiryMs)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        var ct = timeout.Token;
        var clock = new ReadinessDeadlineTests.ManualClock();
        using var backend = new ContinuationBackend(1, "model");
        var parentAnswer = backend.Plan(BufferedToolFinish);
        var peerAnswer = backend.Plan(OrdinaryFinish);
        await using var router = StartContinuationRouter(clock, backend);
        var feed = new ContinuationFeed(router);
        var run = Assert.IsType<Guid>(router.OpenPiToolRun("parent"));
        if (!bound) clock.AdvanceTo(expiryMs);
        var parent = await QueuePiToolRun(router, "parent", ParentMessage, run, "model", ct);
        await parentAnswer.Entered.Task.WaitAsync(ct);
        if (bound) clock.AdvanceTo(expiryMs);
        var peer = await QueueContinuation(router, "peer", ParentMessage, ct);
        parentAnswer.Release();
        await parent.CompletionTask.WaitAsync(ct);
        await peerAnswer.Entered.Task.WaitAsync(ct);
        Assert.Equal([parent.Id, peer.Id], feed.Selections());
        peerAnswer.Release();
        await peer.CompletionTask.WaitAsync(ct);
    }

    [Fact]
    public async Task PiToolRunExpiredEndsDoNotCountBeforeOrAfterAnUnrelatedReap()
    {
        var clock = new ReadinessDeadlineTests.ManualClock();
        using var backend = new ContinuationBackend(1, "model");
        await using var router = StartContinuationRouter(clock, backend);
        using var meter = new MeterListener();
        long cancelled = 0;
        meter.InstrumentPublished = static (instrument, listener) =>
        {
            if (instrument.Meter.Name == "Arboreal.InferenceRouter.ToolContinuations" &&
                instrument.Name == "tool_continuation.pi_runs_cancelled") listener.EnableMeasurementEvents(instrument);
        };
        meter.SetMeasurementEventCallback<long>((_, count, _, _) => cancelled = count);
        meter.Start();
        const RouterCore.PiToolRunEndReason reason = RouterCore.PiToolRunEndReason.UserCancelled;

        var initial = Assert.IsType<Guid>(router.OpenPiToolRun("initial"));
        router.EndPiToolRun("initial", initial, reason);
        meter.RecordObservableInstruments();
        var baseline = cancelled;
        var beforeReap = Assert.IsType<Guid>(router.OpenPiToolRun("expired-before-reap"));
        var afterReap = Assert.IsType<Guid>(router.OpenPiToolRun("expired-after-reap"));
        clock.AdvanceTo(30_000);
        router.EndPiToolRun("expired-before-reap", beforeReap, reason);
        var current = Assert.IsType<Guid>(router.OpenPiToolRun("current"));
        router.EndPiToolRun("expired-after-reap", afterReap, reason);
        meter.RecordObservableInstruments();
        Assert.Equal(baseline, cancelled);
        router.EndPiToolRun("current", current, reason);
        router.EndPiToolRun("current", current, reason);
        meter.RecordObservableInstruments();
        Assert.Equal(baseline + 1, cancelled);
    }

    [Theory(Timeout = 20_000)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PiToolRunMissingEndKeepsBoundedOrdinaryAdmissionAndLegacyLineage(bool legacy)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        var ct = timeout.Token;
        var clock = new ReadinessDeadlineTests.ManualClock();
        using var backend = new ContinuationBackend(1, "model");
        using var alternate = new ContinuationBackend(1, "alternate");
        using var independent = new ContinuationBackend(1, "independent");
        var parentAnswer = backend.Plan(BufferedToolFinish);
        var peerAnswer = alternate.Plan(OrdinaryFinish);
        await using var router = StartContinuationRouter(clock, backend, alternate: alternate, independent: independent);
        var feed = new ContinuationFeed(router);
        var older = Assert.IsType<Guid>(router.OpenPiToolRun("parent"));
        var parent = await QueuePiToolRun(router, "parent", ParentMessage, older, "model", ct);
        await parentAnswer.Entered.Task.WaitAsync(ct);
        parentAnswer.Release();
        await parent.CompletionTask.WaitAsync(ct);
        await ConfigReloadWireTests.WaitUntilAsync(() => router.LocalGroup("model")!.IsIdle, ct);
        var peer = await QueueContinuation(router, "peer", ParentMessage, ct, model: "alternate");
        await feed.WaitAsync(peer, "tool_continuation_grace", ct);
        var newer = legacy ? null : router.OpenPiToolRun("parent");
        var fresh = await QueuePiToolRun(router, "parent", ParentMessage, newer, legacy ? "independent" : "model", ct);
        if (!legacy)
        {
            await feed.WaitAsync(fresh, "lifecycle_group_reserved", ct);
            clock.AdvanceTo(500);
        }
        await peerAnswer.Entered.Task.WaitAsync(ct);
        Assert.Equal(legacy ? [parent.Id, fresh.Id, peer.Id] : new[] { parent.Id, peer.Id }, feed.Selections());
        peerAnswer.Release();
        await Task.WhenAll(fresh.CompletionTask, peer.CompletionTask).WaitAsync(ct);
    }

    [Fact(Timeout = 20_000)]
    public async Task PiToolRunWireRequiresCapabilityAndFixedReasonAndKeepsThemOffTheUpstream()
    {
        const string capabilityHeader = "X-Inference-Tool-Run";
        const string reasonHeader = "X-Inference-Tool-Run-End";
        const string path = "/v1/air/tool-run";
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        var ct = timeout.Token;
        using var backend = new PiToolRunHeaderBackend { LoadedModels = ["model"] };
        var config = RouterConfigLoader.Load("""
            default_model = "model"
            [engine.fake]
            kind = "openai-compatible"
            endpoint = "http://127.0.0.1:12750/v1"
            remote = true
            [engine.fake.catalog.model]
            """);
        await using var app = ServerApp.Build(["--urls", "http://127.0.0.1:0"], null, config,
            TimeProvider.System, httpHandlerFactoryForTests: _ => backend);
        await app.StartAsync(ct);
        using var http = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
        using var catalog = await http.GetAsync("/admin/catalog", ct);
        Assert.Equal("tool-run-v1", Assert.Single(catalog.Headers.GetValues("X-Air-Tool-Run-Protocol")));
        using var open = Request(HttpMethod.Post, path);
        using var opened = await http.SendAsync(open, ct);
        Assert.Equal(HttpStatusCode.NoContent, opened.StatusCode);
        var capability = Assert.Single(opened.Headers.GetValues(capabilityHeader));
        Assert.True(Guid.TryParseExact(capability, "N", out _));

        using var missing = Request(HttpMethod.Delete, path, reason: "settled");
        using var refused = await http.SendAsync(missing, ct);
        Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
        using var unknown = Request(HttpMethod.Delete, path, capability, "unchecked");
        using var invalid = await http.SendAsync(unknown, ct);
        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
        using var inference = Request(HttpMethod.Post, "/v1/chat/completions", capability, "superseded");
        inference.Content = new ByteArrayContent(RequestBytes(ParentMessage));
        using var response = await http.SendAsync(inference, ct);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.False(await backend.HasToolHeaders.Task.WaitAsync(ct));
        for (int i = 0; i < 2; i++)
        {
            using var end = Request(HttpMethod.Delete, path, capability, "settled");
            using var ended = await http.SendAsync(end, ct);
            Assert.Equal(HttpStatusCode.NoContent, ended.StatusCode);
        }

        static HttpRequestMessage Request(HttpMethod method, string path, string? capability = null, string? reason = null)
        {
            var request = new HttpRequestMessage(method, path);
            request.Headers.Add("X-Inference-Thread", "parent");
            if (capability is not null) request.Headers.Add(capabilityHeader, capability);
            if (reason is not null) request.Headers.Add(reasonHeader, reason);
            return request;
        }
    }

    private static ValueTask<RouterTicket> QueuePiToolRun(RouterCore router, string thread, string messages, Guid? run, string model,
        CancellationToken ct, bool stream = false) => router.EnqueueHttpAsync(thread,
            new InferenceRequest { Model = model, Body = RequestBytes(messages, model), Stream = stream, Options = new() }, ct, run);

    private sealed class PiToolRunHeaderBackend : FakeEngineHandler
    {
        internal TaskCompletionSource<bool> HasToolHeaders { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (request.Method != HttpMethod.Post) return base.SendAsync(request, ct);
            HasToolHeaders.TrySetResult(request.Headers.Contains("X-Inference-Tool-Run") || request.Headers.Contains("X-Inference-Tool-Run-End"));
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(OrdinaryFinish, Encoding.UTF8, "application/json") });
        }
    }
}
