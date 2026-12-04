namespace Arboreal.InferenceRouter.Tests;

public sealed class PhysicalTimingHistoryTests
{
    [Fact]
    public void FirstLivePrefillAndSemanticOutputHaveSeparateObservedTimes()
    {
        var clock = new TimingClock();
        var observer = new SemanticStreamObserver(clock, "model", 1, observeUsefulWork: true);
        clock.AdvanceTo(2);
        observer.ObserveRawByte();
        clock.AdvanceTo(5);
        observer.ObserveData("""{"choices":[],"prompt_progress":{"cache":15,"processed":15,"total":100,"time_ms":3}}"""u8);
        clock.AdvanceTo(11);
        observer.ObserveData("""{"choices":[],"prompt_progress":{"cache":15,"processed":25,"total":100,"time_ms":4}}"""u8);
        clock.AdvanceTo(24);
        Assert.True(observer.ObserveData("""{"model":"model","choices":[{"index":0,"delta":{"content":"reply"}}]}"""u8));
        clock.AdvanceTo(38);
        observer.ObserveData("""
            {"model":"model","choices":[{"index":0,"delta":{},"finish_reason":"stop"}],
             "timings":{"prompt_ms":8.5,"prompt_n":85,"cache_n":15},
             "usage":{"prompt_tokens":100,"completion_tokens":10,"prompt_tokens_details":{"cached_tokens":15}}}
            """u8);
        observer.ObserveData("[DONE]"u8);
        observer.End(StreamInputEnd.Eof);

        var (evidence, outcome) = observer.ReadUsefulWork();
        Assert.Equal(PhysicalTimingOutcome.Complete, outcome);
        Assert.Equal(TimeSpan.FromMilliseconds(11).Ticks, evidence.FirstPrefillAt);
        Assert.Equal(TimeSpan.FromMilliseconds(24).Ticks, evidence.FirstSemanticAt);
        Assert.Equal(TimeSpan.FromMilliseconds(8.5), evidence.Prefill);
        Assert.Equal(85, evidence.ProcessedPromptTokens);
        Assert.Equal(15, evidence.ReusedPromptTokens);
        Assert.Equal(10, evidence.OutputTokens);
    }

    [Fact]
    public void MissingOrIncompatiblePrefillAndCountersStayUnknown()
    {
        var clock = new TimingClock();
        var observer = new SemanticStreamObserver(clock, "model", 1, observeUsefulWork: true);
        clock.AdvanceTo(2);
        observer.ObserveRawByte();
        clock.AdvanceTo(9);
        observer.ObserveData("""
            {"model":"model","choices":[{"index":0,"delta":{"reasoning_content":"reason"}}]}
            """u8);
        clock.AdvanceTo(20);
        observer.ObserveData("""
            {"model":"model","choices":[{"index":0,"delta":{},"finish_reason":"stop"}],
             "timings":{"prompt_n":99},"usage":{"prompt_tokens":100,"completion_tokens":1,"prompt_tokens_details":{"cached_tokens":15}}}
            """u8);
        observer.End(StreamInputEnd.Eof);
        var (evidence, outcome) = observer.ReadUsefulWork();
        Assert.Equal(PhysicalTimingOutcome.Complete, outcome);
        Assert.Null(evidence.FirstPrefillAt);
        Assert.Null(evidence.Prefill);
        Assert.Null(evidence.ProcessedPromptTokens);
        Assert.Null(evidence.ReusedPromptTokens);
        Assert.Equal(TimeSpan.FromMilliseconds(9).Ticks, evidence.FirstSemanticAt);
    }

