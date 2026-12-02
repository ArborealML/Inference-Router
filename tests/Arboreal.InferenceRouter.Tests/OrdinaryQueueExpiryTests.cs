using System.IO.Pipelines;
using System.Net;
using System.Text;
using System.Text.Json;
using Arboreal.InferenceRouter.Server;
using Microsoft.Extensions.DependencyInjection;

namespace Arboreal.InferenceRouter.Tests;

public sealed class OrdinaryQueueExpiryTests
{
    private static readonly TimeSpan s_default = TimeSpan.FromSeconds(3_600);
    private static readonly TimeSpan s_maxTimerDelay = TimeSpan.FromMilliseconds(uint.MaxValue - 1);

    [Theory(Timeout = 20_000)]
    [InlineData("chat")]
    [InlineData("complete")]
    public async Task BufferedCliReportsTheRoutersQueueDeadline(string verb)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        var ct = timeout.Token;
        using var backend = new FakeEngineHandler { LoadedModels = ["other"] };
        var clock = new QueueClock();
        await using var app = ServerApp.Build(["--urls=http://127.0.0.1:0"], null, Config(backend), TimeProvider.System,
            startDispatcher: false, routerClock: clock);
        var router = app.Services.GetRequiredService<RouterCore>();
        Assert.True(await router.Engines["fixture"].ProbeHealthOnceAsync(ct));
        var recorded = new TaskCompletionSource<RouterTicket>(TaskCreationOptions.RunContinuationsAsynchronously);
        router.BeforeEnqueueEligibilityForTests = t => recorded.TrySetResult(t);
        await app.StartAsync(ct);
        var cli = CliCompletionProcessTests.RunCliAsync(verb,
            ["--server", app.Urls.Single(), "--model", "wanted", "--no-stream", "hello"], null, ct);
        var ticket = await recorded.Task.WaitAsync(ct);
        while (Volatile.Read(ref ticket.PendingEnqueuePublication)) await Task.Delay(1, ct);
        Assert.Equal(s_default.Ticks, clock.NextDue);
        clock.AdvanceTo(s_default.Ticks - 1);
        Assert.Equal(TicketState.Queued, ticket.State);
        Assert.False(cli.IsCompleted);

