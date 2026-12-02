using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Runtime.Versioning;
using System.Text;
using System.Text.Json;
using Arboreal.InferenceRouter.Server;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace Arboreal.InferenceRouter.Tests;

public sealed partial class DirectChatTransportTests
{
    [Theory(Timeout = 20_000)]
    [InlineData(false, "one", null, true)]
    [InlineData(true, "one", "quant", true)]
    [InlineData(true, "one", null, false)]
    [InlineData(true, "one", "unlisted", false)]
    [InlineData(false, "missing", null, false)]
    [InlineData(false, null, null, false)]
    public async Task CustomSchedulerResolvesOnlyOneEligibleConcretePlacement(bool sameEngine, string? engine, string? variant,
        bool dispatches)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var ct = deadline.Token;
        using var one = new FakeEngineHandler { LoadedModels = sameEngine ? ["quant", "hosted"] : ["quant"] };
        using var two = new FakeEngineHandler { LoadedModels = ["hosted"] };
        var config = RouterConfigLoader.Load("auto_switch = false\n" +
            ConfigReloadWireTests.External("one", sameEngine ? ["quant", "hosted"] : ["quant"]) +
            (sameEngine ? "" : ConfigReloadWireTests.External("two", "hosted")) +
            SharedDeclaration(Placement("one", "quant"), Placement(sameEngine ? "one" : "two", "hosted")));
        config.HttpHandlerFactory = candidate => candidate.Name == "one" ? one : two;
        await using var router = new RouterCore(config, new LegacyRoutePicker(engine, variant));
        await ConfigReloadWireTests.ProbeAllAsync(router, ct);
        var ticket = await router.EnqueueAsync("fixture", SharedRequest(), ct);
        router.TryDispatchOnce();
        if (dispatches)
        {
            await ticket.CompletionTask.WaitAsync(ct);
            Assert.Equal("quant", router.TryGetTicket(ticket.Id)?.ModelVariant);
            Assert.Equal(1, one.CompletionCalls);
        }
        else if (engine is null)
        {
            Assert.Equal(TicketState.Queued, ticket.State);
            Assert.True(router.TryCancel(ticket.Id));
            await Assert.ThrowsAsync<RouterRequestException>(() => ticket.CompletionTask.WaitAsync(ct));
        }
        else
        {
            var refusal = await Assert.ThrowsAsync<RouterRequestException>(() => ticket.CompletionTask.WaitAsync(ct));
            Assert.Equal("scheduler_invalid_selection", refusal.Code);
            Assert.Equal(0, one.CompletionCalls);
        }
        Assert.Equal(0, two.CompletionCalls);
    }

    [Fact]
    public async Task ExactRequestCannotUseAnEngineRemappingItsReportedId()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var ct = deadline.Token;
        using var remapped = new FakeEngineHandler { LoadedModels = ["hosted", "quant"] };
        using var exact = new FakeEngineHandler { LoadedModels = ["hosted"] };
        var config = RouterConfigLoader.Load("auto_switch = false\n" +
            ConfigReloadWireTests.External("alias", "quant") + "aliases = [\"hosted\"]\n" +
            ConfigReloadWireTests.External("exact", "hosted"));
        config.HttpHandlerFactory = engine => engine.Name == "alias" ? remapped : exact;
        await using var router = new RouterCore(config, new LegacyRoutePicker("alias", null));
        await ConfigReloadWireTests.ProbeAllAsync(router, ct);
        var ticket = await router.EnqueueAsync("fixture", new InferenceRequest
        {
            Model = "hosted", Body = Encoding.UTF8.GetBytes(Request("hosted")), Options = new RouterRequestOptions(),
        }, ct);
        router.TryDispatchOnce();
        var refusal = await Assert.ThrowsAsync<RouterRequestException>(() => ticket.CompletionTask.WaitAsync(ct));
        Assert.Equal("scheduler_invalid_selection", refusal.Code);
        Assert.Equal(0, remapped.CompletionCalls + exact.CompletionCalls);
    }

    [Fact]
    public async Task QueuedSharedRequestOnlyAppearsOnItsFittingPlacements()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var ct = deadline.Token;
        using var narrow = new FakeEngineHandler { LoadedModels = ["quant"], NCtx = 8192 };
        using var wide = new FakeEngineHandler { LoadedModels = ["hosted"], NCtx = 1048576 };
        using var unrelated = new FakeEngineHandler { LoadedModels = ["other"], NCtx = 1048576 };
        var config = RouterConfigLoader.Load("auto_switch = false\n" +
            ConfigReloadWireTests.External("narrow", "quant") + ConfigReloadWireTests.External("wide", "hosted") +
            ConfigReloadWireTests.External("unrelated", "other") + SharedDeclaration(Placement("narrow", "quant"), Placement("wide", "hosted")));
        config.HttpHandlerFactory = engine => engine.Name switch { "narrow" => narrow, "wide" => wide, _ => unrelated };
        await using var router = new RouterCore(config);
        await ConfigReloadWireTests.ProbeAllAsync(router, ct);
        var ticket = await router.EnqueueAsync("fixture", SharedRequest(16384), ct);

        var status = router.GetStats(includeRequests: true).Engines;
        var wideStatus = Assert.Single(status, row => row.Engine == "wide");
        var request = Assert.Single(wideStatus.Requests!);
        Assert.Equal(ticket.Id, request.Id);
        Assert.Equal("shared", request.Model);
        Assert.Null(request.ModelVariant);
        Assert.All(status.Where(row => row.Engine != "wide"), row => Assert.Empty(row.Requests!));
        Assert.Equal(0, narrow.CompletionCalls + wide.CompletionCalls + unrelated.CompletionCalls);
        Assert.True(router.TryCancel(ticket.Id));
        await Assert.ThrowsAsync<RouterRequestException>(() => ticket.CompletionTask.WaitAsync(ct));
    }

    private static InferenceRequest SharedRequest(long? minimum = null) => new()
    {
        Model = "shared", Body = Encoding.UTF8.GetBytes(Request("shared")),
        Options = new RouterRequestOptions { RequiredContext = minimum },
    };

    private static string SharedDeclaration(string first, string second) => $$"""
        [logical_model.shared]
        placements = [{{first}}, {{second}}]
        """;

    private sealed class LegacyRoutePicker(string? engine, string? variant) : IRequestScheduler
    {
        public SchedulerDecision SelectNext(QueuedRequest request, SchedulerView view, RouterConfig config) =>
            engine is null ? SchedulerDecision.Wait("fixture") : new() { Engine = engine, ConcreteModel = variant };
    }

    [Theory(Timeout = 20_000)]
    [InlineData(false, "shared", "local-quant", "hosted-id")]
    [InlineData(true, "other", "second-quant", "second-host")]
    public async Task SharedModelPlacesOneRequestByItsConcreteWindow(bool reverse, string shared, string quant, string hosted)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        var ct = deadline.Token;
        var local = SharedCapture(quant, 8192);
        var remote = SharedCapture(hosted, 1048576);
        await using var localEndpoint = await local.StartAsync(ct);
        await using var remoteEndpoint = await remote.StartAsync(ct);
        var first = SharedEngine("local", localEndpoint.Urls.Single(), quant, hosted);
        var second = SharedEngine("hosted", remoteEndpoint.Urls.Single(), hosted);
        var localPlacement = Placement("local", quant);
        var hostedPlacement = Placement("hosted", hosted);
        var members = reverse ? hostedPlacement + ", " + localPlacement : localPlacement + ", " + hostedPlacement;
        var text = (reverse ? second + first : first + second) + $$"""

            [logical_model."{{shared}}"]
            placements = [{{members}}]
            """;
        var config = RouterConfigLoader.Load(text);
        await using var app = ServerApp.Build(["--urls=http://127.0.0.1:0", "--Logging:LogLevel:Default=Warning"], configOverride: config);
        await app.StartAsync(ct);
        var router = app.Services.GetRequiredService<RouterCore>();
        Assert.True(await router.Engines["local"].ProbeHealthOnceAsync(ct));
        Assert.True(await router.Engines["hosted"].ProbeHealthOnceAsync(ct));
        using var handler = DirectHandler();
        using var client = ClientAt(app, handler);

        using var exact = await RequestAt(quant, 1024);
        Assert.Equal(HttpStatusCode.OK, exact.StatusCode);
        using var quantTooSmall = await RequestAt(quant, 16384);
        Assert.Equal(HttpStatusCode.BadRequest, quantTooSmall.StatusCode);
        using var exactHosted = await RequestAt(hosted, 16384);
        Assert.Equal(HttpStatusCode.OK, exactHosted.StatusCode);
        using var fitted = await RequestAt(shared, 16384);
        Assert.Equal(HttpStatusCode.OK, fitted.StatusCode);

        Assert.Equal(quant, ExtractString(Assert.Single(local.Requests, IsGeneration).Body, "model"));
        Assert.Equal([hosted, hosted], remote.Requests.Where(IsGeneration).Select(static item => ExtractString(item.Body, "model")));
        using var models = JsonDocument.Parse(await client.GetByteArrayAsync("/v1/models", ct));
        var rows = models.RootElement.GetProperty("data").EnumerateArray().ToArray();
        Assert.Equal(8192, Assert.Single(rows, row => row.GetProperty("id").GetString() == quant)
            .GetProperty("context_window").GetInt32());
        Assert.Equal(1048576, Assert.Single(rows, row => row.GetProperty("id").GetString() == hosted)
            .GetProperty("context_window").GetInt32());

        using var auto = await Numeric("v2:auto");
        Assert.Equal(HttpStatusCode.ServiceUnavailable, auto.StatusCode);
        Assert.Contains("context_fit_unavailable", await auto.Content.ReadAsStringAsync(ct), StringComparison.Ordinal);
        Assert.False(auto.Headers.Contains("X-Inference-Ticket"));
        using var malformed = await Numeric("v2:nonsense");
        Assert.Equal(HttpStatusCode.BadRequest, malformed.StatusCode);
        Assert.False(malformed.Headers.Contains("X-Inference-Ticket"));
        Assert.Equal(3, local.Requests.Count(IsGeneration) + remote.Requests.Count(IsGeneration));

        async Task<HttpResponseMessage> Numeric(string value)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, Chat);
            request.Content = new StringContent(MeteredBody(shared), Encoding.UTF8, "application/json");
            request.Headers.Add("X-Inference-Context", value);
            return await client.SendAsync(request, ct);
        }

        async Task<HttpResponseMessage> RequestAt(string name, int required)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, Chat);
            request.Content = new StringContent(Request(name), Encoding.UTF8, "application/json");
            request.Headers.Add("X-Inference-Required-Context", required.ToString(System.Globalization.CultureInfo.InvariantCulture));
            return await client.SendAsync(request, ct);
        }
    }

    [Theory(Timeout = 45_000)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    [InlineData(true, false)]
    public async Task ProtectedSharedModelUsesOnlyEquivalentFundedCapacity(bool reverse, bool equivalent)
    {
        if (!OperatingSystem.IsLinux()) return;
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(33));
        var directory = Directory.CreateTempSubdirectory("air-shared-route-");
        try
        {
            await RunProtectedSharedModelAsync(directory.FullName, reverse, equivalent, deadline.Token);
        }
        finally { directory.Delete(recursive: true); }
    }

    [SupportedOSPlatform("linux")]
    private static async Task RunProtectedSharedModelAsync(string directory, bool reverse, bool equivalent, CancellationToken ct)
    {
        const string quant = "protected-quant";
        const string narrow = "small-public";
        const string wide = "large-public";
        const string selector = "shared-protected";
        const string paying = "funded";
        const string restricted = "restricted";
        const string paidProof = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
        const string privateProof = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";
        const string paidReadProof = "ccccccccccccccccccccccccccccccccccccccccccc";
        const OwnedInferencePermission localPermissions = OwnedInferencePermission.Read | OwnedInferencePermission.Inference;
        const OwnedInferencePermission paidPermissions = localPermissions | OwnedInferencePermission.CommercialInference |
            OwnedInferencePermission.EscalateSensitivity;
        using var root = CreateExternalRoot();
        using var providerCertificate = CreateExternalLeaf(root, "localhost");
        using var authorityCertificate = CreateExternalLeaf(root, "fixture-authority");
        var requests = new ConcurrentQueue<Captured>();
        var handshakes = new ConcurrentQueue<string>();
        var local = SharedCapture(quant, 8192, addUnenrolledRow: true);
        await using var localEndpoint = await local.StartAsync(ct);
        await using var upstream = await StartExternalHttpsAsync(providerCertificate, handshakes, requests, new ExternalTlsHold(),
            localEndpoint.Urls.Single(), ct);
        await using var authority = new ExternalCommercialAuthority(Path.Combine(directory, "authority.sock"), authorityCertificate);
        authority.ReleaseAccountCommit.TrySetResult();
        await authority.ChangeCredentialsAsync([new("fixture", "example", 1)], ct);

        var ingress = ReserveLocalUri();
        var privateRoute = SharedEngine("local", localEndpoint.Urls.Single(), quant);
        var commercialOrigin = new UriBuilder(upstream.Urls.Single()) { Host = "localhost" }.Uri;
        var paidRoute = MeteredDeclaration(commercialOrigin, model: wide, root: false) + "max_context = 1048576\n" + $$"""
            [commercial_provider.fixture.model."{{narrow}}"]
            request_id = "small-request"
            served_id = "actual"
            equivalence = "fixture-revision"
            max_context = 8192
            """;
        var placements = new[] { Placement("local", quant), Placement("fixture", narrow), Placement("fixture", wide) };
        var members = string.Join(", ", reverse ? placements.Reverse() : placements);
        var text = $$"""
            owned_private_policy = true
            listen = "{{ingress.AbsoluteUri}}"
            auto_switch = false

            """ + (reverse ? paidRoute + privateRoute : privateRoute + paidRoute) + $$"""

            [logical_model."{{selector}}"]
            placements = [{{members}}]
            """;
        var config = RouterConfigLoader.Load(text);
        var bytes = Encoding.UTF8.GetBytes(text);
        await WriteProtectedAsync(Path.Combine(directory, "router.toml"), bytes, ct);

        var bindingKey = RandomNumberGenerator.GetBytes(32);
        string paidGroup;
        string privateGroup;
        using (var store = await OwnedPolicyStore.OpenWithGroupAuthorityAsync(Path.Combine(directory, "policy"), authority.Policy,
            authority.Groups, initialize: true, ct))
        {
            var paid = Assert.IsType<OwnedPolicyGroup>(await store.ResolveAsync(new(paying, paidPermissions, newRootIntent: "paid-root"), null, true, ct));
            var privateOnly = Assert.IsType<OwnedPolicyGroup>(await store.ResolveAsync(new(restricted, localPermissions,
                newRootIntent: "private-root", allow: ["local"]), null, true, ct));
            paidGroup = paid.Group;
            privateGroup = privateOnly.Group;
            var provider = config.CommercialProviders["fixture"];
            var tariff = new CommercialTariff(provider, "max_completion_tokens", 1024, 2, 12, 16, 2, 3);
            CommercialBudget[] budgets = [new("budget", new(CommercialScopeKind.Account, "example"), MeteredMaximum)];
            authority.Enrollment = new CommercialSpendEnrollment(store, paid, "fixture-period", bindingKey, [tariff], budgets,
                config.CommercialProviders.Values, enrolledHttps: true).Stamp;
            var engine = config.Engines["local"];
            var manifest = new CommercialServerEnrollment(1, authority.Domain, Convert.ToHexString(SHA256.HashData(bytes)),
                new(authority.Endpoint, authorityCertificate.GetCertHashString(HashAlgorithmName.SHA256), 10_000),
                paying, paidGroup, "fixture-period", bindingKey,
                [
                    new(HashProof(paidProof), paying, paidGroup, paidPermissions, null, null),
                    new(HashProof(paidReadProof), paying, paidGroup, OwnedInferencePermission.Read |
                        OwnedInferencePermission.CommercialInference, null, null),
                    new(HashProof(privateProof), restricted, privateGroup, localPermissions, ["local"], null),
                ],
                [new("local", engine.Endpoint.AbsoluteUri, engine.ModelsEndpoint, EngineRuntime.ServingProbePath(engine),
                    PrivateDestinationCapability.Chat | PrivateDestinationCapability.Text)],
                [new(provider.Name, provider.ChatUri.AbsoluteUri, ["127.0.0.1"], tariff.OutputCapField, tariff.MaxProjectedBytes,
                    tariff.InputTokensPerByte, tariff.InputTemplateTokens, tariff.MaxOutputTokens, tariff.MaximumCacheMicroUsd,
                    tariff.MaximumFeesMicroUsd, root.RawData)], budgets,
                equivalent ? new() { [quant] = "fixture-revision" } : []);
            var encoded = JsonSerializer.SerializeToUtf8Bytes(manifest, CommercialServerJson.Default.CommercialServerEnrollment);
            authority.Manifest = Convert.ToHexString(SHA256.HashData(encoded));
            await WriteProtectedAsync(Path.Combine(directory, "commercial.json"), encoded, ct);
        }
        using var paidClient = ScopedClient(ingress, paidProof, paidGroup);
        using var paidReader = ScopedClient(ingress, paidReadProof, paidGroup);
        using var privateClient = ScopedClient(ingress, privateProof, privateGroup);
        await using var child = ServingChild.Start(["serve", "--commercial-authority", directory]);
        await child.AwaitHealthAsync(paidClient, ct);

        using (var observing = CancellationTokenSource.CreateLinkedTokenSource(ct))
        {
            observing.CancelAfter(TimeSpan.FromSeconds(5));
            while (true)
            {
                using var catalog = JsonDocument.Parse(await privateClient.GetByteArrayAsync("/v1/models", observing.Token));
                var variant = Assert.Single(catalog.RootElement.GetProperty("data").EnumerateArray());
                if (variant.TryGetProperty("context_window", out var window))
                {
                    Assert.Equal(8192, window.GetInt32());
                    break;
                }
                await Task.Delay(40, observing.Token);
            }
        }
        await AssertCatalog(paidReader, [quant, narrow, wide], showPaid: true);
        await AssertCatalog(privateClient, [quant], showPaid: false);
        using var metadataOnly = await SendShared(paidReader, selector, 16384);
        Assert.Equal(HttpStatusCode.Forbidden, metadataOnly.StatusCode);
        using var refusedScope = await SendShared(privateClient, selector, 16384);
        Assert.Equal(HttpStatusCode.BadRequest, refusedScope.StatusCode);
        Assert.Equal(0, authority.CredentialReads);
        Assert.Empty(handshakes);
        Assert.Empty(requests);

        using var service = await SendShared(paidClient, selector, 16384);
        if (equivalent)
        {
            Assert.True(service.IsSuccessStatusCode, await service.Content.ReadAsStringAsync(ct));
            Assert.Equal("requested", ExtractString(Assert.Single(requests).Body, "model"));
            var ticket = await TicketAsync(paidClient, service, ct);
            Assert.Equal(selector, ticket.GetProperty("Model").GetString());
            Assert.Equal(wide, ticket.GetProperty("ModelVariant").GetString());
            Assert.Equal("commercial", ticket.GetProperty("DestinationTrust").GetString());
            var reads = authority.CredentialReads;
            using var budget = await SendShared(paidClient, selector, 16384);
            Assert.Contains("commercial_budget_exhausted", await budget.Content.ReadAsStringAsync(ct), StringComparison.Ordinal);
            Assert.Equal(reads, authority.CredentialReads);
            Assert.Single(handshakes);
            Assert.Single(requests);
        }
        else
        {
            Assert.Equal(HttpStatusCode.BadRequest, service.StatusCode);
            Assert.Equal(0, authority.CredentialReads);
            Assert.Empty(handshakes);
            Assert.Empty(requests);
        }

        using var status = JsonDocument.Parse(await paidClient.GetByteArrayAsync("/admin/status", ct));
        var revision = status.RootElement.GetProperty("Policy").GetProperty("Revision").GetInt64();
        using var change = new StringContent(FormattableString.Invariant(
            $$"""{"operation":"fixture-escalate","expectedRevision":{{revision}},"sensitive":true}"""), Encoding.UTF8, "application/json");
        using var escalated = await paidClient.PostAsync("/admin/policy/sensitivity", change, ct);
        Assert.Equal(HttpStatusCode.OK, escalated.StatusCode);
        await AssertCatalog(paidReader, [quant], showPaid: false);
        var observedPaid = authority.CredentialReads;
        using var sensitive = await SendShared(paidClient, selector, 1024);
        Assert.Equal(HttpStatusCode.OK, sensitive.StatusCode);
        Assert.Equal(quant, ExtractString(Assert.Single(local.Requests, IsGeneration).Body, "model"));
        Assert.Equal(observedPaid, authority.CredentialReads);
        Assert.Equal(equivalent ? 1 : 0, requests.Count);

        async Task<HttpResponseMessage> SendShared(HttpClient client, string name, int minimum)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, Chat);
            request.Content = new StringContent(MeteredBody(name), Encoding.UTF8, "application/json");
            request.Headers.Add("X-Inference-Required-Context", minimum.ToString(CultureInfo.InvariantCulture));
            return await client.SendAsync(request, ct);
        }

        async Task AssertCatalog(HttpClient client, string[] expected, bool showPaid)
        {
            using var models = JsonDocument.Parse(await client.GetByteArrayAsync("/v1/models", ct));
            using var catalog = JsonDocument.Parse(await client.GetByteArrayAsync("/admin/catalog", ct));
            var rows = models.RootElement.GetProperty("data").EnumerateArray().ToArray();
            var offers = catalog.RootElement.GetProperty("Engines").EnumerateArray()
                .SelectMany(static engine => engine.GetProperty("Models").EnumerateArray()).ToArray();
            Assert.Equal(expected.Order(StringComparer.Ordinal), rows.Select(static row => row.GetProperty("id").GetString()).Order(StringComparer.Ordinal));
            Assert.Equal(expected.Order(StringComparer.Ordinal), offers.Select(static row => row.GetProperty("Id").GetString()).Order(StringComparer.Ordinal));
            if (showPaid)
            {
                var model = Assert.Single(offers, row => row.GetProperty("Id").GetString() == wide);
                Assert.Equal(1048576, model.GetProperty("ConfiguredContextWindow").GetInt32());
                Assert.False(model.TryGetProperty("ObservedContextWindow", out _));
                Assert.Equal(equivalent, model.GetProperty("Aliases").EnumerateArray().Any(alias => alias.GetString() == selector));
                Assert.Equal(equivalent, model.TryGetProperty("LogicalSelectors", out _));
            }
        }
    }

    private static string Placement(string engine, string model) => $$"""{ engine = "{{engine}}", model = "{{model}}" }""";

    private static bool IsGeneration(Captured request) => request.Path == Chat;

    [Theory]
    [InlineData("stored")]
    [InlineData("STORED")]
    [InlineData("disabled-model")]
    public void SharedSelectorCannotReplaceConcreteIdentity(string selector)
    {
        var source = SharedEngine("local", "http://127.0.0.1:9", "stored") +
            MeteredDeclaration(new("http://127.0.0.1:8"), model: "disabled-model", root: false)
                .Replace("enabled = true", "enabled = false", StringComparison.Ordinal) + $$"""

                [logical_model."{{selector}}"]
                placements = [{{Placement("local", "stored")}}, {{Placement("fixture", "disabled-model")}}]
                """;
        var refusal = Assert.Throws<RouterConfigException>(() => RouterConfigLoader.Load(source));
        Assert.Contains("needs a distinct selector", refusal.Message, StringComparison.Ordinal);
    }

    private static Capture SharedCapture(string model, int window, bool addUnenrolledRow = false)
    {
        var row = FormattableString.Invariant($$"""{"id":"{{model}}","max_model_len":{{window}}}""");
        if (addUnenrolledRow) row += """,{"id":"other-private-row","max_model_len":1048576}""";
        var roster = "{\"data\":[" + row + "]}";
        return new(Standard)
        {
            Write = context => context.Response.WriteAsync(context.Request.Method == HttpMethods.Get ? roster : Standard,
                context.RequestAborted),
        };
    }

    private static string SharedEngine(string name, string endpoint, string model, string? alias = null, bool? trusted = null) => $$"""

        [engine.{{name}}]
        {{(trusted is true ? "trusted = true" : "")}}
        kind = "openai-compatible"
        endpoint = "{{endpoint}}/v1"
        remote = true
        models_endpoint = "/v1/models"
        models_context_window_path = "max_model_len"
        capabilities = { max_slots = 1 }
        health_probe = { interval_ms = 100 }
        [engine.{{name}}.catalog."{{model}}"]
        {{(alias is null ? "" : $"aliases = [\"{alias}\"]")}}
        """;
}
