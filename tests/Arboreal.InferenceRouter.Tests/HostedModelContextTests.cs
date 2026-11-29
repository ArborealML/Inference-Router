using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using Arboreal.InferenceRouter.Server;
using Microsoft.Extensions.DependencyInjection;

namespace Arboreal.InferenceRouter.Tests;

public sealed class HostedModelContextTests
{
    private const string WideModel = "wide";
    private const string LargeRows = """
        {"data":[{"id":"wide","max_model_len":1048576},{"id":"short","max_model_len":32768}]}
        """;
    private const string Root = """
        default_model = "wide"
        auto_switch = true
        [scheduler]
        max_inflight_per_engine = 8
        """ + "\n";

    [Fact(Timeout = 20_000)]
    public async Task StreamsOnceUsingOnlyTheRequestedModelRowAndTreatsPreferredTierAsAdvisory()
    {
        using var bound = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var ct = bound.Token;
        string? forwardedBody = null;
        using var provider = new HostedHandler { CaptureCompletionBodyForTests = body => forwardedBody = body };
        var config = Config(Engine("host", rowPath: true, parallelism: null, tiers: true), _ => provider);
        await using var app = ServerApp.Build(["--urls", "http://127.0.0.1:0"], configOverride: config);
        await app.StartAsync(ct);
        using var http = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
        var router = app.Services.GetRequiredService<RouterCore>();
        Assert.True(await router.Engines["host"].ProbeHealthOnceAsync(ct));
        var capability = router.Engines["host"].Capability;
        Assert.Equal(0, capability.Serving.ContextWindow);
        Assert.Equal(1_048_576, capability.ModelContextWindows[WideModel]);
        Assert.Equal(32_768, capability.ModelContextWindows["short"]);

        using var stream = Request("wide-alias", "original", 262_144, stream: true);
        stream.Headers.Add("X-Inference-Preferred-Profile", "256k-8");
        using var served = await http.SendAsync(stream, ct);
        Assert.Equal(HttpStatusCode.OK, served.StatusCode);
        Assert.Contains("data: [DONE]", await served.Content.ReadAsStringAsync(ct), StringComparison.Ordinal);
        Assert.Equal("host", router.TryGetTicket(Ticket(served))?.Engine);
        Assert.Equal("Completed", router.TryGetTicket(Ticket(served))?.State);
        Assert.Equal("original", Assert.Single(provider.ExecutionOrder));
        Assert.NotNull(forwardedBody);
        using var forwarded = JsonDocument.Parse(forwardedBody);
        Assert.Equal(WideModel, forwarded.RootElement.GetProperty("model").GetString());

        using var small = Request("short", "too large for this model", 262_144);
        using var rejected = await http.SendAsync(small, ct);
        await AssertError(rejected, HttpStatusCode.BadRequest, "context_does_not_fit", ["short", "32768", "262144"], ct);
        using var over = Request(WideModel, "over the provider window", 1_048_577);
        using var tooLarge = await http.SendAsync(over, ct);
        await AssertError(tooLarge, HttpStatusCode.BadRequest, "context_does_not_fit", [WideModel, "1048576", "1048577"], ct);
        Assert.Equal(1, provider.CompletionCalls);
    }

