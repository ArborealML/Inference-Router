using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;

namespace Arboreal.InferenceRouter.Tests;

public sealed partial class ConfigReloadWireTests
{
    private const string ConcurrencyPath = "/admin/concurrency";

    [Fact(Timeout = 45_000)]
    public async Task ManualConcurrencyCliPersistsIndependentTargetsAndRefusesStaleOrFailedWrites()
    {
        using var bound = new CancellationTokenSource(TimeSpan.FromSeconds(35));
        var ct = bound.Token;
        var path = Path.Combine(_dir.FullName, "router.toml");
        var sidecar = path + ".concurrency.json";
        var credentialFile = Path.Combine(_dir.FullName, "credential");
        await File.WriteAllTextAsync(credentialFile, Token + "\n", ct);
        var topology = ConcurrencyEngine("a", "east", 9001, grouped: true) + ConcurrencyEngine("b", "west", 9002, grouped: true);
        await File.WriteAllTextAsync(path, Initial + topology, ct);
        var aSelector = ConcurrencyPath + "?host=east&engine=a";
        string staleTag;
        using (var a = new FakeEngineHandler { LoadedModels = ["a"], NCtx = 1024, TotalSlots = 4 })
        using (var b = new FakeEngineHandler { LoadedModels = ["b"], NCtx = 2048, TotalSlots = 3 })
        {
            var nativeA = new HeldNativeProvider(a);
            var nativeB = new HeldNativeProvider(b);
            await using var app = await StartAsync(path, def => def.Name == "a" ? a : b, ct, def => def.Name == "a" ? nativeA : nativeB);
            using var http = Client(app);
            await ProbeAllAsync(app.Services.GetRequiredService<RouterCore>(), ct);
            using var unauthenticated = await http.GetAsync(ConcurrencyPath, ct);
            await AssertErrorAsync(unauthenticated, HttpStatusCode.Unauthorized, "reload_unauthorized", ct);
            http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", Token);
            using var ambiguous = await http.GetAsync(ConcurrencyPath, ct);
            await AssertErrorAsync(ambiguous, HttpStatusCode.Conflict, "concurrency_ambiguous", ct);

            var original = await ReadConcurrencyAsync(http, aSelector, ct);
            using (var firstEdit = await WriteConcurrencyAsync(http, aSelector, original.Tag, "2", ct))
                firstEdit.EnsureSuccessStatusCode();
            var atTwo = await ReadConcurrencyAsync(http, aSelector, ct);
            using (var remove = new HttpRequestMessage(HttpMethod.Delete, aSelector))
            {
                remove.Headers.IfMatch.ParseAdd(atTwo.Tag);
                using var cleared = await http.SendAsync(remove, ct);
                cleared.EnsureSuccessStatusCode();
            }
            var before = await ReadConcurrencyAsync(http, aSelector, ct);
            Assert.Null(before.Desired);
            Assert.NotEqual(original.Tag, before.Tag);
            using (var aba = await WriteConcurrencyAsync(http, aSelector, original.Tag, "3", ct))
                await AssertErrorAsync(aba, HttpStatusCode.PreconditionFailed, "concurrency_stale", ct);

            var write = await CliCompletionProcessTests.RunCliAsync("concurrency",
                ["set", "100000", "--host", "east", "--server", app.Urls.Single(), "--token-file", credentialFile, "--json"], null, ct);
            Assert.Equal(0, write.ExitCode);
            Assert.Empty(write.Stderr);
            using (var json = JsonDocument.Parse(write.Stdout))
            {
                Assert.Equal(100_000, json.RootElement.GetProperty("Desired").GetInt32());
                Assert.Equal(4, json.RootElement.GetProperty("PhysicalLanes").GetInt32());
                Assert.Equal(4, json.RootElement.GetProperty("Effective").GetInt32());
                Assert.Equal("target_unavailable", json.RootElement.GetProperty("State").GetString());
            }
            using var stale = await WriteConcurrencyAsync(http, aSelector, before.Tag, "2", ct);
            await AssertErrorAsync(stale, HttpStatusCode.PreconditionFailed, "concurrency_stale", ct);

            var selected = await ReadConcurrencyAsync(http, aSelector, ct);
            staleTag = selected.Tag;
            using var malformed = await WriteConcurrencyAsync(http, aSelector, staleTag, "1.5", ct);
            await AssertErrorAsync(malformed, HttpStatusCode.BadRequest, "invalid_concurrency_request", ct);

            // Make atomic promotion fail after the router already loaded the good state.
            var saved = sidecar + ".saved";
            File.Move(sidecar, saved);
            Directory.CreateDirectory(sidecar);
            try
            {
                using var rejected = await WriteConcurrencyAsync(http, aSelector, staleTag, "2", ct);
                await AssertErrorAsync(rejected, HttpStatusCode.ServiceUnavailable, "concurrency_storage_failed", ct);
                Assert.Equal(selected, await ReadConcurrencyAsync(http, aSelector, ct));
                using var noChange = await WriteConcurrencyAsync(http, aSelector, staleTag, "100000", ct);
                noChange.EnsureSuccessStatusCode();
            }
            finally
            {
                Directory.Delete(sidecar);
                File.Move(saved, sidecar);
            }

            var west = await ReadConcurrencyAsync(http, ConcurrencyPath + "?host=west", ct);
            Assert.Null(west.Desired);
            var (reloadTag, _) = await ReadGenerationAsync(http, ct);
            var withAlias = topology.Replace("[engine.a.catalog.a]\n", "[engine.a.catalog.a]\naliases = [\"first\"]\n",
                StringComparison.Ordinal);
            await File.WriteAllTextAsync(path, Initial + withAlias, ct);
            using var reload = await ApplyAsync(http, reloadTag, ct);
            reload.EnsureSuccessStatusCode();
            var retained = await ReadConcurrencyAsync(http, aSelector, ct);
            Assert.Equal(selected.Desired, retained.Desired);
            Assert.NotEqual(staleTag, retained.Tag);
            Assert.Equal(0, nativeA.LaunchCount + nativeB.LaunchCount);
        }

        // A changed measured window does not change the model's durable key.
        using var replacement = new FakeEngineHandler { LoadedModels = ["a"], NCtx = 8192, TotalSlots = 2 };
        using var second = new FakeEngineHandler { LoadedModels = ["b"], NCtx = 2048, TotalSlots = 3 };
        await using var restart = await StartAsync(path, def => def.Name == "a" ? replacement : second, ct,
            def => new HeldNativeProvider(def.Name == "a" ? replacement : second));
        using var restartedHttp = Client(restart);
        restartedHttp.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", Token);
        await ProbeAllAsync(restart.Services.GetRequiredService<RouterCore>(), ct);
        var restored = await ReadConcurrencyAsync(restartedHttp, aSelector, ct);
        Assert.Equal(100_000, restored.Desired);
        Assert.Equal(8192, restored.Window);
        Assert.Equal(2, restored.Effective);
        using var fromOtherInstance = await WriteConcurrencyAsync(restartedHttp, aSelector, staleTag, "2", ct);
        await AssertErrorAsync(fromOtherInstance, HttpStatusCode.PreconditionFailed, "concurrency_stale", ct);

        var read = await CliCompletionProcessTests.RunCliAsync("concurrency",
            ["--engine", "a", "--server", restart.Urls.Single(), "--token-file", credentialFile], null, ct);
        Assert.Equal(0, read.ExitCode);
        Assert.Contains("observed physical lanes 2", Encoding.UTF8.GetString(read.Stdout), StringComparison.Ordinal);
        var clear = await CliCompletionProcessTests.RunCliAsync("concurrency",
            ["clear", "--engine", "a", "--server", restart.Urls.Single(), "--token-file", credentialFile, "--json"], null, ct);
        Assert.Equal(0, clear.ExitCode);
        Assert.Null((await ReadConcurrencyAsync(restartedHttp, aSelector, ct)).Desired);
        Assert.Equal("[]", await File.ReadAllTextAsync(sidecar, ct));
    }

