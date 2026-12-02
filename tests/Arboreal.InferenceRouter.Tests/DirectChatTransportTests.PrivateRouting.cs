using System.Net;
using System.Text;
using System.Text.Json;
using Arboreal.InferenceRouter.Server;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace Arboreal.InferenceRouter.Tests;

public sealed partial class DirectChatTransportTests
{
    private const string PrivateChat = Chat + "/private";

    [Theory(Timeout = 20_000)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PrivateRoutingRefusesKnownCommercialNamesBeforeAdmission(bool trustedOnline)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        var ct = deadline.Token;
        var trusted = SharedCapture("quant", 8192, addUnenrolledRow: true);
        var commercial = new Capture(Standard);
        await using var trustedEndpoint = await trusted.StartAsync(ct);
        await using var commercialEndpoint = await commercial.StartAsync(ct);
        var commercialOrigin = commercialEndpoint.Urls.Single();
        var config = RouterConfigLoader.Load(Declaration(new Uri(commercialOrigin)) +
            SharedEngine("trusted", trustedEndpoint.Urls.Single(), "quant", trusted: true) +
            SharedEngine("metered", commercialOrigin, "hosted", "hosted-alias") + "\n" + """
            [engine.metered.catalog.other-private-row]
            [engine.metered.accounting]
            charge = { source = "header", name = "X-Fixture-Charge", unit = "microusd", currency = "USD" }
            """);
        var authorityCalls = 0;
        var authority = new ControlledDirectChat((_, _) =>
        {
            Interlocked.Increment(ref authorityCalls);
            return ValueTask.FromResult<ControlledChatCredential?>(null);
        }, (_, _) =>
        {
            Interlocked.Increment(ref authorityCalls);
            return ValueTask.FromResult<ControlledChatPermit?>(null);
        })
        {
            Recovery = CommercialRecovery.EmptyFixture(),
            Routing = new(CommercialFallback.PaidNow, TimeSpan.Zero),
        };
        await using var app = ServerApp.Build(["--urls=http://127.0.0.1:0", "--Logging:LogLevel:Default=Warning"],
            null, config, TimeProvider.System, startDispatcher: false, directChat: authority);
        await app.StartAsync(ct);
        var router = app.Services.GetRequiredService<RouterCore>();
        var trustedRuntime = router.Engines["trusted"];
        if (trustedOnline) Assert.True(await trustedRuntime.ProbeHealthOnceAsync(ct));
        Assert.Equal(trustedOnline, trustedRuntime.Healthy);
        var trustedRequests = trusted.Requests.Count;
        var feed = router.Events.CurrentSeq;
        using var transport = DirectHandler();
        using var client = ClientAt(app, transport);

        foreach (var name in new[] { "PUBLIC", "hosted", "HOSTED-ALIAS" })
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, PrivateChat);
            request.Headers.Add("X-Inference-Thread", "refused");
            request.Content = new StringContent(Request(name, stream: true), Encoding.UTF8, "application/json");
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
            Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
            Assert.False(response.Headers.Contains("X-Inference-Ticket"));
            using var error = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(ct));
            Assert.Equal("private_route_unavailable", error.RootElement.GetProperty("error").GetProperty("code").GetString());
        }

        var stats = router.GetStats();
        Assert.Empty(stats.QueueDepths);
        Assert.Empty(stats.Threads);
        Assert.Equal(feed, router.Events.CurrentSeq);
        Assert.Equal(trustedRequests, trusted.Requests.Count);
        Assert.Empty(commercial.Requests);
        Assert.Equal(0, Volatile.Read(ref authorityCalls));

        await AssertQueuesAsync("quant");
        if (trustedOnline) await AssertQueuesAsync("other-private-row");
        else await AssertQueuesAsync("unrecognized");

        async Task AssertQueuesAsync(string model)
        {
            var ticket = await router.EnqueueAsync("control", new InferenceRequest
            {
                Model = model,
                Body = Encoding.UTF8.GetBytes(Request(model)),
                Options = new RouterRequestOptions { PrivateOnly = true },
            }, ct);
            Assert.True(ticket.AcceptedByQueue);
            Assert.Equal(TicketState.Queued, ticket.State);
            Assert.True(router.TryCancel(ticket.Id));
            await Assert.ThrowsAsync<RouterRequestException>(() => ticket.CompletionTask.WaitAsync(ct));
        }
    }

    [Fact(Timeout = 20_000)]
    public async Task PrivateRoutingUsesOnlyTrustedConcretePlacements()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        var ct = deadline.Token;
        var trusted = SharedCapture("quant", 8192);
        var metered = SharedCapture("hosted", 1048576);
        var modelOverride = SharedCapture("selective", 8192);
        await using var trustedEndpoint = await trusted.StartAsync(ct);
        await using var meteredEndpoint = await metered.StartAsync(ct);
        await using var modelEndpoint = await modelOverride.StartAsync(ct);

        var config = RouterConfigLoader.Load(
            SharedEngine("trusted", trustedEndpoint.Urls.Single(), "quant", "duplicate", trusted: true) +
            """

            [engine.trusted.catalog.excluded]
            trusted = false
            """ +
            SharedEngine("metered", meteredEndpoint.Urls.Single(), "hosted", "duplicate") +
            SharedEngine("selective", modelEndpoint.Urls.Single(), "selective") + "\ntrusted = true\n" +
            SharedDeclaration(Placement("metered", "hosted"), Placement("trusted", "quant")));
        await using var app = ServerApp.Build(["--urls=http://127.0.0.1:0", "--Logging:LogLevel:Default=Warning"],
            configOverride: config);
        await app.StartAsync(ct);
        var router = app.Services.GetRequiredService<RouterCore>();
        Assert.True(await router.Engines["trusted"].ProbeHealthOnceAsync(ct));
        Assert.True(await router.Engines["metered"].ProbeHealthOnceAsync(ct));
        Assert.True(await router.Engines["selective"].ProbeHealthOnceAsync(ct));
        using var transport = DirectHandler();
        using var client = ClientAt(app, transport);

        using var options = new HttpRequestMessage(HttpMethod.Options, PrivateChat);
        using var proof = await client.SendAsync(options, ct);
        Assert.Equal(HttpStatusCode.NoContent, proof.StatusCode);
        Assert.Equal("private-only-v1", Assert.Single(proof.Headers.GetValues("X-Air-Private-Route-Protocol")));

        using var catalogResponse = await client.GetAsync("/admin/catalog/private", ct);
        catalogResponse.EnsureSuccessStatusCode();
        using var catalog = JsonDocument.Parse(await catalogResponse.Content.ReadAsByteArrayAsync(ct));
        var rows = catalog.RootElement.GetProperty("Engines").EnumerateArray().ToArray();
        Assert.Equal(["selective", "trusted"], rows.Select(static row => row.GetProperty("Name").GetString()));
        var model = Assert.Single(rows[1].GetProperty("Models").EnumerateArray());
        Assert.Equal("quant", model.GetProperty("Id").GetString());
        Assert.Equal(["duplicate", "shared"], model.GetProperty("Aliases").EnumerateArray().Select(static alias => alias.GetString()));

        foreach (var name in new[] { "quant", "duplicate", "shared", "selective" })
        {
            using var response = await SendAsync(client, PrivateChat, Request(name), ct);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        }
        foreach (var denied in new[] { "hosted", "excluded" })
        {
            using var response = await SendAsync(client, PrivateChat, Request(denied, stream: true), ct);
            Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
            Assert.False(response.Headers.Contains("X-Inference-Ticket"));
            Assert.Contains("private_route_unavailable", await response.Content.ReadAsStringAsync(ct), StringComparison.Ordinal);
        }

        foreach (var invalid in new[]
        {
            """{"model":"excluded","model":"quant"}""",
            """{"Model":"excluded","model":"quant"}""",
            """{"model":null}""",
            """[]""",
        })
        {
            using var response = await SendAsync(client, PrivateChat, invalid, ct);
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            Assert.False(response.Headers.Contains("X-Inference-Ticket"));
        }

        Assert.Equal(["quant", "quant", "quant"],
            trusted.Requests.Where(IsGeneration).Select(static request => ExtractString(request.Body, "model")));
        Assert.Equal("selective", ExtractString(Assert.Single(modelOverride.Requests, IsGeneration).Body, "model"));
        Assert.DoesNotContain(metered.Requests, IsGeneration);

        using var legacyShapedChat = await SendAsync(client, PrivateChat, """{"model":"quant","prompt":"fixture"}""", ct);
        Assert.Equal(HttpStatusCode.OK, legacyShapedChat.StatusCode);
        Assert.Equal(4, trusted.Requests.Count(IsGeneration));

        using var ordinary = await SendAsync(client, Chat, Request("hosted"), ct);
        Assert.Equal(HttpStatusCode.OK, ordinary.StatusCode);
        Assert.Equal("hosted", ExtractString(Assert.Single(metered.Requests, IsGeneration).Body, "model"));
    }

    [Fact(Timeout = 20_000)]
    public async Task PrivateRoutingExcludesAnInjectedEngineHandler()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        var ct = deadline.Token;
        using var upstream = new FakeEngineHandler { LoadedModels = ["quant"], NCtx = 8192 };
        var config = RouterConfigLoader.Load("""
            [engine.trusted]
            kind = "openai-compatible"
            endpoint = "http://127.0.0.1:9/v1"
            trusted = true
            [engine.trusted.catalog.quant]
            """);
        config.HttpHandlerFactory = _ => upstream;
        await using var app = ServerApp.Build(["--urls=http://127.0.0.1:0", "--Logging:LogLevel:Default=Warning"],
            configOverride: config);
        await app.StartAsync(ct);
        Assert.True(await app.Services.GetRequiredService<RouterCore>().Engines["trusted"].ProbeHealthOnceAsync(ct));
        using var transport = DirectHandler();
        using var client = ClientAt(app, transport);

        using var sensitive = await SendAsync(client, PrivateChat, Request("quant"), ct);
        Assert.Equal(HttpStatusCode.Forbidden, sensitive.StatusCode);
        Assert.Contains("private_route_unavailable", await sensitive.Content.ReadAsStringAsync(ct), StringComparison.Ordinal);
        Assert.Equal(0, upstream.CompletionCalls);

        using var catalog = JsonDocument.Parse(await client.GetByteArrayAsync("/admin/catalog/private", ct));
        Assert.Empty(catalog.RootElement.GetProperty("Engines").EnumerateArray());

        using var ordinary = await SendAsync(client, Chat, Request("quant"), ct);
        Assert.Equal(HttpStatusCode.OK, ordinary.StatusCode);
        Assert.Equal(1, upstream.CompletionCalls);
    }

    [Fact(Timeout = 20_000)]
    public async Task PrivateRoutingDoesNotFollowUpstreamRedirect()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        var ct = deadline.Token;
        var destination = new Capture(Standard);
        await using var target = await destination.StartAsync(ct);
        var trusted = new Capture(Standard)
        {
            Write = context =>
            {
                if (HttpMethods.IsGet(context.Request.Method))
                    return context.Response.WriteAsync("""{"data":[{"id":"quant","max_model_len":8192}]}""",
                        context.RequestAborted);
                context.Response.StatusCode = StatusCodes.Status307TemporaryRedirect;
                context.Response.Headers.Location = target.Urls.Single() + Chat;
                return Task.CompletedTask;
            },
        };
        await using var upstream = await trusted.StartAsync(ct);

        var config = RouterConfigLoader.Load(SharedEngine("trusted", upstream.Urls.Single(), "quant", trusted: true));
        await using var app = ServerApp.Build(["--urls=http://127.0.0.1:0", "--Logging:LogLevel:Default=Warning"],
            configOverride: config);
        await app.StartAsync(ct);
        Assert.True(await app.Services.GetRequiredService<RouterCore>().Engines["trusted"].ProbeHealthOnceAsync(ct));
        using var transport = DirectHandler();
        using var client = ClientAt(app, transport);

        using var sensitive = await SendAsync(client, PrivateChat, Request("quant"), ct);
        Assert.Equal(HttpStatusCode.BadGateway, sensitive.StatusCode);
        Assert.Single(trusted.Requests, IsGeneration);
        Assert.DoesNotContain(destination.Requests, IsGeneration);

        using var ordinary = await SendAsync(client, Chat, Request("quant"), ct);
        Assert.Equal(HttpStatusCode.OK, ordinary.StatusCode);
        Assert.Single(destination.Requests, IsGeneration);
    }
}