    [Theory(Timeout = 20_000)]
    [InlineData(false, null, false)]
    [InlineData(false, null, true)]
    [InlineData(false, 2, false)]
    [InlineData(true, null, false)]
    public async Task UnusableHostedCapacityNamesTheMissingFieldsBeforeAnySend(bool rowPath, int? parallelism, bool stream)
    {
        using var bound = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var ct = bound.Token;
        using var provider = new HostedHandler();
        var declaration = Engine("host", rowPath, parallelism);
        var config = Config(declaration, _ => provider);
        if (rowPath)
        {
            var reload = RouterConfigLoader.LoadForReload(Root + declaration, "fixture.toml");
            Assert.Equal("max_model_len", reload.Config.Engines["host"].ModelsContextWindowPath);
            Assert.Null(reload.Config.Engines["host"].ConfiguredHostedParallelism);
        }
        await using var app = ServerApp.Build(["--urls", "http://127.0.0.1:0"], configOverride: config);
        await app.StartAsync(ct);
        using var http = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
        var router = app.Services.GetRequiredService<RouterCore>();
        Assert.True(await router.Engines["host"].ProbeHealthOnceAsync(ct));

        using var request = Request(WideModel, "missing inputs", 262_144, stream);
        using var response = await http.SendAsync(request, ct);
        string[] fields = rowPath ? [WideModel, "maximum parallelism", "capabilities.max_slots"] : parallelism is null
            ? [WideModel, "context window", "models_context_window_path", "maximum parallelism", "capabilities.max_slots"]
            : [WideModel, "context window", "models_context_window_path"];
        await AssertError(response, HttpStatusCode.Conflict, "hosted_capacity_unconfigured", fields, ct);
        Assert.Empty(router.GetStats().QueueDepths);
        Assert.Equal(0, provider.CompletionCalls);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(2)]
    public void JsonExternalRowDeclarationAllowsDiscoveryOrAPositiveSharedBound(int? limit)
    {
        var cap = limit is { } maximum ? FormattableString.Invariant($",\"capabilities\":{{\"max_slots\":{maximum}}}") : "";
        var json = $$"""
            {"engine":{"host":{"kind":"openai-compatible","lifecycle_owner":"external",
            "endpoint":"http://127.0.0.1:9/v1/","models_context_window_path":"max_model_len"{{cap}} } } }
            """;
        if (limit is null or > 0)
        {
            var config = RouterConfigLoader.Load(json, isJson: true);
            Assert.Equal(limit, config.Engines["host"].ConfiguredHostedParallelism);
        }
        else
        {
            var error = Assert.Throws<RouterConfigException>(() => RouterConfigLoader.Load(json, isJson: true));
            Assert.Contains("capabilities.max_slots", error.Message, StringComparison.Ordinal);
        }
    }

    [Theory(Timeout = 20_000)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task InvalidLegacyPreferenceFailsBeforeAnySend(bool bothHeaders)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var ct = deadline.Token;
        using var provider = new HostedHandler();
        var config = Config(Engine("host", rowPath: true, parallelism: 1, tiers: true), _ => provider);
        await using var app = ServerApp.Build(["--urls", "http://127.0.0.1:0"], configOverride: config);
        await app.StartAsync(ct);
        using var http = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
        using var request = Request(WideModel, "invalid legacy preference", 8192);
        request.Headers.Add("X-Inference-Preferred-Profile", bothHeaders ? "256k-8" : "256k-8,1m-1");
        if (bothHeaders) request.Headers.Add("X-Inference-Profile", "1m-1");
        using var response = await http.SendAsync(request, ct);
        await AssertError(response, HttpStatusCode.BadRequest, "invalid_profile", [], ct);
        Assert.Equal(0, provider.CompletionCalls);
        Assert.False(response.Headers.Contains("X-Inference-Ticket"));
    }