    [Fact(Timeout = 30_000)]
    public async Task ManualConcurrencyCountsAReservedRequestAndWakesOnIncreaseWithoutACompletion()
    {
        using var bound = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ct = bound.Token;
        var path = Path.Combine(_dir.FullName, "router.toml");
        await File.WriteAllTextAsync(path, Initial + ConcurrencyEngine("a", "east", 9001), ct);
        using var engine = new FakeEngineHandler { LoadedModels = ["a"], NCtx = 1024, TotalSlots = 4, HoldCompletions = true };
        await using var app = await StartAsync(path, _ => engine, ct, _ => new HeldNativeProvider(engine));
        using var http = Client(app);
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", Token);
        var router = app.Services.GetRequiredService<RouterCore>();
        await ProbeAllAsync(router, ct);
        var reserved = Gate();
        var execute = Gate();
        router.BeforeSelectedExecutionForTests = ticket =>
        {
            if (ticket.ThreadId != "reserved") return;
            reserved.TrySetResult();
            execute.Task.GetAwaiter().GetResult();
        };
        var started = Gate();
        engine.AfterHeldCompletionEnteredForTests = () => started.TrySetResult();
        var first = await RequestAsync("reserved");
        try
        {
            await reserved.Task.WaitAsync(ct);
            Assert.Equal(1, router.Engines["a"].Inflight);
            Assert.Equal(0, engine.CompletionCalls);
            var selector = ConcurrencyPath + "?host=east&engine=a";
            var before = await ReadConcurrencyAsync(http, selector, ct);
            using var lower = await WriteConcurrencyAsync(http, selector, before.Tag, "1", ct);
            lower.EnsureSuccessStatusCode();
            var second = await RequestAsync("next");
            execute.TrySetResult();
            await started.Task.WaitAsync(ct);

            await WaitUntilAsync(() => router.TryGetTicket(second.Id)?.QueueWaitReason is not null, ct);
            Assert.Equal(1, engine.CompletionCalls);
            Assert.False(first.CompletionTask.IsCompleted);
            Assert.False(second.CompletionTask.IsCompleted);
            var current = await ReadConcurrencyAsync(http, selector, ct);
            using var increase = await WriteConcurrencyAsync(http, selector, current.Tag, "2", ct);
            increase.EnsureSuccessStatusCode();
            await WaitUntilAsync(() => engine.CompletionCalls == 2, ct);
            Assert.False(first.CompletionTask.IsCompleted);
            Assert.False(second.CompletionTask.IsCompleted);
            engine.ReleaseGate();
            await Task.WhenAll(first.CompletionTask, second.CompletionTask).WaitAsync(ct);
        }
        finally
        {
            execute.TrySetResult();
            engine.ReleaseGate();
        }

        ValueTask<RouterTicket> RequestAsync(string thread) => router.EnqueueAsync(thread, new InferenceRequest
        {
            Model = "a", Stream = false, Options = new(), Body = """{"prompt":"held"}"""u8.ToArray(),
        }, ct);
    }

