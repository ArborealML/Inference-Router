using Arboreal.InferenceRouter.Lifecycle;

namespace Arboreal.InferenceRouter.Tests;

public sealed partial class LocalLifecycleGroupTests
{
    [Fact(Timeout = 20_000)]
    public async Task PhysicalTimingCorrelatesDrainSiblingStopLaunchAndFirstBufferedWork()
    {
        using var bound = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var ct = bound.Token;
        var directory = Directory.CreateTempSubdirectory("air-measured-group-");
        try
        {
            var clock = new ReadinessDeadlineTests.ManualClock();
            using var first = new ContinuationBackend(1, "model");
            using var second = new ContinuationBackend(1, "alternate");
            var firstAnswer = first.Plan(OrdinaryFinish);
            var reply = second.Plan("""
                {"model":"alternate","choices":[{"index":0,"message":{"content":"reply"},"finish_reason":"stop"}],
                 "timings":{"prompt_n":9,"cache_n":11,"prompt_ms":6}}
                """);
            var peer = new EnginePeer("outgoing-fixture", "fixture", "model", true) { ContainerState = "running" };
            var source = new Provider
            {
                OnStop = () =>
                {
                    clock.AdvanceTo(35);
                    return ValueTask.FromResult(LifecycleResult.Ok().WithNativeStops(
                        [new(peer, NativeStopDisposition.Stopped, NativeRemovalDisposition.Removed)]));
                },
            };
            var target = new Provider
            {
                OnPreflight = () =>
                {
                    if (clock.GetTimestamp() < TimeSpan.FromMilliseconds(27).Ticks) clock.AdvanceTo(27);
                },
                OnLaunch = _ => clock.AdvanceTo(60),
            };
            var path = Path.Combine(directory.FullName, "measurements.json");
            await using (var router = StartMeasuredRouter(path, clock, first, source, second, target))
            {
                var active = await QueueContinuation(router, "source", ParentMessage, ct);
                await firstAnswer.Entered.Task.WaitAsync(ct);
                var feed = new ContinuationFeed(router);
                var next = await QueueContinuation(router, "target", ParentMessage, ct, model: "alternate");
                await feed.WaitAsync(next, "lifecycle_group_draining", ct, accepted: "shared");

                clock.AdvanceTo(20);
                firstAnswer.Release();
                await reply.Entered.Task.WaitAsync(ct);
                clock.AdvanceTo(100);
                reply.Release();
                await Task.WhenAll(active.CompletionTask, next.CompletionTask).WaitAsync(ct);

                var history = router.ReadPhysicalTimingPrediction();
                var transition = Assert.Single(history.Transitions, row => row.Target.Model == "alternate");
                Assert.Equal("model", transition.Source?.Model);
                Assert.Equal(PhysicalTimingOutcome.Complete, transition.Outcome);
                Assert.Equal(1, transition.SiblingStops);
                Assert.Equal(1, transition.ReleasedUses);
                Assert.Equal(0, transition.ReleasedProbeUses);
                Assert.Equal(1, transition.Target.PhysicalLanes);
                Assert.Equal(1, transition.Target.AdmissionLanes);
                Assert.Equal(new(TimeSpan.FromMilliseconds(20), PhysicalTimingOutcome.Complete), transition.Drain);
                Assert.Equal(new(TimeSpan.FromMilliseconds(8), PhysicalTimingOutcome.Complete), transition.SiblingTeardown);
                Assert.Equal(new(TimeSpan.FromMilliseconds(25), PhysicalTimingOutcome.Complete), transition.TargetLaunchReady);
                Assert.Equal(new(TimeSpan.FromMilliseconds(60), PhysicalTimingOutcome.Complete), transition.GroupToReady);
                Assert.Equal(new(TimeSpan.FromMilliseconds(40), PhysicalTimingOutcome.Complete), transition.ActivationToReady);
                var initial = Assert.Single(history.Transitions, row => row.Target.Model == "model");
                Assert.Null(initial.Drain);
                Assert.Equal(new(TimeSpan.Zero, PhysicalTimingOutcome.Complete), initial.GroupToReady);
                var work = Assert.Single(history.UsefulWork, row => row.Transition == transition.Id);
                Assert.Equal(UsefulWorkMode.Buffered, work.Mode);
                Assert.Equal(transition.ReadinessVersion, work.ReadinessVersion);
                Assert.True(work.BufferedSemanticOutput);
                Assert.Equal(TimeSpan.Zero, work.ReadyToForward);
                Assert.Null(work.FirstSemanticOutput);
                Assert.Null(work.FirstPrefillProgress);
                Assert.Equal(TimeSpan.FromMilliseconds(40), work.ForwardToEnd);
                Assert.Equal(TimeSpan.FromMilliseconds(6), work.Prefill);
                Assert.Equal(9, work.ProcessedPromptTokens);
                Assert.Equal(11, work.ReusedPromptTokens);
            }
            var reopened = new PhysicalTimingHistory(path, "fixture-compatible", clock);
            var restored = reopened.Snapshot();
            var persisted = Assert.Single(restored.Transitions, row => row.Target.Model == "alternate");
            Assert.Single(restored.UsefulWork, row => row.Transition == persisted.Id);
            await reopened.CloseAsync();
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact(Timeout = 20_000)]
    public async Task PhysicalTimingMeasuresNaturalToolReturnsWithHoldsDisabledAndCensorsMissingReturns()
    {
        using var bound = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var ct = bound.Token;
        var directory = Directory.CreateTempSubdirectory("air-measured-tool-");
        try
        {
            var clock = new ReadinessDeadlineTests.ManualClock();
            using var backend = new ContinuationBackend(1, "model");
            var initialReply = backend.Plan(BufferedToolFinish);
            var path = Path.Combine(directory.FullName, "measurements.json");
            await using var router = StartMeasuredRouter(path, clock, backend, new Provider());
            var parent = await QueueContinuation(router, "round", ParentMessage, ct);
            await initialReply.Entered.Task.WaitAsync(ct);
            clock.AdvanceTo(10);
            initialReply.Release();
            await parent.CompletionTask.WaitAsync(ct);

            clock.AdvanceTo(385);
            var child = await QueueContinuation(router, "round", ChildMessages(), ct);
            await child.CompletionTask.WaitAsync(ct);
            var match = Assert.Single(router.ReadPhysicalTimingPrediction().ToolReturns);
            Assert.Equal(ToolReturnOutcome.Returned, match.Outcome);
            Assert.Equal(TimeSpan.FromMilliseconds(375), match.Elapsed);

            var missingReply = backend.Plan(BufferedToolFinish);
            var missing = await QueueContinuation(router, "no-return", ParentMessage, ct);
            await missingReply.Entered.Task.WaitAsync(ct);
            clock.AdvanceTo(400);
            missingReply.Release();
            await missing.CompletionTask.WaitAsync(ct);
            clock.AdvanceTo(600_400);
            var censored = Assert.Single(router.ReadPhysicalTimingPrediction().ToolReturns, row => row.Outcome == ToolReturnOutcome.Censored);
            Assert.Equal(PhysicalTimingHistory.ToolReturnWindow, censored.Elapsed);
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact(Timeout = 20_000)]
    public async Task PhysicalTimingDoesNotAttachLaterSuccessToAFailedFirstForward()
    {
        using var bound = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var ct = bound.Token;
        var directory = Directory.CreateTempSubdirectory("air-measured-retry-");
        try
        {
            var clock = new ReadinessDeadlineTests.ManualClock();
            using var backend = new RetryTimingBackend { LoadedModels = ["model"], NCtx = 4_096, TotalSlots = 1 };
            var path = Path.Combine(directory.FullName, "measurements.json");
            await using var router = StartMeasuredRouter(path, clock, backend, new Provider());
            var first = await QueueContinuation(router, "request", ParentMessage, ct);
            await Assert.ThrowsAsync<RouterRequestException>(() => first.CompletionTask.WaitAsync(ct));
            clock.AdvanceTo(10);
            var second = await QueueContinuation(router, "request", ParentMessage, ct);
            await second.CompletionTask.WaitAsync(ct);

            var history = router.ReadPhysicalTimingPrediction();
            var transition = Assert.Single(history.Transitions);
            var failed = Assert.Single(history.UsefulWork, row => row.Transition == transition.Id);
            Assert.Equal(PhysicalTimingOutcome.Failed, failed.Outcome);
            Assert.False(failed.BufferedSemanticOutput);
            Assert.Null(failed.FirstPrefillProgress);
            Assert.Null(failed.FirstSemanticOutput);
            var successful = Assert.Single(history.UsefulWork, row => row.Transition is null);
            Assert.Equal(PhysicalTimingOutcome.Complete, successful.Outcome);
            Assert.True(successful.BufferedSemanticOutput);
        }
        finally { directory.Delete(recursive: true); }
    }

    private sealed class RetryTimingBackend : FakeEngineHandler
    {
        private int _attempts;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (request.Method != HttpMethod.Post) return base.SendAsync(request, ct);
            if (Interlocked.Increment(ref _attempts) == 1)
                return Task.FromException<HttpResponseMessage>(new HttpRequestException("fixture transport closed"));
            return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK)
            {
                Content = new StringContent("""{"model":"model","choices":[{"index":0,"message":{"content":"reply"}}]}"""),
            });
        }
    }

    private static RouterCore StartMeasuredRouter(string path, TimeProvider clock, FakeEngineHandler first, Provider firstProvider,
        FakeEngineHandler? second = null, Provider? secondProvider = null)
    {
        var definitions = new Dictionary<string, EngineDefinition>(StringComparer.Ordinal) { ["model"] = Definition("model", 12750) };
        if (second is not null) definitions.Add("alternate", Definition("alternate", 12751));
        var router = new RouterCore(new RouterConfig
        {
            Engines = definitions,
            Scheduler = new()
            {
                MaxInflightPerEngine = 1, MeasurementHistoryPath = path, MeasurementCompatibility = "fixture-compatible",
            },
            HttpHandlerFactory = definition => definition.Name == "model" ? first : second!,
        }, scheduler: null, events: null, clock, lifecycleFactory: definition =>
            definition.Name == "model" ? firstProvider : secondProvider!);
        router.Start();
        return router;

        static EngineDefinition Definition(string model, int port) => new()
        {
            Name = model, Endpoint = new Uri($"http://localhost:{port}/v1"),
            Lifecycle = EngineLifecycleKind.Docker, LifecycleOwner = EngineLifecycleOwner.Router,
            LifecycleGroup = "shared", Docker = new DockerLifecycleConfig { Image = "fixture", RouterId = "fixture" },
            Health = new HealthProbeDefinition { Path = "/props", IntervalMs = 3_600_000 },
            Catalog = new Dictionary<string, EngineModelDefinition> { [model] = new() { Name = model } },
            ResponseTimeoutMs = 0, ToolContinuationGraceMs = 0,
        };
    }
}