    [Fact(Timeout = 20_000)]
    public async Task DiscoveryOnlyRowsLeaveThePositiveNameBoundLegacyGaugeUsable()
    {
        using var bound = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var ct = bound.Token;
        using var provider = new HostedHandler
        {
            Rows = """{"data":[{"id":"wide","max_model_len":32768}]}""",
            NCtx = 262_144,
            TotalSlots = 1,
        };
        var config = Config(Engine("host", rowPath: true, parallelism: null), _ => provider);
        await using var app = ServerApp.Build(["--urls", "http://127.0.0.1:0"], configOverride: config);
        await app.StartAsync(ct);
        using var http = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
        var router = app.Services.GetRequiredService<RouterCore>();
        var runtime = router.Engines["host"];
        Assert.True(await runtime.ProbeHealthOnceAsync(ct));
        var observation = runtime.Capability;
        Assert.False(runtime.UsesHostedModelWindows);
        Assert.Equal(32_768, observation.ModelContextWindows[WideModel]);
        Assert.Equal(262_144, observation.Serving.WindowFor(WideModel));
        Assert.Equal(1, observation.Serving.TotalSlots);

        using var request = Request(WideModel, "legacy name-bound context", 262_144, stream: true);
        using var response = await http.SendAsync(request, ct);
        response.EnsureSuccessStatusCode();
        Assert.Contains("data: [DONE]", await response.Content.ReadAsStringAsync(ct), StringComparison.Ordinal);
        Assert.Equal("legacy name-bound context", Assert.Single(provider.ExecutionOrder));
        Assert.Equal(1, provider.CompletionCalls);
    }

    [Fact(Timeout = 20_000)]
    public async Task GoodAlternativeEnforcesOneSharedProviderSlotAndWakesTheQueuedOriginal()
    {
        using var bound = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var ct = bound.Token;
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var broken = new HostedHandler();
        using var good = new HostedHandler
        {
            HoldCompletions = true,
            AfterHeldCompletionEnteredForTests = () => entered.TrySetResult(),
        };
        var brokenDeclaration = Engine("broken", rowPath: true, parallelism: 1, tiers: true)
            .Replace("max_model_len", "incorrect_context_field", StringComparison.Ordinal);
        var config = Config(brokenDeclaration + Engine("good", rowPath: true, parallelism: 1, tiers: true),
            definition => definition.Name == "broken" ? broken : good);
        await using var app = ServerApp.Build(["--urls", "http://127.0.0.1:0"], configOverride: config);
        await app.StartAsync(ct);
        using var http = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
        var router = app.Services.GetRequiredService<RouterCore>();
        foreach (var engine in router.Engines.Values) Assert.True(await engine.ProbeHealthOnceAsync(ct));
        Assert.Contains(WideModel, router.Engines["broken"].Capability.MissingHostedWindows);

        using var held = Request(WideModel, "held", 262_144);
        var first = http.SendAsync(held, ct);
        try
        {
            await entered.Task.WaitAsync(ct);
            var queued = new TaskCompletionSource<RouterTicket>(TaskCreationOptions.RunContinuationsAsynchronously);
            router.BeforeEnqueueEligibilityForTests = ticket =>
            {
                if (ticket.Model == "short") queued.TrySetResult(ticket);
            };
            using var next = Request("short", "original while full", 32_768);
            var second = http.SendAsync(next, ct);
            var ticket = await queued.Task.WaitAsync(ct);
            Assert.Equal(TicketState.Queued, ticket.State);
            Assert.Equal(1, good.CompletionCalls);
            Assert.Equal(0, broken.CompletionCalls);
            good.ReleaseGate();
            using var firstResponse = await first;
            using var secondResponse = await second;
            firstResponse.EnsureSuccessStatusCode();
            secondResponse.EnsureSuccessStatusCode();
            Assert.Equal(ticket.Id, Ticket(secondResponse));
            Assert.Equal("good", router.TryGetTicket(ticket.Id)?.Engine);
            Assert.Equal(["held", "original while full"], good.ExecutionOrder);
            Assert.Equal(0, broken.CompletionCalls);
        }
        finally { good.ReleaseGate(); }
    }

