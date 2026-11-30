using System.Collections.Concurrent;
using System.Collections.Frozen;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Arboreal.InferenceRouter.Server;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace Arboreal.InferenceRouter.Tests;

public sealed class NumericContextIngressTests
{
    internal const string Model = "fixture-model";
    internal const string TemplateDigest = "E37DF881BCEC5126CA8BBC26476FDD6360EFB73BD0701B568654EF919A2B0D74";
    internal const string Chat = """
        {"model":"alias", "messages":[{"role":"user","content":[{"type":"text","text":"Hello"}]}],
         "stream":false,"max_tokens":8192,"chat_template_kwargs":{"enable_thinking":false}}
        """;
    private const string NumericHeader = "X-Inference-Context";
    private const string Tools = """
        "tools":[{"type":"function","function":{"name":"example","parameters":{"type":"object","properties":{"input":{"type":"string"}}}}}],
        """;

    [Theory(Timeout = 20_000)]
    [InlineData(false, 33, true, false)]
    [InlineData(true, 302, true, false)]
    [InlineData(true, 90_104, true, false)]
    [InlineData(true, 90_105, false, false)]
    [InlineData(true, 90_104, true, true)]
    public async Task OrdinaryHttpFitsTheProjectedBodyAndPhysicalWindow(bool supportsTools, int count, bool accepted, bool shared)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = timeout.Token;
        using var backend = new MayaFixture { Count = count };
        var config = MakeConfig(backend, enrolled: true);
        if (shared)
        {
            var ordinary = RouterConfigLoader.Load(ConfigReloadWireTests.External("alternate", "other-variant"));
            config.Engines = config.Engines.Concat(ordinary.Engines).ToDictionary(StringComparer.Ordinal);
            config.LogicalModels = new[] { new LogicalModel("alias", [new("alternate", "other-variant"), new("maya", Model)]) }
                .ToFrozenDictionary(static definition => definition.Name, StringComparer.Ordinal);
        }
        await using var app = ServerApp.Build([], configPath: null, configOverride: config);
        await app.StartAsync(ct);
        using var transport = new SocketsHttpHandler { UseProxy = false };
        using var http = new HttpClient(transport, disposeHandler: false) { BaseAddress = new Uri(app.Urls.Single()) };
        var router = app.Services.GetRequiredService<RouterCore>();
        Assert.True(await router.Engines["maya"].ProbeHealthOnceAsync(ct));
        using var catalog = await http.GetAsync("/admin/catalog", ct);
        Assert.Equal("numeric-floor-v1", catalog.Headers.GetValues("X-Air-Context-Protocol").Single());
        Assert.Empty(backend.CountBodies);
        Assert.Empty(backend.InferenceBodies);
        var body = supportsTools ? Chat.Replace("\"stream\":false,", Tools + "\"stream\":false,", StringComparison.Ordinal) : Chat;
        using var request = Request(body, ["65536"]);
        using var response = await http.SendAsync(request, ct);
        var wire = await response.Content.ReadAsStringAsync(ct);
        Assert.Equal(accepted ? HttpStatusCode.OK : HttpStatusCode.BadRequest, response.StatusCode);
        var rendered = Assert.Single(backend.CountBodies);
        using var counted = JsonDocument.Parse(rendered);
        Assert.Equal(Model, counted.RootElement.GetProperty("model").GetString());
        Assert.Equal(supportsTools, counted.RootElement.TryGetProperty("tools", out _));
        if (!accepted)
        {
            Assert.Contains("context_does_not_fit", wire, StringComparison.Ordinal);
            Assert.Empty(backend.InferenceBodies);
            return;
        }
        Assert.Equal(rendered, Assert.Single(backend.InferenceBodies));
        var ticket = Assert.IsType<TicketSnapshot>(router.TryGetTicket(response.Headers.GetValues("X-Inference-Ticket").Single()));
        Assert.Equal(Math.Max(65_536L, count + 8192L + 8), ticket.RequiredContext);
        if (shared) Assert.Equal(Model, ticket.ModelVariant);
        Assert.Equal(98_304, ticket.AllocatedContext);
        Assert.Equal(1, ticket.PhysicalSlots);
        Assert.Equal(1, ticket.AdmissionTarget);
    }

    [Fact]
    public void ShippedLoaderRequiresExplicitMayaIdentityAndPrivateOrigin()
    {
        var text = $$"""
            [engine.maya]
            kind = "openai-compatible"
            endpoint = "http://127.0.0.1:9/v1"
            [engine.maya.catalog.fixture-model]
            [engine.maya.maya_context_fit]
            renderer = "deepseek-text-v1"
            model = "fixture-model"
            version = "fixture"
            template_sha256 = "{{TemplateDigest}}"
            context_reserve = 8
            """;
        var engine = RouterConfigLoader.Load(text).Engines["maya"];
        Assert.Equal(new MayaContextFitDefinition(MayaContextFit.Renderer, Model, "fixture", TemplateDigest, 8), engine.MayaContextFit);
        var native = text.Replace("deepseek-text-v1", "deepseek-native-v1", StringComparison.Ordinal);
        Assert.Equal(MayaContextFit.NativeRenderer, RouterConfigLoader.Load(native).Engines["maya"].MayaContextFit!.Renderer);
        Assert.Throws<RouterConfigException>(() => RouterConfigLoader.Load(native.Replace("context_reserve = 8",
            "context_reserve = 9", StringComparison.Ordinal)));
        Assert.Throws<RouterConfigException>(() => RouterConfigLoader.Load(text.Replace("127.0.0.1", "192.0.2.1", StringComparison.Ordinal)));
        Assert.Throws<RouterConfigException>(() => RouterConfigLoader.Load(text.Replace("deepseek-text-v1", "unproven", StringComparison.Ordinal)));
        var unlimited = text.Replace("kind = ", "response_timeout_ms = 0\nkind = ", StringComparison.Ordinal);
        var failure = Assert.Throws<RouterConfigException>(() => RouterConfigLoader.Load(unlimited));
        Assert.Contains("positive response_timeout_ms", failure.Message, StringComparison.Ordinal);
        Assert.Throws<RouterConfigException>(() => RouterConfigLoader.LoadForReload(unlimited, "router.toml"));
    }

    [Fact(Timeout = 20_000)]
    public async Task StreamFitRefusalEmitsOneTerminalWithoutSendingTheApplication()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = timeout.Token;
        using var backend = new MayaFixture { Count = 90_105 };
        await using var app = ServerApp.Build([], configPath: null, configOverride: MakeConfig(backend, enrolled: true));
        await app.StartAsync(ct);
        using var transport = new SocketsHttpHandler { UseProxy = false };
        using var http = new HttpClient(transport, disposeHandler: false) { BaseAddress = new Uri(app.Urls.Single()) };
        var router = app.Services.GetRequiredService<RouterCore>();
        Assert.True(await router.Engines["maya"].ProbeHealthOnceAsync(ct));
        using var request = Request(Chat.Replace("\"stream\":false", "\"stream\":true", StringComparison.Ordinal), ["65536"]);
        using var response = await http.SendAsync(request, ct);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var frames = (await response.Content.ReadAsStringAsync(ct)).Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Single(frames, line => line.Contains("context_does_not_fit", StringComparison.Ordinal));
        Assert.Equal("data: [DONE]", frames[^1]);
        Assert.Single(frames, line => line == "data: [DONE]");
        Assert.Single(backend.CountBodies);
        Assert.Empty(backend.InferenceBodies);
    }

    [Theory(Timeout = 20_000)]
    [InlineData("+65536", null, null)]
    [InlineData("065536", null, null)]
    [InlineData("65536", "65536", null)]
    [InlineData("9223372036854775808", null, null)]
    [InlineData("auto", null, null)]
    [InlineData("v2:0", null, null)]
    [InlineData("v2:065536", null, null)]
    [InlineData("v2:9223372036854775808", null, null)]
    [InlineData("v2:auto", "65536", null)]
    [InlineData("v2:auto", null, "X-Inference-Profile")]
    [InlineData("", null, null)]
    [InlineData("65536", null, "X-Inference-Profile")]
    [InlineData("65536", null, "X-Inference-Required-Context")]
    public async Task BadHeaderProducesNoCountOrApplicationRequest(string minimum, string? repeated, string? conflicting)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = timeout.Token;
        using var backend = new MayaFixture();
        await using var app = ServerApp.Build([], configPath: null, configOverride: MakeConfig(backend, enrolled: true));
        await app.StartAsync(ct);
        using var transport = new SocketsHttpHandler { UseProxy = false };
        using var http = new HttpClient(transport, disposeHandler: false) { BaseAddress = new Uri(app.Urls.Single()) };
        using var request = Request(Chat, repeated is null ? [minimum] : [minimum, repeated]);
        if (conflicting is not null) request.Headers.Add(conflicting, "1000");
        using var response = await http.SendAsync(request, ct);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains("invalid_context", await response.Content.ReadAsStringAsync(ct), StringComparison.Ordinal);
        Assert.Empty(backend.CountBodies);
        Assert.Empty(backend.InferenceBodies);
    }

    [Theory(Timeout = 20_000)]
    [InlineData("approximate", true, true)]
    [InlineData("renderer-change", true, true)]
    [InlineData("roster-change", true, true)]
    [InlineData("renderer", true, false)]
    [InlineData("enrollment", false, false)]
    [InlineData("unbounded", true, false)]
    public async Task RefusalDoesNotFallBackToTheLegacyPath(string condition, bool enrolled, bool counted)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = timeout.Token;
        using var backend = new MayaFixture { Condition = condition };
        await using var app = ServerApp.Build([], configPath: null, configOverride: MakeConfig(backend, enrolled, responseTimeout: condition == "unbounded" ? 0 : 600_000));
        await app.StartAsync(ct);
        using var transport = new SocketsHttpHandler { UseProxy = false };
        using var http = new HttpClient(transport, disposeHandler: false) { BaseAddress = new Uri(app.Urls.Single()) };
        var router = app.Services.GetRequiredService<RouterCore>();
        Assert.True(await router.Engines["maya"].ProbeHealthOnceAsync(ct));
        using var numeric = Request(Chat, ["65536"]);
        using var refusal = await http.SendAsync(numeric, ct);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, refusal.StatusCode);
        Assert.Contains("context_fit_unavailable", await refusal.Content.ReadAsStringAsync(ct), StringComparison.Ordinal);
        Assert.Equal(counted ? 1 : 0, backend.CountBodies.Count);
        Assert.Empty(backend.InferenceBodies);

        using var legacy = Request(Chat);
        legacy.Headers.Add("X-Inference-Required-Context", "65536");
        using var allowed = await http.SendAsync(legacy, ct);
        Assert.Equal(HttpStatusCode.OK, allowed.StatusCode);
        Assert.Single(backend.InferenceBodies);
        Assert.Equal(counted ? 1 : 0, backend.CountBodies.Count);
    }

    [Theory(Timeout = 20_000)]
    [InlineData("budget")]
    [InlineData("caller")]
    [InlineData("continues")]
    public async Task CountUsesTheConfiguredResponseBudgetAndCallerLifetime(string disposition)
    {
        using var time = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(time.Token);
        var ct = time.Token;
        using var backend = new MayaFixture { HoldCount = true };
        var clock = new ReadinessDeadlineTests.ManualClock();
        await using var router = new RouterCore(MakeConfig(backend, enrolled: true, responseTimeout: 30_000), events: new EventRing());
        router.ResponseTimeoutClockForTests = clock;
        router.Start();
        Assert.True(await router.Engines["maya"].ProbeHealthOnceAsync(ct));
        var request = new InferenceRequest {
            Body = Encoding.UTF8.GetBytes(Chat), Model = "alias", Options = new() { NumericContextMinimum = 65_536 },
        };
        var ticket = await router.EnqueueAsync("count-owner", request, caller.Token);
        await backend.CountEntered.Task.WaitAsync(ct);
        Assert.Equal(TimeSpan.FromSeconds(30).Ticks, clock.NextDue);
        clock.AdvanceTo(9000);
        Assert.False(ticket.CompletionTask.IsCompleted);
        Assert.Empty(backend.InferenceBodies);
        if (disposition == "continues")
        {
            backend.ReleaseCount.TrySetResult();
            await ticket.CompletionTask.WaitAsync(ct);
            Assert.Equal(Assert.Single(backend.CountBodies), Assert.Single(backend.InferenceBodies));
        }
        else
        {
            if (disposition == "caller") caller.Cancel();
            else clock.AdvanceTo(30_000);
            var failure = await Assert.ThrowsAsync<RouterRequestException>(() => ticket.CompletionTask.WaitAsync(ct));
            Assert.Equal(disposition == "caller" ? "cancelled" : "engine_timeout", failure.Code);
            await backend.CountCancelled.Task.WaitAsync(ct);
            Assert.Single(backend.CountBodies);
            Assert.Empty(backend.InferenceBodies);
        }
    }

    [Theory(Timeout = 20_000)]
    [InlineData(false, 0)]
    [InlineData(true, 0)]
    [InlineData(true, 4096)]
    public async Task CountReturningAtCutoffCannotSendEvenWithDelayedTimer(bool stream, int streamBuffer)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = timeout.Token;
        using var backend = new MayaFixture { HoldCount = true };
        var clock = new ReadinessDeadlineTests.ManualClock();
        await using var app = ServerApp.Build([], configPath: null,
            configOverride: MakeConfig(backend, enrolled: true, responseTimeout: 30_000, streamBuffer: streamBuffer));
        await app.StartAsync(ct);
        var router = app.Services.GetRequiredService<RouterCore>();
        router.ResponseTimeoutClockForTests = clock;
        Assert.True(await router.Engines["maya"].ProbeHealthOnceAsync(ct));
        using var transport = new SocketsHttpHandler { UseProxy = false };
        using var http = new HttpClient(transport, disposeHandler: false) { BaseAddress = new Uri(app.Urls.Single()) };
        var body = stream ? Chat.Replace("\"stream\":false", "\"stream\":true", StringComparison.Ordinal) : Chat;
        using var request = Request(body, ["65536"]);
        var pending = http.SendAsync(request, ct);
        await backend.CountEntered.Task.WaitAsync(ct);
        clock.AdvanceTo(30_000, fireTimers: false);
        backend.ReleaseCount.TrySetResult();
        using var response = await pending.WaitAsync(ct);
        var output = await response.Content.ReadAsStringAsync(ct);
        Assert.Empty(backend.InferenceBodies);
        Assert.Equal(stream ? HttpStatusCode.OK : HttpStatusCode.GatewayTimeout, response.StatusCode);
        Assert.Contains("engine_timeout", output, StringComparison.Ordinal);
        if (stream) Assert.Single(output.Split('\n'), line => line == "data: [DONE]");
        Assert.Single(backend.CountBodies);
    }

    [Theory(Timeout = 25_000)]
    [InlineData(true, false, false)]
    [InlineData(false, false, false)]
    [InlineData(true, true, false)]
    [InlineData(true, false, true)]
    [InlineData(false, false, true)]
    [InlineData(true, true, true)]
    public async Task OwnedCountRequiresSeparateScopeAndKeepsExistingToolRestriction(bool permitCount, bool mutable, bool automatic)
    {
        if (!OperatingSystem.IsLinux()) return;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ct = timeout.Token;
        using var backend = new MayaFixture();
        using var bridge = new HttpMessageInvoker(backend, disposeHandler: false);
        var builder = WebApplication.CreateSlimBuilder(["--urls=http://127.0.0.1:0"]);
        await using var upstream = builder.Build();
        upstream.Run(async ctx =>
        {
            using var call = new HttpRequestMessage(new HttpMethod(ctx.Request.Method), "http://127.0.0.1" + ctx.Request.Path);
            if (ctx.Request.Method == "POST") call.Content = new StreamContent(ctx.Request.Body);
            if (ctx.Request.Headers.TryGetValue(MayaContextFit.NativeHeader, out var proof))
                call.Headers.Add(MayaContextFit.NativeHeader, proof.ToString());
            using var reply = await bridge.SendAsync(call, ctx.RequestAborted);
            ctx.Response.StatusCode = (int)reply.StatusCode;
            ctx.Response.ContentType = reply.Content.Headers.ContentType?.ToString();
            await reply.Content.CopyToAsync(ctx.Response.Body, ctx.RequestAborted);
        });
        await upstream.StartAsync(ct);
        var endpoint = new Uri(upstream.Urls.Single() + "/v1");
        var config = MakeConfig(backend, enrolled: true, endpoint, owned: true, automatic: automatic);
        var floor = automatic ? "v2:auto" : "65536";
        var directory = Directory.CreateTempSubdirectory("air-numeric-policy-");
        try
        {
            var path = Path.Combine(directory.FullName, "policy");
            var authority = new OwnedPrivatePolicyTests.Authority();
            using var store = mutable
                ? await OwnedPolicyStore.OpenWithGroupAuthorityAsync(path, authority, new OwnedPrivatePolicyTests.GroupAuthority(), initialize: true, ct)
                : await OwnedPolicyStore.OpenAsync(path, authority, initialize: true, ct);
            var permissions = PrivateDestinationCapability.Chat |
                (permitCount ? PrivateDestinationCapability.Tokenize : PrivateDestinationCapability.None);
            var composition = new OwnedPrivateServerComposition(store, [new("maya", endpoint, "/v1/models", "/props", permissions)],
                (context, _) => ValueTask.FromResult<VerifiedInferenceScope?>(
                    context.Request.Headers["X-Fixture-Caller"] == "yes"
                        ? new("owner", OwnedInferencePermission.Inference, newRootIntent: "root") : null));
            await using var app = ServerApp.BuildOwnedPrivate([], composition, configOverride: config);
            await app.StartAsync(ct);
            using var transport = new SocketsHttpHandler { UseProxy = false };
            using var http = new HttpClient(transport, disposeHandler: false) { BaseAddress = new Uri(app.Urls.Single()) };
            http.DefaultRequestHeaders.Add("X-Fixture-Caller", "yes");
            // The owned transport validates the original private dialect before resolution.
            const string plain = """{"model":"alias","messages":[{"role":"user","content":"hello"}],"max_tokens":1,"reasoning_effort":"none"}""";
            using var tools = Request(plain.Insert(1, Tools), [floor]);
            using var disallowed = await http.SendAsync(tools, ct);
            Assert.Equal(HttpStatusCode.Forbidden, disallowed.StatusCode);
            Assert.Empty(backend.CountBodies);
            Assert.Empty(backend.InferenceBodies);

            // Wait for an independently reported serving window before requesting a ready resident.
            var router = app.Services.GetRequiredService<RouterCore>();
            Assert.True(await router.CurrentGeneration.Engines["maya"].ProbeHealthOnceAsync(ct));
            using var request = Request(plain, [floor]);
            using var response = await http.SendAsync(request, ct);
            var allowed = permitCount && !mutable;
            Assert.Equal(allowed ? HttpStatusCode.OK : HttpStatusCode.ServiceUnavailable, response.StatusCode);
            if (allowed)
            {
                var sent = Assert.Single(backend.InferenceBodies);
                Assert.Equal(automatic ? 2 : 1, backend.CountBodies.Count);
                Assert.All(backend.CountBodies, body => Assert.Equal(body, sent));
                if (automatic) Assert.Single(backend.NativePlans);
            }
            else
            {
                Assert.Empty(backend.CountBodies);
                Assert.Empty(backend.InferenceBodies);
            }
        }
        finally { directory.Delete(recursive: true); }
    }

    [Theory]
    [InlineData("\"max_tokens\":8192", "\"max_tokens\":8192,\"max_completion_tokens\":1")]
    [InlineData("\"enable_thinking\":false", "\"enable_thinking\":true")]
    [InlineData("\"content\":[", "\"content\":[{\"type\":\"image_url\",\"image_url\":{\"url\":\"fixture\"}},")]
    [InlineData("\"stream\":false,", "\"stream\":false,\"tool_choice\":\"required\",")]
    [InlineData("\"role\":\"user\"", "\"role\":\"assistant\"")]
    public void RefusesUnqualifiedRenderShapes(string find, string replace) => Assert.Throws<RouterRequestException>(() =>
        MayaContextFit.ReadOutputLimit(Encoding.UTF8.GetBytes(Chat.Replace(find, replace, StringComparison.Ordinal))));

    internal static RouterConfig MakeConfig(HttpMessageHandler backend, bool enrolled, Uri? endpoint = null, bool owned = false,
        int responseTimeout = 600_000, int streamBuffer = 0, bool automatic = false) => new()
    {
        Listen = "http://127.0.0.1:0",
        DefaultModel = Model,
        AutoSwitch = false,
        OwnedPrivatePolicy = owned,
        StreamBufferLimitBytes = streamBuffer,
        HttpHandlerFactory = owned ? null : _ => backend,
        Engines = new Dictionary<string, EngineDefinition>
        {
            ["maya"] = new EngineDefinition
            {
                Name = "maya",
                Kind = EngineKind.OpenAiCompatible,
                Endpoint = endpoint ?? new Uri("http://127.0.0.1:9/v1"),
                Health = new HealthProbeDefinition { Path = "/props", ContextPath = "default_generation_settings.n_ctx", IntervalMs = 60_000 },
                ModelsEndpoint = "/v1/models",
                ResponseTimeoutMs = responseTimeout,
                MayaContextFit = enrolled ? new(automatic ? MayaContextFit.NativeRenderer : MayaContextFit.Renderer,
                    Model, "fixture", TemplateDigest, 8) : null,
                Catalog = new Dictionary<string, EngineModelDefinition>
                {
                    [Model] = new() { Name = Model, Aliases = ["alias"] },
                },
            },
        },
    };

    internal static HttpRequestMessage Request(string body, string[]? floor = null)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/v1/chat/completions")
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json"),
        };
        if (floor is not null) request.Headers.TryAddWithoutValidation(NumericHeader, floor);
        return request;
    }

    internal sealed class MayaFixture : HttpMessageHandler
    {
        public int Count { get; init; } = 33;
        public int Window { get; init; } = 98_304;
        public int Hidden { get; init; } = 17;
        public string ResidentModel { get; init; } = Model;
        public string? Condition { get; init; }
        public bool HoldCount { get; init; }
        public bool HoldCancelledCount { get; init; }
        public int? HoldCountAt { get; init; }
        public bool HoldInference { get; init; }
        public volatile bool NotReady;
        public TaskCompletionSource CountEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ReleaseCount { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource CountCancelled { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource InferenceEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ReleaseInference { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public ConcurrentQueue<byte[]> CountBodies { get; } = new();
        public ConcurrentQueue<byte[]> InferenceBodies { get; } = new();
        public ConcurrentQueue<string> NativePlans { get; } = new();
        public ConcurrentQueue<string> ReadsAfterFinalCount { get; } = new();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.Method == HttpMethod.Get && CountBodies.Count >= 2) ReadsAfterFinalCount.Enqueue(request.RequestUri!.AbsolutePath);
            string json;
            switch (request.RequestUri!.AbsolutePath)
            {
                case "/v1/models":
                    if (NotReady)
                        return new(HttpStatusCode.ServiceUnavailable);
                    json = Condition == "roster-change" && !CountBodies.IsEmpty
                        ? $$"""{"data":[{"id":"unverified","status":{"value":"loaded"},"meta":{"n_ctx":{{Window}} } }]}"""
                        : $$"""{"data":[{"id":"fixture-model","status":{"value":"loaded"},"meta":{"n_ctx":{{Window}} } }]}""";
                    break;
                case "/health":
                    json = $$"""{"model":"fixture-model","status":"ok","version":"fixture","max_context":{{Window}} }""";
                    break;
                case "/props":
                    var template = Condition == "renderer" || Condition == "renderer-change" && !CountBodies.IsEmpty ? "wrong" : "fixture-template";
                    json = $$"""{"model_alias":"fixture-model","default_generation_settings":{"n_ctx":{{Window}} },"total_slots":1,"chat_template":"{{template}}"}""";
                    break;
                case "/api/tokens":
                case "/api/request-fit":
                    var bytes = await request.Content!.ReadAsByteArrayAsync(cancellationToken);
                    CountBodies.Enqueue(bytes);
                    if (HoldCount || HoldCountAt == CountBodies.Count)
                    {
                        CountEntered.TrySetResult();
                        try { await ReleaseCount.Task.WaitAsync(cancellationToken); }
                        finally
                        {
                            if (cancellationToken.IsCancellationRequested)
                            {
                                CountCancelled.TrySetResult();
                                if (HoldCancelledCount) await ReleaseCount.Task;
                            }
                        }
                    }
                    if (request.RequestUri.AbsolutePath == "/api/request-fit")
                    {
                        if (Condition == "native-invalid")
                            return new(HttpStatusCode.BadRequest) { Content = new StringContent(
                                """{"error":{"code":"invalid_request_fit","message":"private upstream detail"}}""",
                                Encoding.UTF8, "application/json") };
                        using var body = JsonDocument.Parse(bytes);
                        var max = body.RootElement.TryGetProperty("max_tokens", out var number) ? number.GetInt32() :
                            body.RootElement.GetProperty("max_completion_tokens").GetInt32();
                        var total = Count + max + Hidden + 8;
                        var digest = Condition == "native-body" ? new string('0', 64) : Convert.ToHexStringLower(SHA256.HashData(bytes));
                        var plan = Condition == "native-drift" && CountBodies.Count == 2 ? new string('b', 64) : new string('a', 64);
                        var fit = (total <= Window) != (Condition == "native-fits") ? "true" : "false";
                        var required = Condition == "native-total" ? total + 1 : total;
                        json = $$"""
                            {"format":"maya-deepseek-fit-v1","model":"fixture-model","request_sha256":"{{digest}}",
                             "template_sha256":"{{TemplateDigest.ToLowerInvariant()}}","input_tokens":{{Count}},
                             "output_tokens":{{max}},"hidden_growth":{{Hidden}},"native_slack":8,"required_context":{{required}},
                             "max_context":{{Window}},"fits":{{fit}},"plan":"{{plan}}"}
                            """;
                        break;
                    }
                    var approximate = Condition == "approximate" ? "true" : "false";
                    json = $$"""{"tokens":{{Count}},"images":0,"max_context":{{Window}},"approximate":{{approximate}}}""";
                    break;
                case "/v1/chat/completions":
                    var inference = await request.Content!.ReadAsByteArrayAsync(cancellationToken);
                    InferenceBodies.Enqueue(inference);
                    InferenceEntered.TrySetResult();
                    if (HoldInference) await ReleaseInference.Task.WaitAsync(cancellationToken);
                    if (request.Headers.TryGetValues(MayaContextFit.NativeHeader, out var tokens))
                    {
                        NativePlans.Enqueue(tokens.Single());
                        using var body = JsonDocument.Parse(inference);
                        if (body.RootElement.TryGetProperty("stream", out var stream) && stream.ValueKind == JsonValueKind.True)
                            return new(HttpStatusCode.OK) { Content = new StringContent(
                                "data: {\"model\":\"fixture-model\",\"choices\":[{\"index\":0,\"delta\":{\"content\":\"fixture response\"},\"finish_reason\":null}]}\n\ndata: [DONE]\n\n",
                                Encoding.UTF8, "text/event-stream") };
                    }
                    json = """{"choices":[{"message":{"content":"fixture response"}}]}""";
                    break;
                default:
                    return new(HttpStatusCode.NotFound);
            }
            return new(HttpStatusCode.OK) { Content = new StringContent(json.Replace(Model, ResidentModel, StringComparison.Ordinal), Encoding.UTF8, "application/json") };
        }
    }
}
