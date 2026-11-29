using System.Net;
using System.Text.Json;
using Arboreal.InferenceRouter.Server;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace Arboreal.InferenceRouter.Tests;

public sealed partial class DirectChatTransportTests
{
    [Theory(Timeout = 20_000)]
    [InlineData("unmetered", true, false, true)]
    [InlineData("unmetered", false, false, true)]
    [InlineData("unmetered", true, true, false)]
    [InlineData("metered", true, false, false)]
    [InlineData(null, false, false, false)]
    public async Task InterruptedTicketCostRequiresAssignedUnmeteredHost(string? mode, bool cancel, bool priorCharge, bool zero)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        var ct = deadline.Token;
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var backend = new Capture(Standard) { Write = async context =>
        {
            if (HttpMethods.IsGet(context.Request.Method))
            {
                await context.Response.WriteAsync("""{"data":[{"id":"public"}]}""", context.RequestAborted);
                return;
            }
            started.TrySetResult();
            await release.Task.WaitAsync(context.RequestAborted);
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
        }};
        await using var upstream = await backend.StartAsync(ct);
        var engine = HostedHeaders(new(upstream.Urls.Single()), null);
        var config = RouterConfigLoader.Load(mode is null ? engine :
            $"[host.metering]\nnode = \"{mode}\"\n" + engine + "metering_host = \"node\"\n");
        await using var app = ServerApp.Build(["--urls=http://127.0.0.1:0"], configOverride: config);
        await app.StartAsync(ct);
        var router = app.Services.GetRequiredService<RouterCore>();
        Assert.True(await router.Engines["fixture"].ProbeHealthOnceAsync(ct));
        if (priorCharge) router.BeforeSelectedExecutionForTests = selected => selected.CommercialMayHaveSent = true;
        var ticket = await router.EnqueueAsync("owner", new InferenceRequest
        {
            Model = "public", Stream = true, Options = new(),
            Body = System.Text.Encoding.UTF8.GetBytes(Request("public", stream: true)),
        }, ct);
        try
        {
            await started.Task.WaitAsync(ct);
            Assert.Null(router.TryGetTicket(ticket.Id)?.InferenceCost);
            if (cancel) Assert.True(router.TryCancel(ticket.Id));
        }
        finally { release.TrySetResult(); }
        await Assert.ThrowsAsync<RouterRequestException>(() => ticket.CompletionTask.WaitAsync(ct));
        var snapshot = Assert.IsType<TicketSnapshot>(router.TryGetTicket(ticket.Id));
        Assert.Equal(cancel ? "Cancelled" : "Failed", snapshot.State);
        Assert.Equal("fixture", snapshot.Engine);
        if (zero)
        {
            var receipt = Assert.IsType<TicketCostEvidence>(snapshot.InferenceCost);
            Assert.Equal("local", receipt.Kind);
            Assert.Equal(0m, receipt.Amount);
            Assert.Equal(ticket.Id, receipt.Attempt);
            Assert.Equal(snapshot.Engine, receipt.Route);
        }
        else Assert.Null(snapshot.InferenceCost);
    }

    [Theory(Timeout = 20_000)]
    [InlineData("local-a", "local", 0)]
    [InlineData("local-b", "local", 0)]
    [InlineData("paid", "provider_reported", 725)]
    public async Task SelectedHostMeteringControlsOnlyItsOwnTicket(string selected, string kind, int amount)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        var ct = deadline.Token;
        static Capture Backend(bool available) => new(Standard) { Write = async context =>
        {
            if (HttpMethods.IsGet(context.Request.Method))
                await context.Response.WriteAsync(available ? """{"data":[{"id":"public"}]}""" : """{"data":[]}""", context.RequestAborted);
            else
            {
                context.Response.Headers["X-Fixture-Charge"] = "725";
                await context.Response.WriteAsync(Standard.Replace("actual", "public", StringComparison.Ordinal), context.RequestAborted);
            }
        }};
        var first = Backend(selected == "local-a");
        var second = Backend(selected == "local-b");
        var paid = Backend(selected == "paid");
        await using var a = await first.StartAsync(ct);
        await using var b = await second.StartAsync(ct);
        await using var c = await paid.StartAsync(ct);
        var declarations = "[host.metering]\nworkstation = \"unmetered\"\ngateway = \"metered\"\n" +
            HostedHeaders(new(a.Urls.Single()), null, "local-a") + "metering_host = \"workstation\"\n" +
            HostedHeaders(new(b.Urls.Single()), null, "local-b") + "metering_host = \"workstation\"\n" +
            HostedHeaders(new(c.Urls.Single()), null, "paid") + """
            metering_host = "gateway"
            [engine.paid.accounting]
            charge = { source = "header", name = "X-Fixture-Charge", unit = "microusd", currency = "USD" }
            """;
        var config = RouterConfigLoader.Load(declarations);
        await using var app = ServerApp.Build(["--urls=http://127.0.0.1:0"], configOverride: config);
        await app.StartAsync(ct);
        var router = app.Services.GetRequiredService<RouterCore>();
        foreach (var engine in router.Engines.Values) await engine.ProbeHealthOnceAsync(ct);
        using var transport = DirectHandler();
        using var client = ClientAt(app, transport);
        using var reply = await SendAsync(client, Chat, Request("public"), ct);
        Assert.Equal(HttpStatusCode.OK, reply.StatusCode);
        var ticket = await TicketAsync(client, reply, ct);
        var receipt = ticket.GetProperty("InferenceCost");
        Assert.Equal(selected, ticket.GetProperty("Engine").GetString());
        Assert.Equal(selected, receipt.GetProperty("Route").GetString());
        Assert.Equal(kind, receipt.GetProperty("Kind").GetString());
        Assert.Equal(amount, receipt.GetProperty("Amount").GetInt32());
        Assert.Equal(ticket.GetProperty("Id").GetString(), receipt.GetProperty("Attempt").GetString());
        Assert.Single(first.Requests.Concat(second.Requests).Concat(paid.Requests), r => r.Path.EndsWith("/chat/completions", StringComparison.Ordinal));
    }

    [Theory(Timeout = 20_000)]
    [InlineData(false, false, "json", "provider_reported", 12000)]
    [InlineData(false, true, "header", "provider_reported", 12000)]
    [InlineData(true, false, "header", "provider_reported", 12000)]
    [InlineData(true, false, "json", "provider_reported", 12000)]
    [InlineData(false, false, "missing", "estimate", 1700)]
    [InlineData(false, false, "zero", "provider_reported", 0)]
    [InlineData(false, false, "duplicate", "invalid", null)]
    [InlineData(false, false, "overflow", "invalid", null)]
    [InlineData(false, false, "after_done", "invalid", null)]
    [InlineData(false, false, "truncated", "unknown", null)]
    [InlineData(false, false, "wrong_model", "unknown", null)]
    [InlineData(false, false, "unpriced_external_loopback", "unknown", null)]
    [InlineData(false, false, "unpriced_legacy_loopback", "local", 0)]
    [InlineData(false, false, "unpriced_metered_legacy", "unknown", null)]
    [InlineData(false, false, "unpriced_unmetered_loopback", "local", 0)]
    [InlineData(false, false, "unpriced_prior_submission", "unknown", null)]
    [InlineData(false, false, "unpriced_prior_liability", "unknown", null)]
    [InlineData(false, false, "unpriced_never_sent", "local", 0)]
    [InlineData(false, false, "unpriced_conflicting_never_sent", "unknown", null)]
    public async Task SessionCostIsScopedToTheCompletedUpstreamResponse(bool commercial, bool idleDeadline, string evidence,
        string expectedKind, int? expectedAmount)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        var ct = deadline.Token;
        var stream = Started + "data: {\"model\":\"actual\",\"choices\":[],\"usage\":{\"prompt_tokens\":100,\"completion_tokens\":40," +
            "\"prompt_tokens_details\":{\"cached_tokens\":20}" + (evidence switch
            {
                "zero" => ",\"charge\":0",
                "json" or "after_done" => ",\"charge\":0.012",
                "overflow" => ",\"charge\":999999999999999999999999",
                "duplicate" => ",\"charge\":0.012,\"charge\":0",
                _ => "",
            }) + "}}\n\n";
        if (evidence != "truncated") stream += Done;
        if (evidence == "after_done") stream += "data: {\"usage\":{\"charge\":0}}\n\n";
        if (!commercial && evidence != "wrong_model")
            stream = stream.Replace("\"actual\"", "\"public\"", StringComparison.Ordinal);

        var capture = new Capture(stream, stream: true)
        {
            Write = async context =>
            {
                if (HttpMethods.IsGet(context.Request.Method))
                {
                    await context.Response.WriteAsync("""{"data":[{"id":"public"}]}""", context.RequestAborted);
                    return;
                }
                if (evidence == "header") context.Response.Headers["X-Fixture-Charge"] = "12000";
                context.Response.ContentType = "text/event-stream";
                await context.Response.WriteAsync(stream, context.RequestAborted);
            },
        };
        await using var upstream = await capture.StartAsync(ct);
        var origin = new Uri(upstream.Urls.Single());
        var selector = evidence == "header" ? """source = "header", name = "X-Fixture-Charge", unit = "microusd", currency = "USD" """ :
            """source = "json", name = "usage.charge", unit = "usd", currency = "USD" """;
        var config = RouterConfigLoader.Load(commercial ? Declaration(origin) +
            "\n[commercial_provider.fixture.response]\ncharge = { " + selector + "}\n" :
            HostedHeaders(origin, null) + (idleDeadline ? "stream_idle_timeout_ms = 5000\n" : "") +
            """
            [engine.fixture.accounting]

            """ + "charge = { " + selector + "}\n" + """
            [engine.fixture.accounting.model.public]
            input_price_microusd_per_million = 10000000
            output_price_microusd_per_million = 20000000
            cache_read_price_microusd_per_million = 5000000
            rates_as_of_utc = "2026-11-29T03:33:39Z"
            """);
        if (evidence.StartsWith("unpriced_", StringComparison.Ordinal))
        {
            var engine = HostedHeaders(origin, null);
            if (evidence is "unpriced_legacy_loopback" or "unpriced_metered_legacy")
                engine = engine.Replace("lifecycle_owner = \"external\"", "", StringComparison.Ordinal);
            if (evidence is "unpriced_metered_legacy" or "unpriced_unmetered_loopback" or "unpriced_prior_submission" or "unpriced_prior_liability" or "unpriced_never_sent" or "unpriced_conflicting_never_sent")
                engine = "[host.metering]\nnode = \"" + (evidence == "unpriced_metered_legacy" ? "metered" : "unmetered") +
                    "\"\n" + engine + "metering_host = \"node\"\n";
            config = RouterConfigLoader.Load(engine);
        }
        await using var app = commercial ? await RouterAsync(config, PermitAll(), ct) :
            ServerApp.Build(["--urls=http://127.0.0.1:0", "--Logging:LogLevel:Default=Warning"], configOverride: config);
        if (!commercial)
        {
            await app.StartAsync(ct);
            var router = app.Services.GetRequiredService<RouterCore>();
            if (evidence == "unpriced_prior_submission")
                router.BeforeSelectedExecutionForTests = ticket => ticket.CommercialMayHaveSent = true;
            if (evidence is "unpriced_never_sent" or "unpriced_conflicting_never_sent")
                router.BeforeSelectedExecutionForTests = ticket =>
                {
                    ticket.CommercialAttemptState = "never_sent";
                    ticket.CommercialLiability = new(Guid.NewGuid(), 100, "never_sent", evidence == "unpriced_conflicting_never_sent" ? 25 : null);
                };
            if (evidence == "unpriced_prior_liability")
                router.BeforeSelectedExecutionForTests = ticket => ticket.CommercialLiability = new(Guid.Empty, 100, "settled", 25);
            Assert.True(await router.Engines["fixture"].ProbeHealthOnceAsync(ct));
        }
        using var transport = DirectHandler();
        using var client = ClientAt(app, transport);
        using var response = await SendAsync(client, Chat, Request("public", stream: true), ct);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("usd-micro-v1", Assert.Single(response.Headers.GetValues("X-Air-Cost-Protocol")));
        Assert.Equal(stream, StripRouterComments(await response.Content.ReadAsStringAsync(ct)));
        var ticket = await TicketAsync(client, response, ct);
        var cost = ticket.GetProperty("InferenceCost");
        Assert.Equal(expectedKind, cost.GetProperty("Kind").GetString());
        Assert.Equal("USD", cost.GetProperty("Currency").GetString());
        Assert.Equal("microusd", cost.GetProperty("Unit").GetString());
        Assert.Equal("fixture", cost.GetProperty("Route").GetString());
        if (evidence == "unpriced_prior_liability")
            Assert.Equal(Guid.Empty.ToString("N"), cost.GetProperty("Attempt").GetString());
        else if (commercial || evidence == "unpriced_conflicting_never_sent")
            Assert.True(Guid.TryParseExact(cost.GetProperty("Attempt").GetString(), "N", out _));
        else
            Assert.Equal(ticket.GetProperty("Id").GetString(), cost.GetProperty("Attempt").GetString());
        if (expectedAmount is { } expected)
            Assert.Equal((decimal)expected, cost.GetProperty("Amount").GetDecimal());
        else
            Assert.False(cost.TryGetProperty("Amount", out _));
        if (expectedKind == "provider_reported")
            Assert.Equal(evidence == "header" ? "header" : "json", cost.GetProperty("ReportedSource").GetString());
        if (expectedKind == "estimate")
        {
            Assert.Equal(100, cost.GetProperty("PromptTokens").GetInt64());
            Assert.Equal(40, cost.GetProperty("CompletionTokens").GetInt64());
            Assert.Equal(20, cost.GetProperty("CachedPromptTokens").GetInt64());
            Assert.Equal("configured_provider_rates", cost.GetProperty("EstimateSource").GetString());
            Assert.Equal(new DateTimeOffset(2026, 11, 29, 3, 33, 39, TimeSpan.Zero),
                cost.GetProperty("RatesAsOf").GetDateTimeOffset());
        }
    }

    [Fact]
    public void SessionCostMapsNonstandardUsageWithoutTreatingMissingCachedTokensAsZero()
    {
        using var response = new HttpResponseMessage();
        response.Headers.Add("X-Input", "100");
        var plan = ProviderAccountingPlan.Parse(new()
        {
            Models = new(StringComparer.Ordinal)
            {
                ["first"] = new() { InputPrice = 10_000_000, OutputPrice = 20_000_000, CacheReadPrice = 5_000_000, RatesAsOf = "2026-11-29T03:33:39Z" },
                ["second"] = new() { InputPrice = 15_000_000, OutputPrice = 20_000_000, CacheReadPrice = 8_000_000, RatesAsOf = "2026-11-29T03:33:39Z" },
            },
            Prompt = new() { Source = "header", Name = "X-Input", Unit = "tokens" },
            Completion = new() { Source = "json", Name = "metric.output", Unit = "tokens" },
            CacheRead = new() { Source = "json", Name = "metric.cached", Unit = "tokens" },
        })!;
        var account = new ProviderCostObservation(plan, response.Headers);
        using var missing = JsonDocument.Parse("""{"metric":{"output":40}}""");
        account.Observe(missing.RootElement, buffered: true);
        Assert.Equal("unknown", account.Complete("ticket", "fixture", "first").Kind);
        using var complete = JsonDocument.Parse("""{"metric":{"output":40,"cached":20}}""");
        account.Observe(complete.RootElement, buffered: true);
        var cost = account.Complete("ticket", "fixture", "first");
        Assert.Equal("estimate", cost.Kind);
        Assert.Equal(1700L, cost.Estimated);
        Assert.Equal(2160L, account.Complete("ticket", "fixture", "second").Estimated);
        Assert.Equal("unknown", account.Complete("ticket", "fixture", "unpriced").Kind);
        Assert.Equal("unknown", account.Complete("ticket", "fixture").Kind);
    }
}
