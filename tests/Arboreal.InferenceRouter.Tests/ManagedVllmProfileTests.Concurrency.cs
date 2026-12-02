using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;

namespace Arboreal.InferenceRouter.Tests;

public sealed partial class ManagedVllmProfileTests
{
    [Fact(Timeout = 30_000)]
    public async Task ManualConcurrencyExpandsAnHttpGaugeResidentForTheOrdinaryContextHeader()
    {
        using var bound = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ct = bound.Token;
        var directory = Directory.CreateTempSubdirectory("air-concurrency-http-gauges-");
        try
        {
            const string token = "offline-fixture-bearer";
            using var fixture = new Fixture(adopt: true, concurrencyIncumbent: "wide", httpGauges: true);
            await using var app = await fixture.StartHttpAsync(Path.Combine(directory.FullName, "router.toml"), token, ct);
            using var http = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
            http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
            var router = app.Services.GetRequiredService<RouterCore>();
            var engine = router.Engines["strata"];
            using var opening = Completion("startup");
            opening.Headers.Add("X-Inference-Profile", "wide");
            using var first = await http.SendAsync(opening, ct);
            first.EnsureSuccessStatusCode();
            await ConfigReloadWireTests.WaitUntilAsync(() => engine.Inflight == 0, ct);
            Assert.Equal(1_048_576, engine.ActiveContextWindow);
            Assert.Equal(2, engine.ActiveSlots);
            Assert.Empty(fixture.Writes);

            using var selected = await http.GetAsync("/admin/concurrency", ct);
            selected.EnsureSuccessStatusCode();
            using var preference = new HttpRequestMessage(HttpMethod.Put, "/admin/concurrency?host=router&engine=strata");
            preference.Headers.IfMatch.Add(selected.Headers.ETag!);
            preference.Content = new StringContent("""{"target":100000}""", Encoding.UTF8, "application/json");
            using var set = await http.SendAsync(preference, ct);
            set.EnsureSuccessStatusCode();
            using (var snapshot = JsonDocument.Parse(await set.Content.ReadAsStringAsync(ct)))
                Assert.Equal("at_context_limit", snapshot.RootElement.GetProperty("State").GetString());

            using var headerless = Completion("same prompt");
            using var unchanged = await http.SendAsync(headerless, ct);
            unchanged.EnsureSuccessStatusCode();
            Assert.Equal(1_048_576, engine.ActiveContextWindow);
            Assert.Equal(2, engine.ActiveSlots);
            Assert.Empty(fixture.Writes);

            var lanesAtSend = 0;
            fixture.App.BeforeCompletionForTests = (_, _) =>
            {
                lanesAtSend = fixture.App.ObservedHttpLanes;
                return Task.CompletedTask;
            };
            using var lowerFloor = Completion("same prompt");
            lowerFloor.Headers.Add("X-Inference-Required-Context", "262144");
            using var result = await http.SendAsync(lowerFloor, ct);
            result.EnsureSuccessStatusCode();
            Assert.Equal(262_144, engine.ActiveContextWindow);
            Assert.Equal(4, engine.ActiveSlots);
            Assert.Equal(4, lanesAtSend);
            Assert.False(engine.Definition.Docker!.UsesVllmArgv);
            Assert.Equal(0, fixture.CmdlineOpens);
            Assert.Equal(3, fixture.Writes.Count);
            Assert.Equal(3, fixture.App.CompletionCalls);
            Assert.Equal(100_000, router.ReadConcurrency("router", "strata").Snapshot!.Desired);
        }
        finally { directory.Delete(recursive: true); }

        static HttpRequestMessage Completion(string message) => new(HttpMethod.Post, "/v1/chat/completions")
        {
            Content = new StringContent($$"""{"model":"{{Model}}","messages":[{"role":"user","content":"{{message}}"}],"stream":false}""",
                Encoding.UTF8, "application/json"),
        };
    }

