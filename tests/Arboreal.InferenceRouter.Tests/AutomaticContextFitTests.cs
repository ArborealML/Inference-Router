using System.Net;
using System.Text;
using System.Text.Json;
using Arboreal.InferenceRouter.Server;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using static Arboreal.InferenceRouter.Tests.NumericContextIngressTests;

namespace Arboreal.InferenceRouter.Tests;

public sealed class AutomaticContextFitTests
{
    private sealed class OriginalDeadlineClock : ReadinessDeadlineTests.ManualClock
    {
        public override DateTimeOffset GetUtcNow() => DateTimeOffset.UnixEpoch + TimeSpan.FromTicks(GetTimestamp());
    }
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
        // The ordinary advisory header cannot select or reject a route under native fit.
        request.Headers.Add("X-Inference-Preferred-Profile", "ignored,other");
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
        Assert.Null(ticket.PreferredProfile);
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
    public async Task ServiceDrainWaitsForCancelledFitTransportToRetire()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = timeout.Token;
        using var backend = new MayaFixture { HoldCount = true, HoldCancelledCount = true };
        await using var router = new RouterCore(MakeConfig(backend, enrolled: true, automatic: true));
        router.Start();
        var engine = router.Engines["maya"];
        Assert.True(await engine.ProbeHealthOnceAsync(ct));
        var waiting = await router.EnqueueAsync("fit", new InferenceRequest
        {
            Body = Encoding.UTF8.GetBytes(Chat),
            Model = "alias",
            Options = new() { AutomaticContextFit = true },
        }, ct);
        await backend.CountEntered.Task.WaitAsync(ct);
        try
        {
            Assert.True(router.TryBeginServiceDrain());
            Assert.True(router.CancelTicket(waiting));
            await backend.CountCancelled.Task.WaitAsync(ct);
            var error = await Assert.ThrowsAsync<RouterRequestException>(() => waiting.CompletionTask.WaitAsync(ct));
            Assert.Equal("cancelled", error.Code);
            Assert.Equal(0, engine.Inflight);
            Assert.Equal(0, engine.InferenceUses);
            Assert.True(engine.HasMayaPlan);
            var drained = router.WaitForServiceDrainAsync(ct);
            Assert.False(drained.IsCompleted);
            Assert.False(router.TryCommitServiceRestart(ct));
            backend.ReleaseCount.TrySetResult();
            await drained.WaitAsync(ct);
            Assert.True(router.TryCommitServiceRestart(ct));
            Assert.Empty(backend.InferenceBodies);
        }
        finally
        {
            backend.ReleaseCount.TrySetResult();
            router.EndServiceDrain();
        }
    }

    [Theory(Timeout = 20_000)]
    [InlineData(false, "fit", 20_000, "deadline_exceeded")]
    [InlineData(true, "fit", 20_000, "deadline_exceeded")]
    [InlineData(false, "send", 20_000, "deadline_exceeded")]
    [InlineData(true, "send", 20_000, "deadline_exceeded")]
    [InlineData(false, "engine", 20_000, "deadline_exceeded")]
    [InlineData(true, "engine", 20_000, "deadline_exceeded")]
    [InlineData(false, "engine", 40_000, "engine_timeout")]
    [InlineData(true, "engine", 40_000, "engine_timeout")]
    [InlineData(false, "cancel", 20_000, "cancelled")]
    public async Task FinalFitCannotCrossTheOriginalOwnedWriterDeadlineEvenWhenItsTimerIsLate(
        bool stream, string heldAt, int writerMs, string expected)
    {
        if (!OperatingSystem.IsLinux()) return;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = timeout.Token;
        using var backend = new MayaFixture { HoldCountAt = heldAt == "send" ? null : 2 };
        using var exchange = new HttpMessageInvoker(backend, disposeHandler: false);
        var builder = WebApplication.CreateSlimBuilder(["--urls=http://127.0.0.1:0"]);
        await using var upstream = builder.Build();
        upstream.Run(async ctx =>
        {
            using var call = new HttpRequestMessage(new HttpMethod(ctx.Request.Method), "http://127.0.0.1" + ctx.Request.Path);
            if (HttpMethods.IsPost(ctx.Request.Method)) call.Content = new StreamContent(ctx.Request.Body);
            if (ctx.Request.Headers.TryGetValue(MayaContextFit.NativeHeader, out var fit))
                call.Headers.Add(MayaContextFit.NativeHeader, fit.ToString());
            using var reply = await exchange.SendAsync(call, ctx.RequestAborted);
            ctx.Response.StatusCode = (int)reply.StatusCode;
            ctx.Response.ContentType = reply.Content.Headers.ContentType?.ToString();
            await reply.Content.CopyToAsync(ctx.Response.Body, ctx.RequestAborted);
        });
        await upstream.StartAsync(ct);
        var endpoint = new Uri(upstream.Urls.Single() + "/v1");
        const int engineMs = 30_000;
        var config = MakeConfig(backend, enrolled: true, endpoint, owned: true,
            responseTimeout: engineMs, streamBuffer: 4096, automatic: true);
        var directory = Directory.CreateTempSubdirectory("air-writer-fit-deadline-");
        try
        {
            using var store = await OwnedPolicyStore.OpenAsync(Path.Combine(directory.FullName, "policy"),
                new OwnedPrivatePolicyTests.Authority(), initialize: true, ct);
            var privatePolicy = new OwnedPrivatePolicy(store, [new("maya", endpoint, "/v1/models", "/props",
                PrivateDestinationCapability.Chat | PrivateDestinationCapability.Tokenize)]);
            var clock = new OriginalDeadlineClock();
            var engineClock = new ReadinessDeadlineTests.ManualClock();
            await using var router = new RouterCore(config, scheduler: null, events: new EventRing(), clock, ownedPolicy: privatePolicy);
            router.ResponseTimeoutClockForTests = engineClock;
            var handoff = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            if (heldAt == "send")
                router.BeforeAutomaticFitSendForTests = _ =>
                {
                    clock.AdvanceTo(writerMs, fireTimers: false);
                    handoff.TrySetResult();
                };
            router.Start();
            Assert.True(await router.CurrentGeneration.Engines["maya"].ProbeHealthOnceAsync(ct));
            var scope = new VerifiedInferenceScope("scope", OwnedInferencePermission.Inference | OwnedInferencePermission.Cancel,
                newRootIntent: "fit");
            var group = await router.ResolveOwnedPolicyAsync(scope, null, OwnedInferencePermission.Inference, mayCreate: true, ct);
            var deadline = clock.GetUtcNow() + TimeSpan.FromMilliseconds(writerMs);
            var action = new OwnedHttpAdmission(forwarded: true) { Deadline = deadline };
            var body = stream
                ? """{"model":"alias","messages":[{"role":"user","content":"fit"}],"max_tokens":32,"stream":true}"""u8.ToArray()
                : """{"model":"alias","messages":[{"role":"user","content":"fit"}],"max_tokens":32}"""u8.ToArray();
            // Pass the exact admission recorded by the protected middleware with
            // its callback held. The original, shorter cutoff still owns the send.
            var ticket = await router.EnqueueOwnedHttpAsync("client", new InferenceRequest
            {
                Body = body, Model = "alias", Stream = stream, Options = new() { AutomaticContextFit = true },
            }, new OwnedTicketPolicy(group, scope, PrivateDestinationCapability.Chat), ct, action);
            if (heldAt == "send") await handoff.Task.WaitAsync(ct);
            else
            {
                await backend.CountEntered.Task.WaitAsync(ct);
                Assert.Equal(TicketState.Executing, ticket.State);
                if (heldAt == "engine")
                {
                    clock.AdvanceTo(Math.Max(writerMs, engineMs), fireTimers: false);
                    engineClock.AdvanceTo(engineMs);
                }
                else
                {
                    clock.AdvanceTo(writerMs, fireTimers: false);
                    if (heldAt == "cancel") Assert.True(router.TryCancel(ticket.Id, group.Key));
                }
                if (heldAt == "fit") backend.ReleaseCount.TrySetResult();
            }
            Assert.Equal(2, backend.CountBodies.Count);
            var firstEffect = await Task.WhenAny(ticket.CompletionTask, backend.InferenceEntered.Task).WaitAsync(ct);
            Assert.Same(ticket.CompletionTask, firstEffect);
            Assert.Empty(backend.InferenceBodies);
            var refusal = await Assert.ThrowsAsync<RouterRequestException>(() => ticket.CompletionTask.WaitAsync(ct));
            Assert.Equal(expected, refusal.Code);
            if (heldAt == "send") Assert.NotEmpty(backend.ReadsAfterFinalCount);
            else Assert.Empty(backend.ReadsAfterFinalCount);
            backend.ReleaseCount.TrySetResult();
        }
        finally { directory.Delete(recursive: true); }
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
