using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

namespace Arboreal.InferenceRouter.Tests;

public sealed partial class SwitchCostDispatchTests
{
    private const string ToolPrompt = """{"role":"user","content":"0123456789"}""";
    private const string ToolCall = """
        {"role":"assistant","content":null,"tool_calls":[{"id":"tool_0","type":"function","function":{"name":"read","arguments":"{}"}}]}
        """;
    private const string ToolReply = """{"role":"tool","tool_call_id":"tool_0","content":""}""";
    private static readonly (string Model, int ServiceMs, int PrefillMs)[] s_threeTargetWork =
        [("a", 40, 0), ("b", 40, 0), ("c", 40, 0)];

    private static int ThirdTargetCosts(string source, string target) => (source, target) switch
    {
        ("a", "c") or ("c", "a") => 10,
        ("a", "b") => 100,
        _ => 200,
    };

    private const string GroupReply = """{"choices":[{"index":0,"message":{"content":"done"},"finish_reason":"stop"}]}""";

    [Theory(Timeout = 20_000)]
    [InlineData(50, 90, 0.74, false, 220)]
    [InlineData(400, 90, 0.715, true, 560)]
    [InlineData(400, 400, 0.74, false, 880)]
    public async Task GroupSchedulingMeasuredToolGapAndSwitchCostChangeActualFirstAdmission(
        int gapMs, int switchMs, double secondDraw, bool challengerFirst, int makespan)
    {
        var result = await ObserveMeasuredToolWorkload(GroupSchedulingMode.Measured, gapMs, switchMs, secondDraw);
        string[] expectedOrder = challengerFirst ? ["challenger", "tool"] : ["tool", "challenger"];
        string[] expectedSwitches = challengerFirst ? ["b", "a"] : ["b"];
        Assert.Equal(expectedOrder, result.Peers.Select(peer => peer.Name));
        Assert.Equal(expectedSwitches, result.Switches);
        Assert.Equal(challengerFirst ? 30 : 0, result.PrefillMilliseconds);
        Assert.Equal(challengerFirst ? 40 : gapMs, result.IdleMilliseconds);
        Assert.Equal(makespan, result.Peers[^1].FinishMilliseconds);
        Assert.Equal(2, result.Draws);
        Assert.True(result.Comparison is { ToolSamples: 5, CensoredToolSamples: 0 });
        if (challengerFirst)
        {
            Assert.Equal([new("challenger", 40, 170), new("tool", 0, 560)], result.Peers);
            Assert.Equal(0.53, result.Comparison!.Estimates[0].LastSeconds, precision: 6);
            Assert.Equal(0.52, result.Comparison.Estimates[1].LastSeconds, precision: 6);
        }
        else if (gapMs == 50)
            Assert.Equal([new("tool", 0, 90), new("challenger", 90, 220)], result.Peers);
    }

    [Theory(Timeout = 30_000)]
    [InlineData(false, 0.715)]
    [InlineData(true, 0.717)]
    public async Task GroupSchedulingShadowAndSparseHistoryMatchTheBaselineForFixedArrivalsAndDraws(bool measuredFirst, double draw)
    {
        var first = await ObserveMeasuredToolWorkload(measuredFirst ? GroupSchedulingMode.Measured : GroupSchedulingMode.Off, 400, 90, draw);
        var second = await ObserveMeasuredToolWorkload(measuredFirst ? GroupSchedulingMode.Off : GroupSchedulingMode.Measured, 400, 90, draw);
        var off = measuredFirst ? second : first;
        var measured = measuredFirst ? first : second;
        var shadow = await ObserveMeasuredToolWorkload(GroupSchedulingMode.Shadow, 400, 90, draw);
        var sparse = await ObserveMeasuredToolWorkload(GroupSchedulingMode.Measured, 400, 90, draw, transitionSamples: 2);
        Assert.Null(off.Comparison);
        Assert.True(shadow.Comparison is { BaselineWouldKeep: true, MeasuredWouldKeep: false });
        Assert.Equal("insufficient_evidence", sparse.Comparison?.Outcome);
        Assert.Equal([new("tool", 0, 440), new("challenger", 440, 570)], off.Peers);
        Assert.Equal(400, off.IdleMilliseconds);
        Assert.Equal([new("challenger", 40, 170), new("tool", 0, 560)], measured.Peers);
        Assert.Equal(["b", "a"], measured.Switches);
        Assert.Equal(30, measured.PrefillMilliseconds);
        Assert.Equal(40, measured.IdleMilliseconds);
        Assert.Equal(off.Draws, measured.Draws);
        foreach (var copy in new[] { shadow, sparse })
        {
            Assert.Equal(off.Peers, copy.Peers);
            Assert.Equal(off.Switches, copy.Switches);
            Assert.Equal(off.Draws, copy.Draws);
            Assert.Equal(off.PrefillMilliseconds, copy.PrefillMilliseconds);
            Assert.Equal(off.IdleMilliseconds, copy.IdleMilliseconds);
        }
    }

    [Fact(Timeout = 20_000)]
    public async Task GroupSchedulingKeepsCensoredMassWithoutInventingAToolReturn()
    {
        var result = await ObserveMeasuredToolWorkload(GroupSchedulingMode.Measured, 400, 90, 0.715, censoredSample: true);
        var comparison = Assert.IsType<GroupSchedulingObservation>(result.Comparison);
        Assert.Equal(5, comparison.ToolSamples);
        Assert.Equal(1, comparison.CensoredToolSamples);
        Assert.Equal(0.454, comparison.Estimates[0].LastSeconds, precision: 6);
        Assert.Equal(0.442, comparison.Estimates[1].LastSeconds, precision: 6);
        Assert.Equal([new("challenger", 40, 170), new("tool", 0, 560)], result.Peers);
    }