    [Theory(Timeout = 30_000)]
    [InlineData("one", 262144, 1)]
    [InlineData("wide", 1048576, 2)]
    public async Task ManualConcurrencyExpandsOnlyAfterTheOriginalRequestRetires(
        string incumbent, int initialContext, int initialLanes)
    {
        using var bound = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ct = bound.Token;
        var directory = Directory.CreateTempSubdirectory("air-concurrency-native-");
        try
        {
            using var fixture = new Fixture(adopt: true, concurrencyIncumbent: incumbent);
            var store = AdmissionConcurrency.Open(Path.Combine(directory.FullName, "targets.json"));
            await using var router = fixture.Start(concurrency: store);
            var engine = router.Engines["strata"];
            var initial = await EnqueueWithContextAsync(router, "adopt", initialContext, incumbent);
            await initial.CompletionTask.WaitAsync(ct);
            await ConfigReloadWireTests.WaitUntilAsync(() => engine.Inflight == 0, ct);
            Assert.Empty(fixture.Writes);

            var entered = ConfigReloadWireTests.Gate();
            var release = ConfigReloadWireTests.Gate();
            fixture.App.BeforeCompletionForTests = (message, token) =>
            {
                if (message != "first") return Task.CompletedTask;
                entered.TrySetResult();
                return release.Task.WaitAsync(token);
            };
            var first = await EnqueueWithContextAsync(router, "first", initialContext);
            await entered.Task.WaitAsync(ct);
            try
            {
                var read = router.ReadConcurrency(null, null);
                Assert.Equal(initialLanes, read.Snapshot!.PhysicalLanes);
                var set = router.ChangeConcurrency("router", "strata", read.Tag!, 100_000, ct);
                Assert.Equal(100_000, set.Snapshot!.Desired);
                Assert.Equal(initialLanes, set.Snapshot.Effective);
                Assert.Equal(incumbent == "wide" ? "at_context_limit" : "pending_drain", set.Snapshot.State);
                Assert.Empty(fixture.Writes);
                Assert.False(first.CompletionTask.IsCompleted);

                var following = await EnqueueWithContextAsync(router, "following", 262_144);
                await ConfigReloadWireTests.WaitUntilAsync(
                    () => router.ReadConcurrency("router", "strata").Snapshot?.State == "pending_drain", ct);
                Assert.Equal(initialContext, engine.ActiveContextWindow);
                Assert.Empty(fixture.Writes);
                Assert.False(following.CompletionTask.IsCompleted);
                Assert.Equal(2, fixture.App.CompletionCalls);

                release.TrySetResult();
                await first.CompletionTask.WaitAsync(ct);
                await following.CompletionTask.WaitAsync(ct);
                Assert.Equal(TicketState.Completed, first.State);
                Assert.Equal(TicketState.Completed, following.State);
                Assert.Equal(262_144, engine.ActiveContextWindow);
                Assert.Equal(4, engine.ActiveSlots);
                Assert.Equal("four", engine.Capability.NativeWatch?.Launch.Profile);
                Assert.Contains("RECIPE=four", fixture.LastCreate, StringComparison.Ordinal);
                Assert.Equal(3, fixture.Writes.Count);
                var final = router.ReadConcurrency("router", "strata").Snapshot!;
                Assert.Equal(100_000, final.Desired);
                Assert.Equal(4, final.Effective);
                Assert.Equal(4, final.AttainableLanes);
                Assert.Equal("at_context_limit", final.State);
            }
            finally { release.TrySetResult(); }
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact(Timeout = 30_000)]
    public async Task ManualConcurrencyClearSupersedesADrainBeforeDockerMutation()
    {
        using var bound = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ct = bound.Token;
        var directory = Directory.CreateTempSubdirectory("air-concurrency-cancel-");
        try
        {
            using var fixture = new Fixture(adopt: true, concurrencyIncumbent: "one");
            var store = AdmissionConcurrency.Open(Path.Combine(directory.FullName, "targets.json"));
            await using var router = fixture.Start(concurrency: store);
            var initial = await EnqueueWithContextAsync(router, "adopt", 262_144, "one");
            await initial.CompletionTask.WaitAsync(ct);
            var entered = ConfigReloadWireTests.Gate();
            var release = ConfigReloadWireTests.Gate();
            fixture.App.BeforeCompletionForTests = (_, token) =>
            {
                entered.TrySetResult();
                return release.Task.WaitAsync(token);
            };
            var first = await EnqueueWithContextAsync(router, "first", 262_144);
            await entered.Task.WaitAsync(ct);
            try
            {
                var read = router.ReadConcurrency(null, null);
                var set = router.ChangeConcurrency("router", "strata", read.Tag!, 4, ct);
                Assert.Equal("pending_drain", set.Snapshot!.State);
                var clear = router.ChangeConcurrency("router", "strata", set.Tag!, null, ct);
                Assert.Equal("default", clear.Snapshot!.State);
                Assert.False(first.CompletionTask.IsCompleted);

                release.TrySetResult();
                await first.CompletionTask.WaitAsync(ct);
                var next = await EnqueueWithContextAsync(router, "next request", 262_144);
                await next.CompletionTask.WaitAsync(ct);
                Assert.Empty(fixture.Writes);
                Assert.Equal(1, router.Engines["strata"].ActiveSlots);
            }
            finally { release.TrySetResult(); }
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact(Timeout = 30_000)]
    public async Task ManualConcurrencyDrainDeadlineReopensTheQueueWithoutStoppingTheResident()
    {
        using var bound = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ct = bound.Token;
        var directory = Directory.CreateTempSubdirectory("air-concurrency-deadline-");
        try
        {
            using var fixture = new Fixture(adopt: true, concurrencyIncumbent: "one");
            var store = AdmissionConcurrency.Open(Path.Combine(directory.FullName, "targets.json"));
            var clock = new DrainClock();
            await using var router = fixture.Start(concurrency: store, routerClock: clock);
            var initial = await EnqueueWithContextAsync(router, "adopt", 262_144, "one");
            await initial.CompletionTask.WaitAsync(ct);
            var entered = ConfigReloadWireTests.Gate();
            var release = ConfigReloadWireTests.Gate();
            fixture.App.BeforeCompletionForTests = (message, token) =>
            {
                if (message != "held") return Task.CompletedTask;
                entered.TrySetResult();
                return release.Task.WaitAsync(token);
            };
            var first = await EnqueueWithContextAsync(router, "held", 262_144);
            await entered.Task.WaitAsync(ct);
            try
            {
                var read = router.ReadConcurrency(null, null);
                var set = router.ChangeConcurrency("router", "strata", read.Tag!, 4, ct);
                Assert.Equal("pending_drain", set.Snapshot!.State);
                var next = await EnqueueWithContextAsync(router, "next", 262_144);
                await ConfigReloadWireTests.WaitUntilAsync(() => clock.HasTimerAt(TimeSpan.FromSeconds(30).Ticks), ct);

                clock.AdvanceTo(30_001);
                await ConfigReloadWireTests.WaitUntilAsync(
                    () => router.ReadConcurrency("router", "strata").Snapshot?.State == "drain_timed_out", ct);
                Assert.Empty(fixture.Writes);
                Assert.False(first.CompletionTask.IsCompleted);
                release.TrySetResult();
                await Task.WhenAll(first.CompletionTask, next.CompletionTask).WaitAsync(ct);
                Assert.Empty(fixture.Writes);
                Assert.Equal(1, router.Engines["strata"].ActiveSlots);
                Assert.Equal(4, router.ReadConcurrency("router", "strata").Snapshot!.Desired);
            }
            finally { release.TrySetResult(); }
        }
        finally { directory.Delete(recursive: true); }
    }

    [Theory(Timeout = 30_000)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ManualConcurrencyIdleRestartRequiresTheRecordedNativeIncarnation(bool changeIncarnation)
    {
        using var bound = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ct = bound.Token;
        var directory = Directory.CreateTempSubdirectory("air-concurrency-idle-restart-");
        var path = Path.Combine(directory.FullName, "targets.json");
        try
        {
            using var fixture = new Fixture(adopt: true, concurrencyIncumbent: "one");
            var clock = new DrainClock();
            await using (var first = fixture.Start(concurrency: AdmissionConcurrency.Open(path), routerClock: clock))
            {
                var initial = await EnqueueWithContextAsync(first, "adopt", 262_144, "one");
                await initial.CompletionTask.WaitAsync(ct);
                var entered = ConfigReloadWireTests.Gate();
                var release = ConfigReloadWireTests.Gate();
                fixture.App.BeforeCompletionForTests = (_, token) =>
                {
                    entered.TrySetResult();
                    return release.Task.WaitAsync(token);
                };
                var held = await EnqueueWithContextAsync(first, "held", 262_144);
                await entered.Task.WaitAsync(ct);
                try
                {
                    var state = first.ReadConcurrency(null, null);
                    Assert.Equal("pending_drain", first.ChangeConcurrency("router", "strata", state.Tag!, 4, ct).Snapshot!.State);
                    await ConfigReloadWireTests.WaitUntilAsync(() => clock.HasTimerAt(TimeSpan.FromSeconds(30).Ticks), ct);
                    clock.AdvanceTo(30_001);
                    await ConfigReloadWireTests.WaitUntilAsync(
                        () => first.ReadConcurrency(null, null).Snapshot?.State == "drain_timed_out", ct);
                    Assert.Empty(fixture.Writes);
                }
                finally { release.TrySetResult(); }
                await held.CompletionTask.WaitAsync(ct);
                var firstEngine = first.Engines["strata"];
                await ConfigReloadWireTests.WaitUntilAsync(
                    () => firstEngine.Inflight == 0 && firstEngine.InferenceUses == 0 && first.LocalGroup("strata")!.IsIdle, ct);
            }
            Assert.True(new FileInfo(path + ".idle").Length > 0);
            var inspectionStarted = ConfigReloadWireTests.Gate();
            var releaseInspection = ConfigReloadWireTests.Gate();
            fixture.BeforeInspectForTests = token =>
            {
                inspectionStarted.TrySetResult();
                return releaseInspection.Task.WaitAsync(token);
            };

            await using var second = fixture.Start(concurrency: AdmissionConcurrency.Open(path));
            try
            {
                await inspectionStarted.Task.WaitAsync(ct);
                Assert.Equal(0, new FileInfo(path + ".idle").Length);
                Assert.Equal(RouterCore.ConcurrencyStatus.IdleUnverified, second.ReadConcurrency("router", "strata").Status);
                Assert.Empty(fixture.Writes);
                Assert.Equal(2, fixture.App.CompletionCalls);
                if (changeIncarnation) fixture.ChangeGenerationAtInspect = 0;
            }
            finally { releaseInspection.TrySetResult(); }

            if (changeIncarnation)
            {
                var ordinary = await EnqueueWithContextAsync(second, "new generation", 262_144, "one");
                await ordinary.CompletionTask.WaitAsync(ct);
                Assert.Equal(TicketState.Completed, ordinary.State);
                Assert.Equal("idle_unverified", second.ReadConcurrency(null, null).Snapshot!.State);
                Assert.Empty(fixture.Writes);
                return;
            }

            await ConfigReloadWireTests.WaitUntilAsync(
                () => second.ReadConcurrency(null, null).Snapshot is { State: "verified_active", PhysicalLanes: 4 }, ct);
            Assert.Equal(3, fixture.Writes.Count);
            Assert.Equal(2, fixture.App.CompletionCalls);
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact(Timeout = 30_000)]
    public async Task ManualConcurrencyWithoutAnIdleReceiptCanServeWithoutResizingTheReusedIncumbent()
    {
        using var bound = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ct = bound.Token;
        var directory = Directory.CreateTempSubdirectory("air-concurrency-unknown-restart-");
        var path = Path.Combine(directory.FullName, "targets.json");
        try
        {
            using var fixture = new Fixture(adopt: true, concurrencyIncumbent: "one");
            var saved = AdmissionConcurrency.Open(path);
            using (var edit = saved.Stage(new("router", "strata", Model), 4)) saved.Commit(edit);
            var inspectionStarted = ConfigReloadWireTests.Gate();
            var releaseInspection = ConfigReloadWireTests.Gate();
            fixture.BeforeInspectForTests = token =>
            {
                inspectionStarted.TrySetResult();
                return releaseInspection.Task.WaitAsync(token);
            };
            await using (var router = fixture.Start(concurrency: AdmissionConcurrency.Open(path)))
            {
                var ordinary = await EnqueueWithContextAsync(router, "ordinary", 262_144);
                try
                {
                    await inspectionStarted.Task.WaitAsync(ct);
                    // Select the fixture's managed resident while the other engine can publish startup health.
                    var pending = router.ReadConcurrency("router", "strata");
                    Assert.Equal(RouterCore.ConcurrencyStatus.IdleUnverified, pending.Status);
                    Assert.Null(pending.Snapshot);
                    Assert.Null(pending.Tag);
                    Assert.Equal(0, fixture.App.CompletionCalls);
                    Assert.Empty(fixture.Writes);
                }
                finally { releaseInspection.TrySetResult(); }

                await ordinary.CompletionTask.WaitAsync(ct);
                Assert.Equal(TicketState.Completed, ordinary.State);
                var engine = router.Engines["strata"];
                await ConfigReloadWireTests.WaitUntilAsync(
                    () => engine.Inflight == 0 && engine.InferenceUses == 0 && router.LocalGroup("strata")!.IsIdle, ct);
                var verified = router.ReadConcurrency("router", "strata");
                Assert.Equal(RouterCore.ConcurrencyStatus.Ready, verified.Status);
                Assert.NotNull(verified.Tag);
                var snapshot = Assert.IsType<AdmissionConcurrencySnapshot>(verified.Snapshot);
                Assert.Equal("idle_unverified", snapshot.State);
                Assert.Equal(4, snapshot.Desired);
                Assert.Equal(1, snapshot.Effective);
                Assert.Equal(1, snapshot.PhysicalLanes);
                Assert.Equal(1, engine.ActiveSlots);
                Assert.Equal(1, fixture.App.CompletionCalls);
                Assert.Empty(fixture.Writes);
            }
            Assert.False(File.Exists(path + ".idle"));
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact(Timeout = 30_000)]
    public async Task ManualConcurrencyKeepsALargerPinnedAliasOnItsOriginalRecipe()
    {
        using var bound = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ct = bound.Token;
        var directory = Directory.CreateTempSubdirectory("air-concurrency-alias-");
        try
        {
            using var fixture = new Fixture(adopt: true, concurrencyIncumbent: "wide");
            var store = AdmissionConcurrency.Open(Path.Combine(directory.FullName, "targets.json"));
            await using var router = fixture.Start(concurrency: store);
            await (await EnqueueWithContextAsync(router, "opening", 1_048_576, "wide")).CompletionTask.WaitAsync(ct);

            var releaseA = ConfigReloadWireTests.Gate();
            var releaseB = ConfigReloadWireTests.Gate();
            var aliasGate = ConfigReloadWireTests.Gate();
            var aliasSent = ConfigReloadWireTests.Gate();
            var activeSent = ConfigReloadWireTests.Gate();
            var activeCalls = 0;
            fixture.App.BeforeCompletionForTests = (message, token) =>
            {
                if (message == "alias")
                {
                    aliasSent.TrySetResult();
                    return aliasGate.Task.WaitAsync(token);
                }
                if (!message.StartsWith("active", StringComparison.Ordinal)) return Task.CompletedTask;
                if (Interlocked.Increment(ref activeCalls) == 2) activeSent.TrySetResult();
                return (message == "active A" ? releaseA.Task : releaseB.Task).WaitAsync(token);
            };
            var activeA = await EnqueueWithContextAsync(router, "active A", 1_048_576);
            var activeB = await EnqueueWithContextAsync(router, "active B", 1_048_576);
            await activeSent.Task.WaitAsync(ct);
            try
            {
                var before = router.ReadConcurrency(null, null);
                Assert.Equal("at_context_limit", router.ChangeConcurrency("router", "strata", before.Tag!, 100_000, ct).Snapshot!.State);
                var pinned = await EnqueueWithContextAsync(router, "alias", 1_048_576, "wide", "fixture-alias");
                var smaller = await EnqueueWithContextAsync(router, "smaller", 262_144);
                Assert.Equal(Model, pinned.Model);
                Assert.Equal("at_context_limit", router.ReadConcurrency(null, null).Snapshot!.State);
                releaseA.TrySetResult();
                await aliasSent.Task.WaitAsync(ct);
                Assert.Equal(1_048_576, router.Engines["strata"].ActiveContextWindow);
                Assert.Empty(fixture.Writes);
                Assert.False(smaller.CompletionTask.IsCompleted);
                aliasGate.TrySetResult();
                releaseB.TrySetResult();

                await Task.WhenAll(activeA.CompletionTask, activeB.CompletionTask, pinned.CompletionTask, smaller.CompletionTask).WaitAsync(ct);
                Assert.Equal(TicketState.Completed, pinned.State);
                Assert.Equal(TicketState.Completed, smaller.State);
            }
            finally
            {
                releaseA.TrySetResult();
                releaseB.TrySetResult();
                aliasGate.TrySetResult();
            }
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact(Timeout = 30_000)]
    public async Task ManualConcurrencyNeverPublishesExtraLanesWhenTheReplacementDisagrees()
    {
        using var bound = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ct = bound.Token;
        var directory = Directory.CreateTempSubdirectory("air-concurrency-mismatch-");
        try
        {
            using var fixture = new Fixture(adopt: true, concurrencyIncumbent: "one") { ConcurrencySlotMismatch = true };
            var store = AdmissionConcurrency.Open(Path.Combine(directory.FullName, "targets.json"));
            await using var router = fixture.Start(concurrency: store);
            var initial = await EnqueueWithContextAsync(router, "adopt", 262_144, "one");
            await initial.CompletionTask.WaitAsync(ct);
            var engine = router.Engines["strata"];
            await ConfigReloadWireTests.WaitUntilAsync(() => engine.Inflight == 0, ct);
            var read = router.ReadConcurrency(null, null);
            var set = router.ChangeConcurrency("router", "strata", read.Tag!, 4, ct);
            Assert.Equal(1, set.Snapshot!.Effective);
            await ConfigReloadWireTests.WaitUntilAsync(() => !engine.Switching && router.Events.Replay(0)
                .Any(item => item.Kind == "engine.switch_failed" && item.Model == Model), ct);
            Assert.Equal(3, fixture.Writes.Count);
            Assert.Equal(1, fixture.App.CompletionCalls);
            Assert.Equal(0, engine.ActiveSlots);
            Assert.Equal(RouterCore.ConcurrencyStatus.Unavailable, router.ReadConcurrency("router", "strata").Status);
            Assert.Equal(4, store.Desired(new("router", "strata", Model)));
        }
        finally { directory.Delete(recursive: true); }
    }

    private sealed class DrainClock : ReadinessDeadlineTests.ManualClock
    {
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period) =>
            period == Timeout.InfiniteTimeSpan ? base.CreateTimer(callback, state, dueTime, period) :
                TimeProvider.System.CreateTimer(callback, state, dueTime, period);
    }

    private static ValueTask<RouterTicket> EnqueueWithContextAsync(RouterCore router, string message, int context,
        string? profile = null, string? model = null) =>
        router.EnqueueAsync(message, new InferenceRequest
        {
            Model = model ?? Model,
            Stream = true,
            Options = new RouterRequestOptions { Profile = profile, RequiredContext = context },
            Body = System.Text.Encoding.UTF8.GetBytes($$"""{"messages":[{"role":"user","content":"{{message}}"}],"stream":true}"""),
        });
}