    [Theory(Timeout = 30_000)]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ManualConcurrencyRefreshesQueueAdviceOnForwardStart(bool startBeforePublication)
    {
        using var bound = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ct = bound.Token;
        var path = Path.Combine(_dir.FullName, "router.toml");
        await File.WriteAllTextAsync(path, Initial + ConcurrencyEngine("a", "east", 9001) + """
            [engine.a.health_probe]
            interval_ms = 3600000
            """, ct);
        var firstStarted = Gate();
        var secondStarted = Gate();
        var finishFirst = Gate();
        var finishSecond = Gate();
        using var engine = new FakeEngineHandler { LoadedModels = ["a"], NCtx = 1024, TotalSlots = 4 };
        engine.BeforeCompletionForTests = (tag, token) =>
        {
            Assert.True(tag is "reserved" or "next", $"Unexpected backend request: {tag}");
            var (started, finish) = tag == "reserved" ? (firstStarted, finishFirst) : (secondStarted, finishSecond);
            started.TrySetResult();
            return finish.Task.WaitAsync(token);
        };
        await using var app = await StartAsync(path, _ => engine, ct, _ => new HeldNativeProvider(engine));
        using var http = Client(app);
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", Token);
        var router = app.Services.GetRequiredService<RouterCore>();
        await ProbeAllAsync(router, ct);
        var runtime = router.Engines["a"];
        var initialClaims = runtime.AdmissionClaims;
        var reserved = Gate();
        var releaseDispatcher = Gate();
        var allowForward = Gate();
        var captured = Gate();
        var allowPublication = Gate();
        var beforeStart = new TaskCompletionSource<(Task Wake, TicketSnapshot? Snapshot)>(TaskCreationOptions.RunContinuationsAsynchronously);
        var afterStart = new TaskCompletionSource<(TicketSnapshot? Snapshot, int PublicationAttempts)>(TaskCreationOptions.RunContinuationsAsynchronously);
        // Only the dispatcher touches these two variables.
        RouterTicket? observed = null;
        var publicationAttempts = 0;
        router.BeforeSelectedExecutionForTests = ticket =>
        {
            if (ticket.ThreadId != "reserved") return;
            reserved.TrySetResult();
            releaseDispatcher.Task.WaitAsync(ct).GetAwaiter().GetResult();
        };
        router.BeforeForwardAdmissionForTests = (ticket, token) =>
            ticket.ThreadId == "reserved" ? allowForward.Task.WaitAsync(token) : Task.CompletedTask;
        router.BeforeDispatchWaitPublicationForTests = ticket =>
        {
            if (ticket.ThreadId != "next") return;
            publicationAttempts++;
            if (observed is not null) return;
            observed = ticket;
            captured.TrySetResult();
            // The worker can acquire its forward use while this captured witness is held here.
            if (startBeforePublication) allowPublication.Task.WaitAsync(ct).GetAwaiter().GetResult();
        };
        router.AfterDispatchParkForTests = wake =>
        {
            if (observed is null) return;
            var snapshot = router.TryGetTicket(observed.Id);
            if (runtime.InferenceUses == 0)
                beforeStart.TrySetResult((wake, snapshot));
            else
                afterStart.TrySetResult((snapshot, publicationAttempts));
        };

        const string selector = ConcurrencyPath + "?host=east&engine=a";
        try
        {
            var first = await RequestAsync("reserved");
            await reserved.Task.WaitAsync(ct);
            Assert.Equal(initialClaims + 1, runtime.AdmissionClaims);
            Assert.Equal(1, runtime.Inflight);
            Assert.Equal(0, runtime.InferenceUses);
            Assert.Equal(0, engine.CompletionCalls);
            var initial = await ReadConcurrencyAsync(http, selector, ct);
            Assert.Equal(4, initial.Effective);
            using var lower = await WriteConcurrencyAsync(http, selector, initial.Tag, "1", ct);
            lower.EnsureSuccessStatusCode();
            var lowered = await ReadConcurrencyAsync(http, selector, ct);
            Assert.Equal(1, lowered.Effective);
            var second = await RequestAsync("next");
            releaseDispatcher.TrySetResult();
            await captured.Task.WaitAsync(ct);

            Task? parkedWake = null;
            long? originalObservationId = null;
            if (!startBeforePublication)
            {
                var parked = await beforeStart.Task.WaitAsync(ct);
                Assert.False(parked.Wake.IsCompleted);
                var original = RequireConcurrencyWait(parked.Snapshot);
                Assert.Equal(original.ObservationId, ReadWaitingEvent(second).ObservationId);
                parkedWake = parked.Wake;
                originalObservationId = original.ObservationId;
            }

            Assert.Equal(0, runtime.InferenceUses);
            allowForward.TrySetResult();
            await firstStarted.Task.WaitAsync(ct);
            Assert.Equal(1, runtime.InferenceUses);
            Assert.Equal(1, runtime.Inflight);
            Assert.Equal(1, engine.CompletionCalls);
            if (parkedWake is not null)
                Assert.True(parkedWake.IsCompleted, "Starting the forward left the dispatcher parked on the old witness.");
            allowPublication.TrySetResult();

            var refreshed = await afterStart.Task.WaitAsync(ct);
            var current = RequireConcurrencyWait(refreshed.Snapshot);
            Assert.True(refreshed.PublicationAttempts >= 2);
            Assert.Equal(current.ObservationId, ReadWaitingEvent(second).ObservationId);
            if (originalObservationId is { } id) Assert.Equal(id, current.ObservationId);
            Assert.Equal(initialClaims + 1, runtime.AdmissionClaims);
            Assert.Equal(1, runtime.Inflight);
            Assert.False(first.CompletionTask.IsCompleted);
            Assert.False(second.CompletionTask.IsCompleted);
            Assert.False(secondStarted.Task.IsCompleted);

            using var increase = await WriteConcurrencyAsync(http, selector, lowered.Tag, "2", ct);
            increase.EnsureSuccessStatusCode();
            Assert.Equal(2, (await ReadConcurrencyAsync(http, selector, ct)).Effective);
            await secondStarted.Task.WaitAsync(ct);
            Assert.Equal(2, engine.CompletionCalls);
            Assert.Equal(2, runtime.InferenceUses);
            Assert.Equal(2, runtime.Inflight);
            Assert.Equal(initialClaims + 2, runtime.AdmissionClaims);
            Assert.False(first.CompletionTask.IsCompleted);
            Assert.False(second.CompletionTask.IsCompleted);
            finishFirst.TrySetResult();
            await first.CompletionTask.WaitAsync(ct);
            finishSecond.TrySetResult();
            await second.CompletionTask.WaitAsync(ct);
        }
        finally
        {
            releaseDispatcher.TrySetResult();
            allowForward.TrySetResult();
            allowPublication.TrySetResult();
            finishFirst.TrySetResult();
            finishSecond.TrySetResult();
        }

        ValueTask<RouterTicket> RequestAsync(string thread) => router.EnqueueAsync(thread, new InferenceRequest
        {
            Model = "a", Options = new(),
            Body = Encoding.UTF8.GetBytes($$"""{"messages":[{"role":"user","content":"{{thread}}"}]}"""),
        }, ct);

        static QueueDispatchObservation RequireConcurrencyWait(TicketSnapshot? snapshot)
        {
            var waiting = Assert.IsType<TicketSnapshot>(snapshot);
            Assert.Equal(nameof(TicketState.Queued), waiting.State);
            Assert.Equal("engine_concurrency_limit", waiting.QueueWaitReason);
            Assert.Equal("a", waiting.QueueWaitScope);
            return Assert.IsType<QueueDispatchObservation>(waiting.QueueDispatch);
        }

        QueueDispatchObservation ReadWaitingEvent(RouterTicket ticket)
        {
            var waiting = Assert.Single(router.Events.Replay(0), row => row.TicketId == ticket.Id && row.Kind == "request.waiting");
            return Assert.IsType<QueueDispatchObservation>(waiting.QueueDispatch);
        }
    }