    [Fact(Timeout = 20_000)]
    public async Task GroupSchedulingResidentPeerInvalidatesTheDelayedToolsWarmPrefix()
    {
        var result = await ObserveMeasuredToolWorkload(GroupSchedulingMode.Measured, 400, 90, 0.715, withResidentPeer: true);
        var comparison = Assert.IsType<GroupSchedulingObservation>(result.Comparison);
        Assert.Equal(3, comparison.CohortSize);
        Assert.Equal(0.56, comparison.Estimates[0].LastSeconds, precision: 6);
        Assert.Equal(0.43, comparison.Estimates[1].LastSeconds, precision: 6);
        Assert.Equal([new("challenger", 40, 170), new("resident-peer", 170, 330), new("tool", 0, 470)], result.Peers);
        Assert.Equal(["b", "a"], result.Switches);
        Assert.Equal(60, result.PrefillMilliseconds);
    }

    [Fact(Timeout = 20_000)]
    public async Task GroupSchedulingUsesBaselineWhenOnlyTheReverseTransitionIsMissing()
    {
        var result = await ObserveMeasuredToolWorkload(GroupSchedulingMode.Measured, 400, 90, 0.715, missingReverse: true);
        Assert.Equal("insufficient_evidence", result.Comparison?.Outcome);
        Assert.Equal([new("tool", 0, 440), new("challenger", 440, 570)], result.Peers);
    }

    [Fact]
    public void GroupSchedulingPredictsAFullTwoLaneWaveBeforeSwitching()
    {
        using var directory = new GroupHistoryFixture();
        var settings = directory.Seed(GroupSchedulingMode.Shadow, [("a", 40, 0), ("b", 40, 0)], static (_, _) => 90,
            lanes: 2);
        using var file = File.OpenRead(settings.MeasurementHistoryPath!);
        var data = JsonSerializer.Deserialize(file, PhysicalTimingJson.Default.PhysicalTimingFile)!;
        var a = data.Snapshot.UsefulWork.First(row => row.Route.Model == "a").Route;
        var b = data.Snapshot.UsefulWork.First(row => row.Route.Model == "b").Route;
        var comparison = new MeasuredGroupScheduling(data.Snapshot).Compare(a,
            [new(a, UsefulWorkMode.Buffered, 10), new(a, UsefulWorkMode.Buffered, 10), new(b, UsefulWorkMode.Buffered, 10)],
            opportunity: null, "shadow");
        Assert.Equal(0.17, comparison.Estimates[0].LastSeconds, precision: 6);
        Assert.Equal(0.26, comparison.Estimates[1].LastSeconds, precision: 6);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(null)]
    public void GroupSchedulingRequiresConfirmedUnblockedRelayForStreamService(bool? backpressure)
    {
        using var directory = new GroupHistoryFixture();
        var settings = directory.Seed(GroupSchedulingMode.Shadow, [("a", 40, 0), ("b", 40, 0)], static (_, _) => 90,
            withStreamSamples: true);
        using var file = File.OpenRead(settings.MeasurementHistoryPath!);
        var data = JsonSerializer.Deserialize(file, PhysicalTimingJson.Default.PhysicalTimingFile)!;
        var a = data.Snapshot.UsefulWork.First(row => row.Route.Model == "a").Route;
        var b = data.Snapshot.UsefulWork.First(row => row.Route.Model == "b").Route;
        var samples = data.Snapshot.UsefulWork.Select(row => row.Mode == UsefulWorkMode.Streaming
            ? row with { RelayBackpressure = backpressure }
            : row).ToArray();
        var comparison = new MeasuredGroupScheduling(data.Snapshot with { UsefulWork = samples }).Compare(a,
            [new(a, UsefulWorkMode.Streaming, 10), new(b, UsefulWorkMode.Buffered, 10)], opportunity: null, "shadow");
        Assert.Equal("insufficient_evidence", comparison.Outcome);
        Assert.Empty(comparison.Estimates);
    }