    [Theory(Timeout = 20_000)]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    public async Task UnobservedAlternateCanServeAnOffCatalogModelOnlyWithAnEndpointCap(bool endpointCap, bool undersizedLegacy)
    {
        using var bound = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var ct = bound.Token;
        var fetching = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var publish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var broken = new HostedHandler();
        if (undersizedLegacy)
        {
            broken.Rows = """{"data":[{"id":"wide"}]}""";
            broken.NCtx = 32_768;
        }
        using var alternate = new HostedHandler
        {
            BeforeModels = async token =>
            {
                fetching.TrySetResult();
                await publish.Task.WaitAsync(token);
            },
        };
        var invalid = undersizedLegacy ? """
            [engine.broken]
            kind = "openai-compatible"
            endpoint = "http://127.0.0.1:9/v1/"
            remote = true
            [engine.broken.health_probe]
            interval_ms = 3600000
            [engine.broken.catalog.wide]
            serving = [{name="32k",max_context=32768,max_slots=1}]
            """ + "\n" : Engine("broken", rowPath: true, parallelism: 1)
            .Replace("max_model_len", "incorrect_context_field", StringComparison.Ordinal);
        var discovering = Engine("alternate", rowPath: true, parallelism: endpointCap ? 1 : null,
            tiers: true, models: ["short"]);
        var config = Config(invalid + discovering, definition => definition.Name == "broken" ? broken : alternate);
        await using var app = ServerApp.Build(["--urls", "http://127.0.0.1:0"], configOverride: config);
        await app.StartAsync(ct);
        using var http = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
        var router = app.Services.GetRequiredService<RouterCore>();
        try
        {
            await fetching.Task.WaitAsync(ct);
            Assert.True(await router.Engines["broken"].ProbeHealthOnceAsync(ct));
            var legacyCapability = router.Engines["broken"].Capability;
            if (undersizedLegacy) Assert.Equal(32_768, legacyCapability.Serving.WindowFor(WideModel));
            else Assert.Contains(WideModel, legacyCapability.MissingHostedWindows);
            var unseen = router.Engines["alternate"];
            Assert.False(unseen.Capability.Healthy);
            Assert.False(unseen.DeclaresModel(WideModel));
            Assert.True(unseen.DeclaresModel("short"));
            var admitted = new TaskCompletionSource<RouterTicket>(TaskCreationOptions.RunContinuationsAsynchronously);
            router.BeforeEnqueueEligibilityForTests = ticket => admitted.TrySetResult(ticket);

            using var request = Request(WideModel, "original during discovery", 262_144, stream: undersizedLegacy);
            var sent = http.SendAsync(request, ct);
            if (endpointCap)
            {
                Assert.Same(admitted.Task, await Task.WhenAny(admitted.Task, sent).WaitAsync(ct));
                var original = await admitted.Task;
                Assert.Equal(TicketState.Queued, original.State);
                Assert.Equal(0, alternate.CompletionCalls);
                publish.TrySetResult();
                using var response = await sent;
                response.EnsureSuccessStatusCode();
                Assert.Equal(original.Id, Ticket(response));
                Assert.Equal("alternate", router.TryGetTicket(original.Id)?.Engine);
                if (undersizedLegacy)
                    Assert.Contains("data: [DONE]", await response.Content.ReadAsStringAsync(ct), StringComparison.Ordinal);
                Assert.Equal("original during discovery", Assert.Single(alternate.ExecutionOrder));
            }
            else
            {
                using var response = await sent;
                await AssertError(response, HttpStatusCode.Conflict, "hosted_capacity_unconfigured", [WideModel], ct);
                Assert.False(admitted.Task.IsCompleted);
                Assert.Equal(0, alternate.CompletionCalls);
            }
            Assert.Equal(0, broken.CompletionCalls);
        }
        finally { publish.TrySetResult(); }
    }