    private static string ConcurrencyEngine(string name, string host, int port, bool grouped = false) => FormattableString.Invariant($$"""

        [engine.{{name}}]
        kind = "openai-compatible"
        endpoint = "http://127.0.0.1:{{port}}/v1"
        lifecycle_owner = "router"
        lifecycle = "docker"
        {{(grouped ? $"lifecycle_group = \"{name}\"" : "")}}
        [engine.{{name}}.docker]
        image = "offline-image"
        router_id = "fixture"
        [engine.{{name}}.inventory]
        kind = "machine"
        id = "{{host}}"
        [engine.{{name}}.catalog.{{name}}]
        """) + "\n";

    private static async Task<(string Tag, int? Desired, int Effective, long Window)> ReadConcurrencyAsync(
        HttpClient client, string url, CancellationToken ct)
    {
        using var response = await client.GetAsync(url, ct);
        response.EnsureSuccessStatusCode();
        using var snapshot = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
        var root = snapshot.RootElement;
        var desired = root.GetProperty("Desired");
        return (response.Headers.ETag!.Tag, desired.ValueKind == JsonValueKind.Null ? null : desired.GetInt32(),
            root.GetProperty("Effective").GetInt32(), root.GetProperty("ContextWindow").GetInt64());
    }

    private static async Task<HttpResponseMessage> WriteConcurrencyAsync(
        HttpClient client, string url, string tag, string target, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Put, url);
        request.Headers.IfMatch.ParseAdd(tag);
        request.Content = new StringContent("{\"target\":" + target + "}", Encoding.UTF8, "application/json");
        return await client.SendAsync(request, ct);
    }
}
