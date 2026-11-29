using System.Net;
using System.Text;
using System.Text.Json;
using Arboreal.InferenceRouter.Server;
using Microsoft.Extensions.DependencyInjection;
using static Arboreal.InferenceRouter.Tests.NumericContextIngressTests;

namespace Arboreal.InferenceRouter.Tests;

public sealed class AutomaticContextFitTests
{
    [Theory(Timeout = 20_000)]
    [InlineData("v2:auto", false, 0, 33 + 8192 + 17 + 8)]
    [InlineData("v2:65536", false, 0, 65_536)]
    [InlineData("v2:auto", true, 0, 33 + 8192 + 17 + 8)]
    [InlineData("v2:65536", true, 4096, 65_536)]
    public async Task NormalHttpUsesTheSameFrozenBodyAndFreshNativePlan(string mode, bool stream, int streamBuffer, long required)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = timeout.Token;
        using var backend = new MayaFixture();
        await using var app = ServerApp.Build([], configPath: null, configOverride: MakeConfig(backend, enrolled: true,
            streamBuffer: streamBuffer, automatic: true));
        await app.StartAsync(ct);
        using var transport = new SocketsHttpHandler { UseProxy = false };
        using var http = new HttpClient(transport, disposeHandler: false) { BaseAddress = new Uri(app.Urls.Single()) };
        var router = app.Services.GetRequiredService<RouterCore>();
        Assert.True(await router.Engines["maya"].ProbeHealthOnceAsync(ct));
        using var catalog = await http.GetAsync("/admin/catalog", ct);
        using var advertised = JsonDocument.Parse(await catalog.Content.ReadAsByteArrayAsync(ct));
        Assert.Equal("numeric-fit-v2", advertised.RootElement.GetProperty("Engines")[0].GetProperty("Models")[0]
            .GetProperty("ContextProtocol").GetString());
        Assert.Equal("numeric-floor-v1", catalog.Headers.GetValues("X-Air-Context-Protocol").Single());
        Assert.Empty(backend.CountBodies);
        var body = stream ? Chat.Replace("\"stream\":false", "\"stream\":true", StringComparison.Ordinal) : Chat;
        using var request = Request(body, [mode]);
        using var response = await http.SendAsync(request, ct);
        var wire = await response.Content.ReadAsStringAsync(ct);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains("fixture response", wire, StringComparison.Ordinal);
        if (stream) Assert.Single(wire.Split('\n'), line => line == "data: [DONE]");
        var send = Assert.Single(backend.InferenceBodies);
        Assert.Equal(2, backend.CountBodies.Count);
        Assert.All(backend.CountBodies, measured => Assert.Equal(send, measured));
        Assert.Equal(new string('a', 64), Assert.Single(backend.NativePlans));
        using var projected = JsonDocument.Parse(send);
        Assert.Equal(Model, projected.RootElement.GetProperty("model").GetString());
        var ticket = Assert.IsType<TicketSnapshot>(router.TryGetTicket(response.Headers.GetValues("X-Inference-Ticket").Single()));
        Assert.Equal(required, ticket.RequiredContext);
        Assert.Equal(98_304, ticket.AllocatedContext);
        Assert.Equal(1, ticket.PhysicalSlots);
        Assert.Equal(1, ticket.AdmissionTarget);
    }

    [Theory(Timeout = 20_000)]
    [InlineData("native-body", 1, "v2:auto", 33, HttpStatusCode.ServiceUnavailable)]
    [InlineData("native-total", 1, "v2:auto", 33, HttpStatusCode.ServiceUnavailable)]
    [InlineData("native-fits", 1, "v2:auto", 33, HttpStatusCode.ServiceUnavailable)]
    [InlineData("native-drift", 2, "v2:auto", 33, HttpStatusCode.ServiceUnavailable)]
    [InlineData("native-invalid", 1, "v2:auto", 33, HttpStatusCode.BadRequest)]
    [InlineData("v1-only", 0, "v2:auto", 33, HttpStatusCode.ServiceUnavailable)]
    [InlineData("no-resident", 0, "v2:auto", 33, HttpStatusCode.ServiceUnavailable)]
    [InlineData("input", 1, "v2:65536", 90_088, HttpStatusCode.BadRequest)]
    [InlineData("floor", 1, "v2:131072", 33, HttpStatusCode.BadRequest)]
    public async Task InvalidEvidenceOrInsufficientWarmCapacityNeverSends(string condition, int counts, string mode, int input,
        HttpStatusCode expected)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = timeout.Token;
        using var backend = new MayaFixture { Count = input, Condition = condition,
            ResidentModel = condition == "no-resident" ? "another-model" : Model };
        await using var app = ServerApp.Build([], configPath: null, configOverride: MakeConfig(backend, enrolled: true,
            automatic: condition != "v1-only"));
        await app.StartAsync(ct);
        using var transport = new SocketsHttpHandler { UseProxy = false };
        using var http = new HttpClient(transport, disposeHandler: false) { BaseAddress = new Uri(app.Urls.Single()) };
        var router = app.Services.GetRequiredService<RouterCore>();
        Assert.True(await router.Engines["maya"].ProbeHealthOnceAsync(ct));
        using var request = Request(Chat, [mode]);
        using var response = await http.SendAsync(request, ct);
        var wire = await response.Content.ReadAsStringAsync(ct);
        Assert.Equal(expected, response.StatusCode);
        Assert.Contains(condition == "native-invalid" ? "invalid_context" :
            expected == HttpStatusCode.BadRequest ? "context_does_not_fit" : "context_fit_unavailable",
            wire, StringComparison.Ordinal);
        Assert.DoesNotContain("private upstream detail", wire, StringComparison.Ordinal);
        Assert.Equal(counts, backend.CountBodies.Count);
        Assert.Empty(backend.InferenceBodies);
    }

    [Theory(Timeout = 20_000)]
    [InlineData(60_000, 20_000, "deadline_exceeded")]
    [InlineData(10_000, 10_000, "engine_timeout")]
    public async Task HeldPreparationUsesTheEarlierCutoffWithoutSpendingCapacity(int engineBudget, int releaseAt, string code)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = timeout.Token;
        using var backend = new MayaFixture { HoldCount = true };
        var clock = new ReadinessDeadlineTests.ManualClock();
        await using var router = new RouterCore(MakeConfig(backend, enrolled: true, responseTimeout: engineBudget, automatic: true),
            scheduler: null, events: new EventRing(), clock);
        router.Start();
        Assert.True(await router.Engines["maya"].ProbeHealthOnceAsync(ct));
        var body = Encoding.UTF8.GetBytes(Chat);
        var waiting = await router.EnqueueAsync("fit", new InferenceRequest
        {
            Body = body,
            Model = "alias",
            Options = new() { AutomaticContextFit = true, MaxQueueTime = TimeSpan.FromSeconds(20) },
        }, ct);
        await backend.CountEntered.Task.WaitAsync(ct);
        Assert.Equal(0, router.Engines["maya"].Inflight);
        var ordinary = await router.EnqueueAsync("ordinary", new InferenceRequest { Body = body, Model = "alias", Options = new() }, ct);
        await ordinary.CompletionTask.WaitAsync(ct);
        Assert.Single(backend.InferenceBodies);
        clock.AdvanceTo(releaseAt, fireTimers: false);
        backend.ReleaseCount.TrySetResult();
        var error = await Assert.ThrowsAsync<RouterRequestException>(() => waiting.CompletionTask.WaitAsync(ct));
        Assert.Equal(code, error.Code);
        Assert.Single(backend.CountBodies);
        Assert.Single(backend.InferenceBodies);
        Assert.Empty(backend.NativePlans);
    }

    [Fact(Timeout = 20_000)]
    public async Task AReadyAlternateHasItsOwnFitWhileASmallerResidentIsBusy()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = timeout.Token;
        using var smaller = new MayaFixture { HoldInference = true };
        using var larger = new MayaFixture { Window = 131_072 };
        var baseline = MakeConfig(smaller, enrolled: true, automatic: true);
        var first = baseline.Engines["maya"];
        var config = new RouterConfig
        {
            Listen = baseline.Listen,
            DefaultModel = Model,
            AutoSwitch = false,
            HttpHandlerFactory = definition => definition.Name == "maya" ? smaller : larger,
            Engines = new Dictionary<string, EngineDefinition>
            {
                ["maya"] = first,
                ["z-larger"] = new()
                {
                    Name = "z-larger", Endpoint = new Uri("http://127.0.0.1:8/v1"), Kind = first.Kind,
                    Catalog = first.Catalog, Health = first.Health, ModelsEndpoint = first.ModelsEndpoint,
                    ResponseTimeoutMs = first.ResponseTimeoutMs, MayaContextFit = first.MayaContextFit,
                },
            },
        };
        await using var app = ServerApp.Build([], configPath: null, configOverride: config);
        await app.StartAsync(ct);
        using var transport = new SocketsHttpHandler { UseProxy = false };
        using var http = new HttpClient(transport, disposeHandler: false) { BaseAddress = new Uri(app.Urls.Single()) };
        var router = app.Services.GetRequiredService<RouterCore>();
        Assert.True(await router.Engines["maya"].ProbeHealthOnceAsync(ct));
        Assert.True(await router.Engines["z-larger"].ProbeHealthOnceAsync(ct));
        using var before = Request(Chat);
        var occupied = http.SendAsync(before, ct);
        try
        {
            await smaller.InferenceEntered.Task.WaitAsync(ct);
            using var request = Request(Chat, ["v2:auto"]);
            using var response = await http.SendAsync(request, ct);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Single(smaller.InferenceBodies);
            Assert.Empty(smaller.NativePlans);
            Assert.Single(larger.InferenceBodies);
            Assert.Equal(2, larger.CountBodies.Count);
            var ticket = Assert.IsType<TicketSnapshot>(router.TryGetTicket(response.Headers.GetValues("X-Inference-Ticket").Single()));
            Assert.Equal("z-larger", ticket.Engine);
            Assert.Equal(131_072, ticket.AllocatedContext);
        }
        finally { smaller.ReleaseInference.TrySetResult(); }
        using var original = await occupied.WaitAsync(ct);
        Assert.Equal(HttpStatusCode.OK, original.StatusCode);
    }
}