    [Theory(Timeout = 20_000)]
    [InlineData("""{"data":[{"id":"short","max_model_len":1048576}]}""")]
    [InlineData("""{"data":[{"id":"wide","max_model_len":1048576},{"id":"WIDE","max_model_len":1048576}]}""")]
    [InlineData("""{"data":[{"id":"wide","max_model_len":1,"max_model_len":1048576}]}""")]
    public async Task MissingOrAmbiguousRowsWaitForFreshProofWithoutBorrowingAnotherModel(string unconfirmed)
    {
        using var bound = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var ct = bound.Token;
        using var provider = new HostedHandler { Rows = unconfirmed };
        var config = Config(Engine("host", rowPath: true, parallelism: 1), _ => provider);
        await using var app = ServerApp.Build(["--urls", "http://127.0.0.1:0"], configOverride: config);
        await app.StartAsync(ct);
        using var http = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
        var router = app.Services.GetRequiredService<RouterCore>();
        var engine = router.Engines["host"];
        Assert.True(await engine.ProbeHealthOnceAsync(ct));
        var admitted = new TaskCompletionSource<RouterTicket>(TaskCreationOptions.RunContinuationsAsynchronously);
        var parked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        router.BeforeEnqueueEligibilityForTests = ticket => admitted.TrySetResult(ticket);
        router.AfterDispatchParkForTests = _ =>
        {
            if (admitted.Task.IsCompletedSuccessfully &&
                router.TryGetTicket(admitted.Task.Result.Id)?.QueueDispatch?.Reason is "hosted_context_unavailable" or "engine_model_not_ready")
                parked.TrySetResult();
        };

        using var original = Request(WideModel, "wait for its own row", 262_144);
        var sent = http.SendAsync(original, ct);
        var queued = await admitted.Task.WaitAsync(ct);
        await parked.Task.WaitAsync(ct);
        Assert.Equal(TicketState.Queued, queued.State);
        Assert.Equal(0, provider.CompletionCalls);
        provider.Rows = LargeRows;
        Assert.True(await engine.ProbeHealthOnceAsync(ct));
        using var response = await sent;
        response.EnsureSuccessStatusCode();
        Assert.Equal(queued.Id, Ticket(response));
        Assert.Equal(1, provider.CompletionCalls);
    }

    [Fact(Timeout = 20_000)]
    public async Task FirstHealthyRowWithMissingFieldRefusesBeforeAnotherPoll()
    {
        using var bound = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var ct = bound.Token;
        using var provider = new HostedHandler();
        var declaration = Engine("host", rowPath: true, parallelism: 1)
            .Replace("max_model_len", "incorrect_context_field", StringComparison.Ordinal);
        var config = Config(declaration, _ => provider);
        await using var app = ServerApp.Build(["--urls", "http://127.0.0.1:0"], configPath: null, configOverride: config,
            streamClock: TimeProvider.System, startDispatcher: false);
        await app.StartAsync(ct);
        using var http = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
        var router = app.Services.GetRequiredService<RouterCore>();
        var engine = router.Engines["host"];
        Assert.Equal(0, engine.Capability.Version);
        Assert.True(await engine.ProbeHealthOnceAsync(ct));
        Assert.Equal(1, engine.Capability.Version);
        Assert.True(engine.Capability.Healthy);
        Assert.Contains(WideModel, engine.Capability.MissingHostedWindows);
        using var request = Request(WideModel, "wrong operator field", 262_144);
        using var response = await http.SendAsync(request, ct);
        await AssertError(response, HttpStatusCode.Conflict, "hosted_capacity_unconfigured",
            [WideModel, "models_context_window_path"], ct);
        Assert.Empty(router.GetStats().QueueDepths);
        Assert.Equal(0, provider.CompletionCalls);
    }