    [Fact]
    public async Task DelayForStreamCreditMarksBackpressure()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var delivery = new HttpStreamDelivery(1);
        var frames = System.Threading.Channels.Channel.CreateUnbounded<ReadOnlyMemory<byte>>();
        await delivery.PublishAsync(frames.Writer, "a"u8.ToArray(), timeout.Token);
        Assert.False(delivery.BackpressureObserved);
        var waiting = delivery.PublishAsync(frames.Writer, "b"u8.ToArray(), timeout.Token);
        Assert.False(waiting.IsCompleted);
        Assert.True(delivery.BackpressureObserved);
        delivery.Release(1);
        await waiting;
    }

    [Fact]
    public void InvalidMeasurementPathFailsBeforeConstructingEngines()
    {
        var constructed = false;
        var config = new RouterConfig
        {
            Scheduler = new() { MeasurementHistoryPath = "invalid\0name" },
            Engines = new Dictionary<string, EngineDefinition>
            {
                ["fixture"] = new() { Name = "fixture", Endpoint = new Uri("http://fixture.invalid/v1") },
            },
            HttpHandlerFactory = _ => { constructed = true; return new FakeEngineHandler(); },
        };
        var exception = Assert.Throws<RouterConfigException>(() => new RouterCore(config));
        Assert.Contains("scheduler.measurement_history_path", exception.Message, StringComparison.Ordinal);
        Assert.False(constructed);
    }

    [Fact]
    public async Task BoundedDurationsReloadWithOnlyCompatibleFreshEvidence()
    {
        var directory = Directory.CreateTempSubdirectory("air-measurements-");
        try
        {
            var path = Path.Combine(directory.FullName, "measurements.json");
            var clock = new TimingClock();
            var original = new PhysicalTimingHistory(path, "same", clock);
            var route = new PhysicalTimingRoute("group", "node", "model", "profile");
            var transition = new GroupTransitionTiming(Guid.NewGuid(), null, route, clock.GetUtcNow(),
                PhysicalTimingOutcome.Complete, null, null, 0, new(TimeSpan.FromMilliseconds(15), PhysicalTimingOutcome.Complete), true);
            var attempt = new SwitchAttemptId(Guid.NewGuid(), 17);
            original.AddTransition(transition, attempt, 1234567, "same");
            for (var i = 0; i < PhysicalTimingHistory.Limit + 5; i++)
                original.AddToolReturn(new(route, clock.GetUtcNow(), ToolReturnOutcome.Returned, TimeSpan.FromMilliseconds(i)), "same");
            original.AddToolReturn(new(route, clock.GetUtcNow(), ToolReturnOutcome.Censored, TimeSpan.FromMinutes(10)), "same");
            await original.CloseAsync();
            Assert.DoesNotContain("1234567", await File.ReadAllTextAsync(path), StringComparison.Ordinal);

            var compatible = new PhysicalTimingHistory(path, "same", clock);
            var retained = compatible.Snapshot();
            Assert.Equal(transition, Assert.Single(retained.Transitions));
            Assert.Equal(PhysicalTimingHistory.Limit, retained.ToolReturns.Length);
            Assert.Equal(6, retained.Coverage.ToolReturnEvictions);
            Assert.Equal(TimeSpan.FromMilliseconds(6), retained.ToolReturns[0].Elapsed);
            Assert.Equal(ToolReturnOutcome.Censored, retained.ToolReturns[^1].Outcome);
            Assert.Null(compatible.ClaimFirstForward(attempt, "same"));
            await compatible.CloseAsync();

            var incompatible = new PhysicalTimingHistory(path, "changed", clock);
            Assert.Empty(incompatible.Snapshot().Transitions);
            Assert.Empty(incompatible.Snapshot().ToolReturns);
            await incompatible.CloseAsync();

            clock.AdvanceTo(86_400_001);
            var stale = new PhysicalTimingHistory(path, "same", clock);
            Assert.Empty(stale.Snapshot().ToolReturns);
            await stale.CloseAsync();
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    public async Task UnrelatedExistingFileIsPreserved()
    {
        var directory = Directory.CreateTempSubdirectory("air-measurements-");
        try
        {
            var path = Path.Combine(directory.FullName, "config.toml");
            const string Original = "auto_switch = false";
            await File.WriteAllTextAsync(path, Original);
            var clock = new TimingClock();
            var retained = new PhysicalTimingHistory(path, "same", clock);
            retained.AddToolReturn(new(new("group", "engine", "model", null), clock.GetUtcNow(),
                ToolReturnOutcome.Returned, TimeSpan.Zero), "same");
            await retained.CloseAsync();
            Assert.True(retained.Snapshot().PersistenceError);
            Assert.Equal(Original, await File.ReadAllTextAsync(path));
        }
        finally { directory.Delete(recursive: true); }
    }

    private sealed class TimingClock : ReadinessDeadlineTests.ManualClock
    {
        public override DateTimeOffset GetUtcNow() => DateTimeOffset.UnixEpoch + TimeSpan.FromTicks(GetTimestamp());
    }
}