        clock.AdvanceTo(s_default.Ticks);
        var result = await cli.WaitAsync(ct);
        Assert.Equal(1, result.ExitCode);
        Assert.Empty(result.Stdout);
        const string prefix = "error 408: ";
        var error = Encoding.UTF8.GetString(result.Stderr);
        Assert.StartsWith(prefix, error, StringComparison.Ordinal);
        AssertDeadlineError(error[prefix.Length..]);
        Assert.Equal(0, backend.CompletionCalls);
        AssertQueueEnd(router, ticket, "request.failed");
    }

    [Theory(Timeout = 20_000)]
    [InlineData(false, false, false)]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    [InlineData(true, true, false)]
    [InlineData(false, true, true)]
    [InlineData(true, false, true)]
    public async Task OrdinaryHttpWithNoOptionExpiresByTimerAtExactlyOneHour(bool legacy, bool healthy, bool stream)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        var ct = timeout.Token;
        using var backend = new FakeEngineHandler { ModelsStatus = healthy ? 200 : 503, LoadedModels = ["other"] };
        var clock = new QueueClock();
        await using var app = ServerApp.Build(["--urls=http://127.0.0.1:0"], null, Config(backend), TimeProvider.System,
            startDispatcher: false, routerClock: clock);
        var router = app.Services.GetRequiredService<RouterCore>();
        var engine = router.Engines["fixture"];
        Assert.True(await engine.ProbeHealthOnceAsync(ct));
        Assert.Equal(healthy, engine.Capability.Healthy);
        var recorded = new TaskCompletionSource<RouterTicket>(TaskCreationOptions.RunContinuationsAsynchronously);
        router.BeforeEnqueueEligibilityForTests = t => recorded.TrySetResult(t);
        await app.StartAsync(ct);
        using var transport = new SocketsHttpHandler { UseProxy = false };
        using var client = new HttpClient(transport, disposeHandler: false) { BaseAddress = new Uri(app.Urls.Single()) };
        using var request = new HttpRequestMessage(HttpMethod.Post, legacy ? "/v1/completions" : "/v1/chat/completions")
        {
            Content = new StringContent((legacy ? "{\"model\":\"wanted\",\"prompt\":\"hello\"" :
                "{\"model\":\"wanted\",\"messages\":[{\"role\":\"user\",\"content\":\"hello\"}]") +
                (stream ? ",\"stream\":true}" : "}"), Encoding.UTF8, "application/json"),
        };
        var responseTask = client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        var ticket = await recorded.Task.WaitAsync(ct);
        while (Volatile.Read(ref ticket.PendingEnqueuePublication)) await Task.Delay(1, ct);
        Assert.False(router.TryDispatchOnce());

        // The router worker is parked. Only this timer delivers expiry.
        Assert.Equal(s_default.Ticks, clock.NextDue);
        clock.AdvanceTo(s_default.Ticks - 1);
        Assert.Equal(TicketState.Queued, ticket.State);
        Assert.Equal(1, router.GetStats().QueueDepths["wanted"]);
        if (stream) Assert.Equal(HttpStatusCode.OK, (await responseTask.WaitAsync(ct)).StatusCode);
        else Assert.False(responseTask.IsCompleted);
        clock.AdvanceTo(s_default.Ticks);

        using var response = await responseTask.WaitAsync(ct);
        var body = await response.Content.ReadAsStringAsync(ct);
        Assert.Equal(ticket.Id, Assert.Single(response.Headers.GetValues("X-Inference-Ticket")));
        if (stream)
        {
            Assert.Contains(": [router keepalive ", body, StringComparison.Ordinal);
            var frames = body.Split('\n').Where(static line => line.StartsWith("data:", StringComparison.Ordinal))
                .Select(static line => line["data:".Length..].Trim());
            Assert.Collection(frames, AssertDeadlineError, frame => Assert.Equal("[DONE]", frame));
        }
        else
        {
            Assert.Equal(HttpStatusCode.RequestTimeout, response.StatusCode);
            AssertDeadlineError(body);
        }
        Assert.Equal(0, backend.CompletionCalls);
        Assert.Equal(0, clock.ActiveTimers);
        Assert.DoesNotContain("wanted", router.GetStats().QueueDepths.Keys);
        AssertQueueEnd(router, ticket, "request.failed");

        var next = await router.EnqueueAsync("successor", SdkRequest(), ct);
        Assert.Equal(TicketState.Queued, next.State);
        Assert.True(router.TryCancel(next.Id));
        await Assert.ThrowsAsync<RouterRequestException>(() => next.CompletionTask);
    }

    [Theory]
    [InlineData(true, 3_600)]
    [InlineData(false, 3_600)]
    [InlineData(false, 1)]
    [InlineData(false, 7_200)]
    public async Task SdkScanUsesTheOriginalEffectiveWindowAfterPriorityAndUtcChanges(bool omitOptions, int seconds)
    {
        using var backend = new FakeEngineHandler();
        var clock = new QueueClock();
        await using var router = new RouterCore(Config(backend), null, null, clock);
        var options = omitOptions ? null : new RouterRequestOptions
        {
            MaxQueueTime = seconds == 3_600 ? null : TimeSpan.FromSeconds(seconds),
        };
        var ticket = await router.EnqueueAsync("first", SdkRequest(options));
        var due = TimeSpan.FromSeconds(seconds).Ticks;
        clock.AdvanceTo(due - 1, fireTimers: false);
        clock.UtcNow += TimeSpan.FromDays(20);
        router.RegisterThread("first", ThreadPriority.High());
        Assert.False(router.TryDispatchOnce());
        Assert.Equal(TicketState.Queued, ticket.State);
        Assert.Equal(due, clock.NextDue);
        clock.UtcNow -= TimeSpan.FromDays(40);
        clock.AdvanceTo(due, fireTimers: false);
        Assert.False(router.TryDispatchOnce());
        await CheckDeadlineAsync(ticket);
        AssertQueueEnd(router, ticket, "request.failed");
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(-10_000)]
    [InlineData(long.MinValue)]
    public async Task NonpositiveSdkWindowExpiresDuringPublicationWithoutArmingATimer(long ticks)
    {
        using var backend = new FakeEngineHandler();
        var clock = new QueueClock();
        await using var router = new RouterCore(Config(backend), null, null, clock);
        Assert.True(await router.Engines["fixture"].ProbeHealthOnceAsync(default));
        var expired = await router.EnqueueAsync("first", SdkRequest(new() { MaxQueueTime = TimeSpan.FromTicks(ticks) }));
        await CheckDeadlineAsync(expired);
        Assert.Equal(0, clock.ActiveTimers);
        Assert.False(router.TryDispatchOnce());
        Assert.Equal(0, backend.CompletionCalls);
        AssertQueueEnd(router, expired, "request.failed");
    }

    [Fact]
    public async Task LongTimerRearmsAgainstOriginalEnqueueAcrossTheSystemTimerLimit()
    {
        using var backend = new FakeEngineHandler();
        var clock = new QueueClock();
        await using var router = new RouterCore(Config(backend), null, null, clock);
        var full = s_maxTimerDelay + TimeSpan.FromSeconds(5);
        var ticket = await router.EnqueueAsync("first", SdkRequest(new() { MaxQueueTime = full }));
        Assert.Equal(s_maxTimerDelay.Ticks, clock.NextDue);
        clock.AdvanceTo(s_maxTimerDelay.Ticks);
        Assert.Equal(TicketState.Queued, ticket.State);
        Assert.Equal(full.Ticks, clock.NextDue);
        clock.AdvanceTo(full.Ticks - 1);
        Assert.Equal(TicketState.Queued, ticket.State);
        clock.AdvanceTo(full.Ticks);
        await CheckDeadlineAsync(ticket);
        AssertQueueEnd(router, ticket, "request.failed");
    }

    [Theory(Timeout = 15_000)]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CancellationAndExpiryKeepTheFirstClaimWhileEnqueueFeedIsHeld(bool expiresFirst)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        using var caller = new CancellationTokenSource();
        using var release = new ManualResetEventSlim();
        using var backend = new FakeEngineHandler();
        var clock = new QueueClock();
        await using var router = new RouterCore(Config(backend), null, null, clock);
        var held = new TaskCompletionSource<RouterTicket>(TaskCreationOptions.RunContinuationsAsynchronously);
        router.BeforeEnqueueFeedForTests = ticket =>
        {
            held.TrySetResult(ticket);
            release.Wait(timeout.Token);
        };
        var body = SdkRequest(stream: true);
        var pending = Task.Run(async () => await router.EnqueueHttpAsync("first", body, caller.Token), timeout.Token);
        var ticket = await held.Task.WaitAsync(timeout.Token);
        try
        {
            if (expiresFirst) clock.AdvanceTo(s_default.Ticks);
            await caller.CancelAsync();
            if (!expiresFirst) clock.AdvanceTo(s_default.Ticks);
            Assert.False(ticket.CompletionTask.IsCompleted);
            Assert.DoesNotContain(router.Events.Replay(0), entry => entry.TicketId == ticket.Id);
        }
        finally { release.Set(); }

        Assert.Same(ticket, await pending.WaitAsync(timeout.Token));
        var error = await Assert.ThrowsAsync<RouterRequestException>(() => ticket.CompletionTask);
        Assert.Equal(expiresFirst ? "deadline_exceeded" : "cancelled", error.Code);
        AssertQueueEnd(router, ticket, expiresFirst ? "request.failed" : "request.cancelled");
        Assert.Equal(0, backend.CompletionCalls);
        Assert.Equal(0, clock.ActiveTimers);
    }

    [Theory(Timeout = 15_000)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ADispatchBeforeTheBoundarySurvivesALateQueueCallbackBeforeFirstByte(bool stream)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        var ct = timeout.Token;
        using var backend = new FakeEngineHandler { HoldCompletions = true, LoadedModels = ["wanted"] };
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        backend.AfterHeldCompletionEnteredForTests = () => entered.TrySetResult();
        var clock = new QueueClock();
        await using var router = new RouterCore(Config(backend), null, null, clock);
        Assert.True(await router.Engines["fixture"].ProbeHealthOnceAsync(ct));
        var ticket = await router.EnqueueAsync("first", SdkRequest(stream: stream), ct);
        var pastCallback = clock.CaptureCallback();
        clock.AdvanceTo(TimeSpan.FromMinutes(5).Ticks);
        Assert.Equal(TicketState.Queued, ticket.State);
        Assert.False(ticket.CompletionTask.IsCompleted);
        clock.AdvanceTo(s_default.Ticks - 1, fireTimers: false);
        Assert.True(router.TryDispatchOnce());
        try
        {
            await entered.Task.WaitAsync(ct);
            Assert.False(ticket.CompletionTask.IsCompleted);
            clock.AdvanceTo(s_default.Ticks);
            pastCallback();
            Assert.Equal(TicketState.Executing, ticket.State);
            Assert.False(ticket.CompletionTask.IsCompleted);
            Assert.Equal(1, router.Engines["fixture"].Inflight);
        }
        finally { backend.ReleaseGate(); }

        await ticket.CompletionTask.WaitAsync(ct);
        Assert.Equal(1, backend.CompletionCalls);
        Assert.Equal(0, backend.CancelledCompletions);
        Assert.Equal(0, clock.ActiveTimers);
        AssertQueueEnd(router, ticket, "request.completed", selected: true);
    }

    [Fact(Timeout = 15_000)]
    public async Task ActiveSseRetainsItsEngineAndPublishesTheOriginalTerminalAfterQueueExpiry()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        var ct = timeout.Token;
        var upstream = new Pipe();
        using var stream = upstream.Reader.AsStream();
        using var probes = new FakeEngineHandler { LoadedModels = ["wanted"] };
        using var backend = new ActiveStreamHandler(probes, stream);
        var clock = new QueueClock();
        await using var router = new RouterCore(Config(backend), null, null, clock);
        Assert.True(await router.Engines["fixture"].ProbeHealthOnceAsync(ct));
        var ticket = await router.EnqueueAsync("first", SdkRequest(stream: true), ct);
        var stale = clock.CaptureCallback();
        clock.AdvanceTo(s_default.Ticks - 1, fireTimers: false);
        Assert.True(router.TryDispatchOnce());
        var channel = await ticket.StreamReady.WaitAsync(ct);
        Assert.NotNull(channel);
        var first = "data: {\"model\":\"wanted\",\"choices\":[{\"index\":0,\"delta\":{\"content\":\"first\"}}]}\n\n"u8.ToArray();
        await upstream.Writer.WriteAsync(first, ct);
        Assert.Equal(first, (await channel.Reader.ReadAsync(ct)).ToArray());
        clock.AdvanceTo(s_default.Ticks);
        stale();
        Assert.Equal(1, router.Engines["fixture"].Inflight);
        Assert.False(ticket.CompletionTask.IsCompleted);
        var terminal = "data: [DONE]\n\n"u8.ToArray();
        await upstream.Writer.WriteAsync(terminal, ct);
        await upstream.Writer.CompleteAsync();
        Assert.Equal(terminal, (await channel.Reader.ReadAsync(ct)).ToArray());
        await ticket.CompletionTask.WaitAsync(ct);
        AssertQueueEnd(router, ticket, "request.completed", selected: true);
    }

    private static RouterConfig Config(HttpMessageHandler backend) => new()
    {
        DefaultModel = "wanted",
        AutoSwitch = false,
        StreamBufferLimitBytes = 8192,
        Scheduler = new SchedulerConfig { MaxQueuePerModel = 1 },
        HttpHandlerFactory = _ => backend,
        Engines = new Dictionary<string, EngineDefinition>(StringComparer.Ordinal)
        {
            ["fixture"] = new()
            {
                Name = "fixture",
                Endpoint = new Uri("http://engine.invalid/v1/"),
                LifecycleOwner = EngineLifecycleOwner.External,
                Catalog = new Dictionary<string, EngineModelDefinition>(StringComparer.Ordinal) { ["wanted"] = new() { Name = "wanted" } },
            },
        },
    };

    private sealed class ActiveStreamHandler(FakeEngineHandler probes, Stream stream) : DelegatingHandler(probes)
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.Method != HttpMethod.Post) return base.SendAsync(request, cancellationToken);
            var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(stream) };
            response.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("text/event-stream");
            return Task.FromResult(response);
        }
    }

    private static InferenceRequest SdkRequest(RouterRequestOptions? options = null, bool stream = false) => new()
    {
        Model = "wanted",
        Body = stream ? """{"stream":true,"messages":[{"role":"user","content":"hello"}]}"""u8.ToArray() :
            """{"messages":[{"role":"user","content":"hello"}]}"""u8.ToArray(),
        Options = options!, // Runtime callers can pass null for the options object.
        Stream = stream,
    };

    private static void AssertDeadlineError(string json)
    {
        using var doc = JsonDocument.Parse(json);
        Assert.Equal("deadline_exceeded", doc.RootElement.GetProperty("error").GetProperty("code").GetString());
    }

    private static async Task CheckDeadlineAsync(RouterTicket ticket)
    {
        var error = await Assert.ThrowsAsync<RouterRequestException>(() => ticket.CompletionTask);
        Assert.Equal("deadline_exceeded", error.Code);
    }

    private static void AssertQueueEnd(RouterCore router, RouterTicket ticket, string terminal, bool selected = false)
    {
        var causal = router.Events.Replay(0).Where(entry => entry.TicketId == ticket.Id &&
            entry.Kind is "request.enqueued" or "request.selected" or "request.completed" or "request.failed" or "request.cancelled");
        Assert.Equal(selected ? ["request.enqueued", "request.selected", terminal] : ["request.enqueued", terminal],
            causal.Select(static entry => entry.Kind));
    }

    private sealed class QueueClock : ReadinessDeadlineTests.ManualClock
    {
        internal DateTimeOffset UtcNow { get; set; } = DateTimeOffset.UnixEpoch;
        public override DateTimeOffset GetUtcNow() => UtcNow;

        internal void AdvanceTo(long timestamp, bool fireTimers = true) => AdvanceToTicks(timestamp, fireTimers);

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            Assert.Equal(Timeout.InfiniteTimeSpan, dueTime);
            return base.CreateTimer(callback, state, dueTime, period);
        }
    }
}