    [Fact(Timeout = 20_000)]
    public async Task FirstSendRefusesWhenTheSelectedModelWindowIsWithdrawnAfterTake()
    {
        using var bound = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var ct = bound.Token;
        using var provider = new HostedHandler();
        var config = Config(Engine("host", rowPath: true, parallelism: 1), _ => provider);
        await using var app = ServerApp.Build(["--urls", "http://127.0.0.1:0"], configOverride: config);
        await app.StartAsync(ct);
        using var http = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
        var router = app.Services.GetRequiredService<RouterCore>();
        var engine = router.Engines["host"];
        Assert.True(await engine.ProbeHealthOnceAsync(ct));
        engine.AfterForwardAdmissionForTests = async () =>
        {
            provider.Rows = """{"data":[{"id":"wide"},{"id":"short","max_model_len":1048576}]}""";
            Assert.True(await engine.ProbeHealthOnceAsync(ct));
        };
        using var request = Request(WideModel, "must not write", 262_144);
        using var response = await http.SendAsync(request, ct);
        await AssertError(response, HttpStatusCode.ServiceUnavailable, "hosted_context_unavailable", [WideModel], ct);
        Assert.Equal(1, engine.AdmissionClaims);
        Assert.Equal(0, provider.CompletionCalls);
    }

    private static HttpRequestMessage Request(string model, string marker, long tokens, bool stream = false)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/v1/chat/completions");
        request.Headers.Add("X-Inference-Thread", marker);
        request.Headers.Add("X-Inference-Required-Context", tokens.ToString(CultureInfo.InvariantCulture));
        request.Content = new StringContent(
            $$"""{"model":"{{model}}","messages":[{"role":"user","content":"{{marker}}"}],"stream":{{(stream ? "true" : "false")}}}""",
            Encoding.UTF8, "application/json");
        return request;
    }

    private static string Ticket(HttpResponseMessage response) =>
        Assert.Single(response.Headers.GetValues("X-Inference-Ticket"));

    private static async Task AssertError(HttpResponseMessage response, HttpStatusCode expected, string code,
        string[] diagnosticFields, CancellationToken ct)
    {
        Assert.Equal(expected, response.StatusCode);
        using var body = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(ct));
        var error = body.RootElement.GetProperty("error");
        Assert.Equal(code, error.GetProperty("code").GetString());
        var message = error.GetProperty("message").GetString();
        Assert.NotNull(message);
        foreach (var field in diagnosticFields) Assert.Contains(field, message, StringComparison.Ordinal);
        Assert.DoesNotContain("http:", message, StringComparison.Ordinal);
    }

    private static RouterConfig Config(string declarations, Func<EngineDefinition, HttpMessageHandler> factory)
    {
        var config = RouterConfigLoader.Load(Root + declarations);
        config.HttpHandlerFactory = factory;
        return config;
    }

    private static string Engine(string name, bool rowPath, int? parallelism, bool tiers = false, string[]? models = null)
    {
        var source = $$"""
            [engine.{{name}}]
            kind = "openai-compatible"
            remote = true
            endpoint = "http://127.0.0.1:9/v1/"
            models_endpoint = "/v1/models"
            """ + "\n";
        if (rowPath) source += "models_context_window_path = \"max_model_len\"\n";
        if (parallelism is { } limit) source += FormattableString.Invariant($"capabilities = {{ max_slots = {limit} }}\n");
        if (rowPath) source += $"[engine.{name}.health_probe]\ninterval_ms = 3600000\n";
        foreach (var model in models ?? [WideModel, "short"])
        {
            source += $"[engine.{name}.catalog.{model}]\n";
            if (model == WideModel && name != "broken") source += "aliases = [\"wide-alias\"]\n";
            if (tiers)
                source += """
                    default_profile = "256k-8"
                    serving = [{name="256k-8",max_context=262144,max_slots=8},{name="1m-1",max_context=1048576,max_slots=1}]
                    """ + "\n";
        }
        return source;
    }

    private sealed class HostedHandler : FakeEngineHandler
    {
        internal string Rows { get; set; } = LargeRows;
        internal Func<CancellationToken, Task>? BeforeModels { get; init; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (!request.RequestUri!.AbsolutePath.EndsWith("/models", StringComparison.Ordinal))
                return await base.SendAsync(request, cancellationToken);
            if (BeforeModels is { } beforeModels) await beforeModels(cancellationToken);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(Rows, Encoding.UTF8, "application/json"),
            };
        }
    }
}
