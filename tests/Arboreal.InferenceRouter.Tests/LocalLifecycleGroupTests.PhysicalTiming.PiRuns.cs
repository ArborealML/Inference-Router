namespace Arboreal.InferenceRouter.Tests;

public sealed partial class LocalLifecycleGroupTests
{
    [Theory(Timeout = 20_000)]
    [InlineData("same")]
    [InlineData("other")]
    [InlineData("legacy")]
    [InlineData("invalid")]
    [InlineData("invalid-legacy")]
    [InlineData("legacy-intervening")]
    [InlineData("end")]
    [InlineData("expiry")]
    public async Task PhysicalTimingScopesAToolReturnToTheLivePiRun(string scenario)
    {
        using var bound = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var ct = bound.Token;
        var directory = Directory.CreateTempSubdirectory("air-measured-tool-run-");
        try
        {
            var clock = new ReadinessDeadlineTests.ManualClock();
            using var backend = new ContinuationBackend(1, "model");
            var reply = backend.Plan(BufferedToolFinish);
            var path = Path.Combine(directory.FullName, "measurements.json");
            await using var router = StartMeasuredRouter(path, clock, backend, new Provider());
            var run = scenario is "invalid-legacy" or "legacy-intervening" ? (Guid?)null : Assert.IsType<Guid>(router.OpenPiToolRun("parent"));
            var other = Assert.IsType<Guid>(router.OpenPiToolRun("parent"));
            var parent = await QueuePiToolRun(router, "parent", ParentMessage, run, "model", ct);
            await reply.Entered.Task.WaitAsync(ct);
            var settledAt = scenario == "expiry" ? 3_599_900 : 50;
            clock.AdvanceTo(settledAt);
            reply.Release();
            await parent.CompletionTask.WaitAsync(ct);
            Assert.Empty(router.ReadPhysicalTimingPrediction().ToolReturns);
            clock.AdvanceTo(settledAt + 100);

            if (scenario == "end") router.EndPiToolRun("parent", run!.Value, RouterCore.PiToolRunEndReason.UserCancelled);
            if (scenario == "same")
            {
                router.EndPiToolRun("parent", other, RouterCore.PiToolRunEndReason.Settled);
                Assert.Empty(router.ReadPhysicalTimingPrediction().ToolReturns);
            }

            var childRun = scenario switch
            {
                "legacy" => null,
                "other" => other,
                "invalid" or "invalid-legacy" => Guid.NewGuid(),
                _ => run,
            };
            var child = await QueuePiToolRun(router, "parent",
                scenario == "legacy-intervening" ? ParentMessage : ChildMessages(), childRun, "model", ct);
            await child.CompletionTask.WaitAsync(ct);
            if (scenario == "legacy-intervening")
            {
                clock.AdvanceTo(settledAt + 200);
                var replayed = await QueuePiToolRun(router, "parent", ChildMessages(), run, "model", ct);
                await replayed.CompletionTask.WaitAsync(ct);
            }
            if (scenario is "invalid" or "invalid-legacy")
            {
                Assert.Empty(router.ReadPhysicalTimingPrediction().ToolReturns);
                clock.AdvanceTo(settledAt + 200);
                var matched = await QueuePiToolRun(router, "parent", ChildMessages(), run, "model", ct);
                await matched.CompletionTask.WaitAsync(ct);
            }

            var measured = Assert.Single(router.ReadPhysicalTimingPrediction().ToolReturns);
            Assert.Equal(scenario is "same" or "invalid" or "invalid-legacy" ? ToolReturnOutcome.Returned : ToolReturnOutcome.Censored,
                measured.Outcome);
            Assert.Equal(TimeSpan.FromMilliseconds(scenario is "invalid" or "invalid-legacy" ? 200 : 100), measured.Elapsed);
        }
        finally { directory.Delete(recursive: true); }
    }
}