    [Fact(Timeout = 20_000)]
    public async Task GroupSchedulingLastReviewerWinsOverMeanThroughExactAdmission()
    {
        using var directory = new GroupHistoryFixture();
        var settings = directory.Seed(GroupSchedulingMode.Measured, [("a", 10_000, 0), ("b", 1_000, 0)],
            static (_, _) => 2_000, withStreamSamples: true);
        await using var rig = new SwitchRig(1_993, 1_993, groupScheduler: settings, withPiIngress: true);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var ct = deadline.Token;
        await WarmGroupAsync(rig, ct);
        var now = rig.Clock.GetTimestamp();
        rig.ReplyWith(() =>
        {
            var model = Assert.Single(rig.Engine.Capability.ModelRoster);
            rig.Clock.Advance(TimeSpan.FromSeconds(model == "a" ? 10 : 1));
            return model == "a"
                ? new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("data: {\"choices\":[{\"index\":0,\"delta\":{\"content\":\"done\"},\"finish_reason\":\"stop\"}]}\n\ndata: [DONE]\n\n",
                        Encoding.UTF8, "text/event-stream"),
                }
                : Reply(GroupReply);
        });
        var b = await EnqueueGroupAsync(rig, "b-first-enqueued", "b");
        await using var scope = rig.PiIngress.Services.CreateAsyncScope();
        using var body = new MemoryStream(Encoding.UTF8.GetBytes($$"""{"model":"reviewer-a","stream":true,"messages":[{{ToolPrompt}}]}"""));
        using var response = new MemoryStream();
        var context = new DefaultHttpContext { RequestAborted = ct, RequestServices = scope.ServiceProvider };
        context.Request.Path = "/v1/chat/completions";
        context.Request.Method = HttpMethods.Post;
        context.Request.ContentType = "application/json";
        context.Request.ContentLength = body.Length;
        context.Request.Headers["X-Inference-Thread"] = "pi-reviewer";
        context.Request.Headers["X-Inference-Required-Context"] = "1024";
        context.Request.Body = body;
        context.Response.Body = response;
        var endpoint = ((IEndpointRouteBuilder)rig.PiIngress).DataSources.SelectMany(static source => source.Endpoints)
            .OfType<RouteEndpoint>().Single(static route => route.RoutePattern.RawText == "/v1/chat/completions");
        var http = endpoint.RequestDelegate!(context);
        await ConfigReloadWireTests.WaitUntilAsync(() => rig.Router.Events.Replay(0).Any(static item =>
            item.Kind == "request.enqueued" && item.ThreadId == "pi-reviewer"), ct);
        Assert.True(rig.Router.TryDispatchOnce());
        await http.WaitAsync(ct);
        Assert.Equal(StatusCodes.Status200OK, context.Response.StatusCode);
        var ticketId = Assert.Single(context.Response.Headers["X-Inference-Ticket"]);
        var ticket = Assert.IsType<TicketSnapshot>(rig.Router.TryGetTicket(ticketId!));
        Assert.Equal("a", ticket.ModelVariant);
        Assert.Equal(1024, ticket.RequiredContext);
        Assert.Contains("data: [DONE]", Encoding.UTF8.GetString(response.ToArray()), StringComparison.Ordinal);
        await ConfigReloadWireTests.WaitUntilAsync(() => rig.Router.LocalGroup("fixture")!.TryReadIdleResident(out _, out _), ct);
        var comparison = Assert.Single(rig.Router.Events.Replay(0), static row => row.Kind == "scheduler.group_comparison");
        var plans = comparison.GroupScheduling!.Estimates;
        Assert.Equal(new("fixture", "a", 13, 11.5), plans[0]);
        Assert.Equal(new("fixture", "b", 15, 9), plans[1]);
        Assert.Equal(TicketState.Queued, b.State);
        Assert.True(rig.Router.TryDispatchOnce());
        await CompleteGroupAsync(rig, b, ct);
        Assert.Equal(13, rig.Clock.GetElapsedTime(now).TotalSeconds);
    }

    [Fact(Timeout = 20_000)]
    public async Task GroupSchedulingUsesOneFixedCohortAcrossThreeTargetsAndFinishesTheWinningBatch()
    {
        using var directory = new GroupHistoryFixture();
        var settings = directory.Seed(GroupSchedulingMode.Measured, s_threeTargetWork, ThirdTargetCosts);
        await using var rig = new SwitchRig(3, 3, groupScheduler: settings, cLoadMs: 3);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var ct = deadline.Token;
        await WarmGroupAsync(rig, ct);
        var a = await EnqueueGroupAsync(rig, "resident", "a");
        var b = await EnqueueGroupAsync(rig, "alternate", "b");
        var c1 = await EnqueueGroupAsync(rig, "third-first", "c");
        var c2 = await EnqueueGroupAsync(rig, "third-second", "c");
        var awaitingLaunch = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseLaunch = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Router.BeforeSelectedExecutionForTests = ticket =>
        {
            if (!ReferenceEquals(ticket, c1)) return;
            SwitchRig.Pause(awaitingLaunch, releaseLaunch.Task);
        };
        var first = Task.Run(rig.Router.TryDispatchOnce, ct);
        try
        {
            await Task.WhenAny(awaitingLaunch.Task, first).WaitAsync(ct);
            Assert.True(awaitingLaunch.Task.IsCompleted, "The third target must take the first eligible position.");
            _ = rig.Router.TryDispatchOnce();
            Assert.Equal(TicketState.Queued, c2.State);
            Assert.Equal(["a"], rig.NativeLaunches());
        }
        finally
        {
            rig.Router.BeforeSelectedExecutionForTests = null;
            releaseLaunch.TrySetResult();
        }
        Assert.True(await first.WaitAsync(ct));
        await CompleteGroupAsync(rig, c1, ct);
        Assert.True(rig.Router.TryDispatchOnce());
        await CompleteGroupAsync(rig, c2, ct);
        var comparison = Assert.Single(rig.Router.Events.Replay(0), static row => row.Kind == "scheduler.group_comparison");
        Assert.Equal(4, comparison.GroupScheduling!.CohortSize);
        Assert.Equal(["a", "b", "c"], comparison.GroupScheduling.Estimates.Select(static plan => plan.Model));
        Assert.Equal("challenger_first", comparison.Reason);
        Assert.Equal(TicketState.Queued, a.State);
        Assert.Equal(TicketState.Queued, b.State);
        Assert.Equal(["a", "c"], rig.NativeLaunches());
        Assert.True(rig.Router.TryDispatchOnce());
        await CompleteGroupAsync(rig, a, ct);
        Assert.True(rig.Router.TryDispatchOnce());
        await CompleteGroupAsync(rig, b, ct);
        Assert.Equal(["a", "c", "a", "b"], rig.NativeLaunches());
    }

    [Theory(Timeout = 20_000)]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task GroupSchedulingLetsAProtectedReturnPassItsPredictedColdWinner(bool protectedReturn, bool contestedExpiry)
    {
        using var directory = new GroupHistoryFixture();
        // With only two targets, taking the resident first saves a switch in every plan.
        // The third target makes B -> A -> C cheaper than the other complete cohort orders.
        var settings = directory.Seed(GroupSchedulingMode.Measured, s_threeTargetWork, static (source, target) =>
            (source, target) switch { ("a", "b") or ("b", "a") => 10, ("a", "c") => 100, _ => 200 });
        await using var rig = new SwitchRig(3, 3, groupScheduler: settings, cLoadMs: 3);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var ct = deadline.Token;
        var group = rig.Router.LocalGroup("fixture")!;
        var openFinish = GroupReply.Replace("\"stop\"", "\"length\"", StringComparison.Ordinal);
        rig.ReplyWith(() => Reply(protectedReturn ? openFinish : GroupReply));
        var parent = await EnqueueGroupAsync(rig, "returning", "a");
        Assert.True(rig.Router.TryDispatchOnce());
        await CompleteGroupAsync(rig, parent, ct);
        Assert.Equal("a", Assert.IsType<SwitchServingProof>(rig.Engine.Capability.SwitchProof).Target.CanonicalModel);
        rig.Clock.Advance(TimeSpan.FromMilliseconds(100));
        var contestAt = rig.Clock.GetTimestamp();
        var b = await EnqueueGroupAsync(rig, "first-cold", "b");
        var c = await EnqueueGroupAsync(rig, "second-cold", "c");
        var child = await EnqueueGroupAsync(rig, "returning", "a");
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.ReplyWith(() =>
        {
            if (protectedReturn && rig.Engine.Capability.ModelRoster.Contains("a"))
            {
                SwitchRig.Pause(entered, release.Task);
                return Reply(contestedExpiry ? openFinish : GroupReply);
            }
            return Reply(GroupReply);
        });

        try
        {
            var progressed = rig.Router.TryDispatchRound();
            var events = rig.Router.Events.Replay(0);
            var comparison = Assert.Single(events, row => row.Kind == "scheduler.group_comparison");
            Assert.Equal("challenger_first", comparison.Reason);
            var prediction = Assert.IsType<GroupSchedulingObservation>(comparison.GroupScheduling);
            Assert.Equal(3, prediction.CohortSize);
            Assert.Equal("b", prediction.Estimates[MeasuredGroupScheduling.BestIndex(prediction)].Model);
            if (!protectedReturn)
            {
                Assert.True(progressed);
                await CompleteGroupAsync(rig, b, ct);
                Assert.Equal(TicketState.Queued, child.State);
                Assert.Equal(["a", "b"], rig.NativeLaunches());
                return;
            }

            Assert.Contains(events, row => row.TicketId == parent.Id && row.Kind == "residency.claim");
            var held = Assert.Single(events, row => row.TicketId == b.Id && row.Kind == "request.waiting" &&
                row.QueueDispatch?.Reason == "resident_chain_open");
            Assert.Null(group.ReadDrainInterest().Owner);
            Assert.DoesNotContain(events, row => (row.TicketId == b.Id || row.TicketId == c.Id) &&
                (row.Kind == "request.selected" || row.QueueDispatch?.AcceptedDrainScope is not null));
            Assert.True(progressed, $"Return wait: {rig.Router.TryGetTicket(child.Id)?.QueueWaitReason}");
            var selected = Assert.Single(events, row => row.TicketId == child.Id && row.Kind == "request.selected");
            Assert.True(held.Seq < selected.Seq);
            await entered.Task.WaitAsync(ct);
            Assert.Equal(contestAt, rig.Clock.GetTimestamp());
            Assert.Equal(["a"], rig.NativeLaunches());
            Assert.Null(group.ReadDrainInterest().Owner);

            if (contestedExpiry) rig.Clock.Advance(TimeSpan.FromMilliseconds(100));
            release.TrySetResult();
            await CompleteGroupAsync(rig, child, ct);
            if (contestedExpiry)
            {
                // The returning turn's idle deadline is contestAt + 600. The first exact
                // rejection fixes the contested deadline at contestAt + 500 instead.
                rig.Clock.Advance(TimeSpan.FromMilliseconds(399));
                Assert.False(rig.Router.TryDispatchRound());
                Assert.Equal(TicketState.Queued, b.State);
                Assert.Null(group.ReadDrainInterest().Owner);
                rig.Clock.Advance(TimeSpan.FromMilliseconds(1));
            }
            Assert.True(rig.Router.TryDispatchOnce());
            await CompleteGroupAsync(rig, b, ct);
            var finishedEvents = rig.Router.Events.Replay(0);
            var retired = Assert.Single(finishedEvents, row => row.TicketId == child.Id && row.Kind == "residency.release");
            Assert.Equal(contestedExpiry ? "contested_window" : "stop", retired.Reason);
            Assert.True(retired.Seq < Assert.Single(finishedEvents, row => row.TicketId == b.Id && row.Kind == "request.selected").Seq);
            Assert.Equal(["a", "b"], rig.NativeLaunches());
        }
        finally { release.TrySetResult(); }
    }

    [Theory(Timeout = 20_000)]
    [InlineData("a", false)]
    [InlineData("b", false)]
    [InlineData("b", true)]
    public Task GroupSchedulingMixedPriorityKeepsTheEarlierHighRankedWarmOrColdPeer(string firstModel, bool holdResident) =>
        AssertMixedPriorityOrderAsync(firstModel, holdResident, protectedIncumbent: false);

    [Fact(Timeout = 20_000)]
    public Task GroupSchedulingMixedPriorityKeepsTheEarlierPeerAfterResidencyRelease() =>
        AssertMixedPriorityOrderAsync("b", holdResident: true, protectedIncumbent: true);

    private static async Task AssertMixedPriorityOrderAsync(string firstModel, bool holdResident, bool protectedIncumbent)
    {
        using var directory = new GroupHistoryFixture();
        var settings = directory.Seed(GroupSchedulingMode.Measured, s_threeTargetWork, ThirdTargetCosts);
        await using var rig = new SwitchRig(3, 3, groupScheduler: settings, cLoadMs: 3);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var ct = deadline.Token;
        await WarmGroupAsync(rig, ct);

        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        RouterTicket? busy = null;
        if (holdResident)
        {
            rig.ReplyWith(() =>
            {
                SwitchRig.Pause(entered, release.Task);
                return Reply(GroupReply);
            });
            busy = await EnqueueGroupAsync(rig, protectedIncumbent ? "busy" : null, "a");
            Assert.True(rig.Router.TryDispatchOnce());
            await entered.Task.WaitAsync(ct);
        }

        try
        {
            var preferred = await EnqueueGroupAsync(rig, "earlier", firstModel, priority: ThreadPriority.Normal(10));
            var other = await EnqueueGroupAsync(rig, "later", firstModel == "b" ? "a" : "b");
            await EnqueueGroupAsync(rig, "measured-cheapest", "c");
            _ = rig.Router.TryDispatchOnce();
            Assert.DoesNotContain(rig.Router.Events.Replay(0), static row => row.Kind == "scheduler.group_comparison");
            if (busy is not null)
            {
                var group = rig.Router.LocalGroup("fixture")!;
                if (protectedIncumbent)
                {
                    Assert.Equal("resident_chain_open", rig.Router.TryGetTicket(preferred.Id)?.QueueWaitReason);
                    Assert.Null(group.ReadDrainInterest().Owner);
                    Assert.Contains(rig.Router.Events.Replay(0), row => row.Kind == "residency.claim" && row.TicketId == busy.Id);
                }
                else Assert.Same(preferred, group.ReadDrainInterest().Owner);
                release.TrySetResult();
                await busy.CompletionTask.WaitAsync(ct);
                await ConfigReloadWireTests.WaitUntilAsync(() => group.IsIdle, ct);
                Assert.True(rig.Router.TryDispatchOnce());
            }
            await CompleteGroupAsync(rig, preferred, ct);
            Assert.Equal(TicketState.Queued, other.State);
        }
        finally { release.TrySetResult(); }
    }

    [Fact(Timeout = 20_000)]
    public async Task GroupSchedulingRechecksPriorityAtTheWarmExactTake()
    {
        using var directory = new GroupHistoryFixture();
        var settings = directory.Seed(GroupSchedulingMode.Measured, [("a", 40, 0), ("b", 40, 0)], static (_, _) => 90);
        await using var rig = new SwitchRig(83, 83, groupScheduler: settings);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var ct = deadline.Token;
        await WarmGroupAsync(rig, ct);
        var earlier = await EnqueueGroupAsync(rig, "earlier", "b");
        var winner = await EnqueueGroupAsync(rig, "predicted-winner", "a");
        var reachedCommit = false;
        rig.Router.BeforeAdmissionCommitForTests = ticket =>
        {
            if (!ReferenceEquals(ticket, winner)) return;
            reachedCommit = true;
            rig.Router.SetThreadPriority("earlier", ThreadPriority.High());
        };
        try
        {
            Assert.True(rig.Router.TryDispatchOnce());
            Assert.True(reachedCommit);
            Assert.Equal(TicketState.Queued, winner.State);
            Assert.Equal(TicketState.Queued, earlier.State);
        }
        finally { rig.Router.BeforeAdmissionCommitForTests = null; }
        Assert.True(rig.Router.TryDispatchOnce());
        await CompleteGroupAsync(rig, earlier, ct);
        Assert.Equal(TicketState.Queued, winner.State);
    }

    [Fact(Timeout = 20_000)]
    public async Task GroupSchedulingLetsResidentThroughWhenThePreferredColdPlacementLosesEligibility()
    {
        using var directory = new GroupHistoryFixture();
        var settings = directory.Seed(GroupSchedulingMode.Measured, s_threeTargetWork, ThirdTargetCosts);
        await using var rig = new SwitchRig(3, 3, groupScheduler: settings, cLoadMs: 3);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var ct = deadline.Token;
        await WarmGroupAsync(rig, ct);
        var resident = await EnqueueGroupAsync(rig, "resident", "a");
        var alternate = await EnqueueGroupAsync(rig, "second", "b");
        var intended = await EnqueueGroupAsync(rig, "predicted-first", "c");
        bool namedUse = false;
        rig.Router.Events.Subscribe(row =>
        {
            if (row is { Kind: "scheduler.group_comparison", Reason: "challenger_first" })
                namedUse = rig.Engine.TryReserveNamedUse(rig.Engine.ReadDispatchObservation());
        });
        try
        {
            Assert.True(rig.Router.TryDispatchOnce());
            Assert.True(namedUse);
            await CompleteGroupAsync(rig, resident, ct);
            Assert.Equal(TicketState.Queued, alternate.State);
            Assert.Equal(TicketState.Queued, intended.State);
            Assert.Equal(["a"], rig.NativeLaunches());
        }
        finally
        {
            if (namedUse) rig.Engine.ReleaseNamedUse();
        }
    }

    [Fact(Timeout = 20_000)]
    public async Task GroupSchedulingAdmitsSameModelPeersWithoutRolling()
    {
        using var directory = new GroupHistoryFixture();
        var settings = directory.Seed(GroupSchedulingMode.Measured, [("a", 40, 30), ("b", 40, 0)],
            static (_, _) => 90, gapMs: 400);
        await using var rig = new SwitchRig(83, 83, groupScheduler: settings, grace: 20);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var ct = deadline.Token;
        await WarmGroupAsync(rig, ct);
        await StartGroupToolAsync(rig, ct);
        var draws = 0;
        rig.Router.ToolRollForTests = () => ++draws;
        var peer = await EnqueueGroupAsync(rig, "peer", "a");
        Assert.True(rig.Router.TryDispatchOnce());
        await CompleteGroupAsync(rig, peer, ct);
        Assert.Equal(0, draws);
        Assert.Equal(["a"], rig.NativeLaunches());
        Assert.DoesNotContain(rig.Router.Events.Replay(0), static row => row.Kind == "scheduler.group_comparison");
    }

    [Fact(Timeout = 20_000)]
    public async Task GroupSchedulingKeepsAnOverdueModelSwapBehindTheToolHold()
    {
        using var directory = new GroupHistoryFixture();
        var settings = directory.Seed(GroupSchedulingMode.Measured, [("a", 40, 30), ("b", 40, 0)],
            static (_, _) => 90, gapMs: 400);
        await using var rig = new SwitchRig(83, 83, groupScheduler: settings, grace: 20);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var ct = deadline.Token;
        await WarmGroupAsync(rig, ct);
        var start = await StartGroupToolAsync(rig, ct);
        var peer = await EnqueueGroupAsync(rig, "peer", "b");
        Assert.False(rig.Router.TryDispatchOnce());
        rig.Router.ToolRollForTests = static () => 0d;
        rig.Clock.Set(start + TimeSpan.FromMilliseconds(120_000));
        try
        {
            // Past the fairness threshold a cold challenger still waits for the open tool chain.
            Assert.False(rig.Router.TryDispatchOnce());
            Assert.Equal(TicketState.Queued, peer.State);
            Assert.Equal("tool_continuation_grace",
                Assert.IsType<TicketSnapshot>(rig.Router.TryGetTicket(peer.Id)).QueueWaitReason);
            var child = await EnqueueGroupAsync(rig, "tool", "a", ToolPrompt + "," + ToolCall + "," + ToolReply);
            Assert.True(rig.Router.TryDispatchRound());
            Assert.NotEqual(TicketState.Queued, child.State);
            Assert.Equal(TicketState.Queued, peer.State);
            Assert.DoesNotContain(rig.Router.Events.Replay(0), static row => row.Kind == "scheduler.group_comparison");
        }
        finally { rig.Router.ToolRollForTests = null; }
    }

    [Fact(Timeout = 20_000)]
    public async Task GroupSchedulingToolDemandDefersTheDueDrawWhileExactAdmissionNeedsTheRouterGate()
    {
        await using var rig = new SwitchRig(83, 83, grace: 20, mixedExactAdmission: true);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var ct = deadline.Token;
        Assert.Null(rig.Router.LocalGroup("fixture"));
        await rig.LoadProfileAsync("a");
        rig.ReplyWith(() => Reply($$"""{"model":"a","choices":[{"index":0,"message":{{ToolCall}},"finish_reason":"tool_calls"}]}"""));
        var parent = await EnqueueGroupAsync(rig, "unscoped-tool", "a");
        Assert.True(rig.Router.TryDispatchOnce());
        await parent.CompletionTask.WaitAsync(ct);
        await ConfigReloadWireTests.WaitUntilAsync(() => rig.Engine.Inflight == 0, ct);

        rig.ReplyWith(() => Reply(GroupReply));
        var peer = await EnqueueGroupAsync(rig, "contending-peer", "b");
        Assert.False(rig.Router.TryDispatchOnce());
        var rolls = 0;
        rig.Router.ToolRollForTests = () =>
        {
            rolls++;
            return 0.99;
        };
        rig.Clock.Advance(TimeSpan.FromMilliseconds(20));

        var routerGateHeld = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var exactGateHeld = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var dispatch = Task.Run(() =>
        {
            rig.Clock.ObserveNextTimestamp(() => SwitchRig.Pause(routerGateHeld, exactGateHeld.Task));
            return rig.Router.TryDispatchOnce();
        }, ct);
        await routerGateHeld.Task.WaitAsync(ct);
        var holder = Task.Run(() => HoldExactGateThroughRouterPriorityChange(rig, exactGateHeld, ct), ct);
        Assert.True(await holder.WaitAsync(ct), "The contending tool scan must release the router gate.");
        Assert.False(await dispatch.WaitAsync(ct));
        Assert.Equal(0, rolls);
        Assert.Equal(TicketState.Queued, peer.State);

        Assert.True(rig.Router.TryDispatchOnce());
        await peer.CompletionTask.WaitAsync(ct);
        Assert.Equal(1, rolls);
        Assert.Equal(["a", "b"], rig.NativeLaunches());
    }

    private static bool HoldExactGateThroughRouterPriorityChange(SwitchRig rig, TaskCompletionSource entered,
        CancellationToken ct)
    {
        lock (rig.ExactAdmissionGate)
        {
            var routerChange = Task.Run(() => rig.Router.SetThreadPriority("contending-peer", ThreadPriority.Normal()), ct);
            entered.TrySetResult();
            try
            {
                routerChange.WaitAsync(TimeSpan.FromSeconds(2), ct).GetAwaiter().GetResult();
                return true;
            }
            catch (TimeoutException) { return false; }
        }
    }

    private sealed record GroupPeer(string Name, int WaitMilliseconds, int FinishMilliseconds);
    private sealed record GroupWorkload(GroupPeer[] Peers, string[] Switches, int Draws,
        int PrefillMilliseconds, int IdleMilliseconds, GroupSchedulingObservation? Comparison);

    private static async Task<GroupWorkload> ObserveMeasuredToolWorkload(GroupSchedulingMode mode, int gapMs, int switchMs,
        double secondDraw, int transitionSamples = 5, bool censoredSample = false, bool withResidentPeer = false,
        bool missingReverse = false)
    {
        using var directory = new GroupHistoryFixture();
        var settings = directory.Seed(mode, [("a", 40, 30), ("b", 40, 0)], (_, _) => switchMs, gapMs, transitionSamples, censoredSample,
            missingReverse: missingReverse);
        await using var rig = new SwitchRig(switchMs - 7, switchMs - 7, groupScheduler: settings, grace: 20);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var ct = deadline.Token;
        await WarmGroupAsync(rig, ct);
        var start = await StartGroupToolAsync(rig, ct);
        var launchCount = rig.NativeLaunches().Length;
        var peers = new List<GroupPeer>();
        var admitted = new Dictionary<string, int>(StringComparer.Ordinal);
        rig.Router.Events.Subscribe(value =>
        {
            if (value.ThreadId is not ("challenger" or "resident-peer" or "tool")) return;
            if (value.Kind == "request.selected") admitted.Add(value.ThreadId, Now());
            if (value.Kind == "request.completed")
                peers.Add(new(value.ThreadId, admitted[value.ThreadId] - (value.ThreadId == "tool" ? gapMs : 0), Now()));
        });

        var prefill = 0;
        var idle = TimeSpan.Zero;
        rig.Router.ToolIdleMeasuredForTests = elapsed => idle += elapsed;
        rig.ReplyWith(() =>
        {
            var model = Assert.Single(rig.Engine.Capability.ModelRoster);
            var cold = model == "a" && rig.NativeLaunches().Length > launchCount ? 30 : 0;
            prefill += cold;
            rig.Clock.Advance(TimeSpan.FromMilliseconds(40 + cold));
            return Reply(GroupReply);
        });
        var challenger = await EnqueueGroupAsync(rig, "challenger", "b");
        var resident = withResidentPeer ? await EnqueueGroupAsync(rig, "resident-peer", "a") : null;
        Assert.False(rig.Router.TryDispatchOnce());
        var draws = 0;
        rig.Router.ToolRollForTests = () => ++draws == 1 ? 0 : secondDraw;
        rig.Clock.Set(start + TimeSpan.FromMilliseconds(20));
        Assert.False(rig.Router.TryDispatchOnce());
        rig.Clock.Set(start + TimeSpan.FromMilliseconds(40));
        var changed = rig.Router.TryDispatchOnce();
        if (changed)
        {
            await CompleteGroupAsync(rig, challenger, ct);
            if (resident is null)
            {
                Assert.False(rig.Router.TryDispatchOnce());
                Assert.Equal(["b"], rig.NativeLaunches()[launchCount..]);
            }
            else
            {
                Assert.True(rig.Router.TryDispatchOnce());
                await CompleteGroupAsync(rig, resident, ct);
                Assert.Equal(["b", "a"], rig.NativeLaunches()[launchCount..]);
            }
            Assert.True(Now() < gapMs, "The fixture must finish any known work before the tool arrives.");
        }
        rig.Clock.Set(start + TimeSpan.FromMilliseconds(gapMs));
        var child = await EnqueueGroupAsync(rig, "tool", "a", ToolPrompt + "," + ToolCall + "," + ToolReply);
        Assert.True(rig.Router.TryDispatchOnce());
        await CompleteGroupAsync(rig, child, ct);
        if (!changed)
        {
            Assert.True(rig.Router.TryDispatchOnce());
            await CompleteGroupAsync(rig, challenger, ct);
        }
        var comparison = rig.Router.Events.Replay(0).SingleOrDefault(static row =>
            row.GroupScheduling is { Phase: "tool_continuation" })?.GroupScheduling;
        return new(peers.ToArray(), rig.NativeLaunches()[launchCount..], draws, prefill, (int)idle.TotalMilliseconds, comparison);

        int Now() => (int)(rig.Clock.GetElapsedTime(0) - start).TotalMilliseconds;
    }

    private static async Task WarmGroupAsync(SwitchRig rig, CancellationToken ct)
    {
        var seed = await EnqueueGroupAsync(rig, "warm", "a");
        Assert.True(rig.Router.TryDispatchOnce());
        await CompleteGroupAsync(rig, seed, ct);
        Assert.Equal("a", Assert.IsType<SwitchServingProof>(rig.Engine.Capability.SwitchProof).Target.CanonicalModel);
    }

    private static async Task<TimeSpan> StartGroupToolAsync(SwitchRig rig, CancellationToken ct)
    {
        rig.ReplyWith(() => Reply($$"""{"model":"a","choices":[{"index":0,"message":{{ToolCall}},"finish_reason":"tool_calls"}]}"""));
        var parent = await EnqueueGroupAsync(rig, "tool", "a");
        Assert.True(rig.Router.TryDispatchOnce());
        await CompleteGroupAsync(rig, parent, ct);
        rig.ReplyWith(() => Reply(GroupReply));
        return rig.Clock.GetElapsedTime(0);
    }

    private static async Task CompleteGroupAsync(SwitchRig rig, RouterTicket ticket, CancellationToken ct)
    {
        await ticket.CompletionTask.WaitAsync(ct);
        var group = rig.Router.LocalGroup("fixture")!;
        await ConfigReloadWireTests.WaitUntilAsync(() => group.TryReadIdleResident(out _, out _), ct);
    }

    private static ValueTask<RouterTicket> EnqueueGroupAsync(SwitchRig rig, string? thread, string model,
        string messages = ToolPrompt, ThreadPriority? priority = null) =>
        rig.Router.EnqueueHttpAsync(thread, new InferenceRequest
        {
            Model = model, Body = Encoding.UTF8.GetBytes($$"""{"model":"{{model}}","messages":[{{messages}}]}"""),
            Options = new() { Priority = priority },
        }, CancellationToken.None);

    private static HttpResponseMessage Reply(string json) => new(HttpStatusCode.OK) { Content = new StringContent(json) };

    private sealed class GroupHistoryFixture : IDisposable
    {
        private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("air-group-scheduling-");

        internal SchedulerConfig Seed(GroupSchedulingMode mode, (string Model, int ServiceMs, int PrefillMs)[] lengths,
            Func<string, string, int> switchMs, int gapMs = 0, int transitionSamples = 5, bool censoredSample = false,
            bool withStreamSamples = false, bool missingReverse = false, int lanes = 1)
        {
            const string compatibility = "group-policy-fixture";
            var path = Path.Combine(_directory.FullName, "measurements.json");
            var now = DateTimeOffset.UnixEpoch;
            var transitions = new List<GroupTransitionTiming>();
            var work = new List<UsefulWorkTiming>();
            var tools = new List<ToolReturnTiming>();
            foreach (var (model, service, prefill) in lengths)
            {
                var route = Route(model, lanes);
                foreach (var (target, _, _) in lengths)
                    if (target != model && !(missingReverse && model == "b" && target == "a"))
                        for (var i = 0; i < transitionSamples; i++)
                            transitions.Add(new(Guid.NewGuid(), route, Route(target, lanes), now, PhysicalTimingOutcome.Complete,
                                null, null, 0, Phase(switchMs(model, target) - 7), true,
                                ActivationToReady: Phase(switchMs(model, target))));
                for (var i = 0; i < 5; i++)
                {
                    var row = new UsefulWorkTiming(null, route, now, UsefulWorkMode.Buffered, PhysicalTimingOutcome.Complete, null,
                        null, null, TimeSpan.FromMilliseconds(service + prefill), TimeSpan.FromMilliseconds(prefill),
                        10, model == "a" ? 10 : 0, 20, true, true);
                    work.Add(row);
                    if (withStreamSamples)
                        work.Add(row with { Mode = UsefulWorkMode.Streaming, BufferedSemanticOutput = false, RelayBackpressure = false });
                }
            }
            if (gapMs > 0)
                for (var i = 0; i < 5; i++)
                    tools.Add(censoredSample && i == 4
                        ? new(Route("a", lanes), now, ToolReturnOutcome.Censored, PhysicalTimingHistory.ToolReturnWindow)
                        : new(Route("a", lanes), now, ToolReturnOutcome.Returned, TimeSpan.FromMilliseconds(gapMs)));
            using var file = File.Create(path);
            JsonSerializer.Serialize(file, new PhysicalTimingFile(1, compatibility,
                new(transitions.ToArray(), work.ToArray(), tools.ToArray())), PhysicalTimingJson.Default.PhysicalTimingFile);
            return new() { MeasurementHistoryPath = path, MeasurementCompatibility = compatibility, GroupScheduling = mode,
                MaxInflightPerEngine = lanes, CharsPerTokenEstimate = 1 };
        }

        private static PhysicalTimingPhase Phase(int duration) => new(TimeSpan.FromMilliseconds(duration), PhysicalTimingOutcome.Complete);

        private static PhysicalTimingRoute Route(string model, int lanes) => new("device", "fixture", model, "p", 1_024, lanes, lanes);

        public void Dispose() => _directory.Delete(recursive: true);
    }
}
