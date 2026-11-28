using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace Arboreal.InferenceRouter.Tests;

public sealed partial class DirectChatTransportTests
{
    [Theory(Timeout = 20_000)]
    [InlineData("provider")]
    [InlineData("account")]
    [InlineData("model")]
    [InlineData("key")]
    public async Task SharedLimitBlocksOnlyItsScopeAcrossAliases(string kind)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        var ct = deadline.Token;
        var received = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = new Capture(Standard)
        {
            Write = async context =>
            {
                received.TrySetResult();
                await release.Task.WaitAsync(context.RequestAborted);
                await context.Response.WriteAsync(Standard, context.RequestAborted);
            },
        };
        var alias = new Capture(Standard);
        var unrelated = new Capture(Standard);
        await using var firstApp = await first.StartAsync(ct);
        await using var aliasApp = await alias.StartAsync(ct);
        await using var unrelatedApp = await unrelated.StartAsync(ct);
        var text = Declaration(new(firstApp.Urls.Single()), name: "primary") + Limits("primary", kind + "_limit = 1") +
            Declaration(new(aliasApp.Urls.Single()), name: "alias", model: "copy", root: false)
                .Replace("test-reference", "rotated-reference", StringComparison.Ordinal) + Limits("alias") +
            Declaration(new(unrelatedApp.Urls.Single()), name: "other", model: "other", root: false)
                .Replace("account = \"example\"", "account = \"other-account\"", StringComparison.Ordinal);
        await using var app = await RouterAsync(RouterConfigLoader.Load(text), PermitAll(), ct);
        var core = app.Services.GetRequiredService<RouterCore>();
        using var handler = DirectHandler();
        using var client = ClientAt(app, handler);
        var primary = StatelessAsync(client, "public", ct);
        try
        {
            await received.Task.WaitAsync(ct);
            var pending = StatelessAsync(client, "copy", ct);
            await WaitForCommercialBlockAsync(core, "copy", "commercial_scope_capacity", ct);
            var wait = Assert.Single(core.Events.Replay(0), row => row.Model == "copy" && row.QueueDispatch?.Scope == kind);
            Assert.Same(wait.QueueDispatch, core.TryGetTicket(wait.TicketId!)?.QueueDispatch);
            var destination = Assert.Single(wait.QueueDispatch!.Alternatives);
            Assert.Equal("alias", destination.Engine);
            Assert.Equal("blocked", destination.State);
            Assert.Equal(kind, destination.Scope);
            using var independent = await StatelessAsync(client, "other", ct);
            Assert.Equal(HttpStatusCode.OK, independent.StatusCode);
            Assert.False(pending.IsCompleted);
            Assert.Same(wait.QueueDispatch, core.TryGetTicket(wait.TicketId!)?.QueueDispatch);
            using var detail = JsonDocument.Parse(await client.GetStringAsync("/admin/tickets/" + wait.TicketId, ct));
            Assert.Equal(wait.QueueDispatch.ObservationId, detail.RootElement.GetProperty("QueueDispatch").GetProperty("ObservationId").GetInt64());
            Assert.Empty(alias.Requests);
            Assert.Single(first.Requests);
            release.TrySetResult();
            using var original = await primary.WaitAsync(ct);
            using var second = await pending.WaitAsync(ct);
            Assert.Equal(HttpStatusCode.OK, original.StatusCode);
            Assert.Equal(HttpStatusCode.OK, second.StatusCode);
            Assert.Single(alias.Requests);
            Assert.Single(unrelated.Requests);
        }
        finally { release.TrySetResult(); }

        string Limits(string name, string extra = "") => $"\n[commercial_provider.{name}.limits]\n" +
            "provider_scope = \"shared-provider\"\nkey_scope = \"stable-key\"\n" + extra + "\n";
    }

    [Theory(Timeout = 20_000)]
    [InlineData("2", 2000)]
    [InlineData("bad-delay", 150)]
    [InlineData(null, 150)]
    [InlineData("0", 0)]
    [InlineData("Mon, 01 Jan 1900 00:00:00 GMT", 0)]
    public async Task Header429WakesOnlyItsAccountAtTheMonotonicDueTime(string? retryAfter, int due)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        var ct = deadline.Token;
        var never = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var rateLimit = new Capture(string.Empty)
        {
            Write = async context =>
            {
                context.Response.StatusCode = StatusCodes.Status429TooManyRequests;
                if (retryAfter is not null) context.Response.Headers.RetryAfter = retryAfter;
                await context.Response.WriteAsync("{\"error\":{\"code\":\"disguised\"}}", context.RequestAborted);
                await context.Response.Body.FlushAsync(context.RequestAborted);
                // The scope restriction and the refusal need only response headers.
                try { await never.Task.WaitAsync(context.RequestAborted); }
                catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested) { }
            },
        };
        var alias = new Capture(Standard);
        var other = new Capture(Standard);
        var privateBackend = new Capture(Standard)
        {
            Write = context => context.Request.Method == HttpMethods.Get
                ? context.Response.WriteAsync("{\"data\":[{\"id\":\"private-model\"}]}", context.RequestAborted)
                : context.Response.WriteAsync(Standard, context.RequestAborted),
        };
        await using var privateApp = await privateBackend.StartAsync(ct);
        await using var limitedApp = await rateLimit.StartAsync(ct);
        await using var aliasApp = await alias.StartAsync(ct);
        await using var otherApp = await other.StartAsync(ct);
        var text = Declaration(new(limitedApp.Urls.Single())) + """

            [commercial_provider.fixture.limits]
            missing_retry_ms = 150
            [commercial_provider.fixture.response.codes]
            disguised = "bad_request"
            """ + Declaration(new(aliasApp.Urls.Single()), name: "alias", model: "copy", root: false) +
            Declaration(new(otherApp.Urls.Single()), name: "other", model: "other", root: false)
                .Replace("account = \"example\"", "account = \"other-account\"", StringComparison.Ordinal) +
            PrivateEngine(new Uri(privateApp.Urls.Single()), "private-model");
        var clock = new ReadinessDeadlineTests.ManualClock();
        var permit = CapacityPermit(CommercialRecovery.EmptyFixture(), clock, routing: new(CommercialFallback.PaidNow, TimeSpan.Zero));
        await using var app = await RouterAsync(RouterConfigLoader.Load(text), permit, ct);
        var core = app.Services.GetRequiredService<RouterCore>();
        using var handler = DirectHandler();
        using var client = ClientAt(app, handler);
        try
        {
            using var response = await StatelessAsync(client, "public", ct);
            Assert.Equal(HttpStatusCode.TooManyRequests, response.StatusCode);
            Assert.Contains("commercial_rate_limited", await response.Content.ReadAsStringAsync(ct), StringComparison.Ordinal);
            Assert.Equal(due == 0 ? 0 : 1, core.GetStats().CommercialCapacity?.CoolingScopes);
            if (due == 0)
            {
                using var immediate = await StatelessAsync(client, "copy", ct);
                Assert.Equal(HttpStatusCode.OK, immediate.StatusCode);
                Assert.Single(alias.Requests);
                Assert.Equal(0, clock.ActiveTimers);
                return;
            }
            var pending = StatelessAsync(client, "copy", ct);
            await WaitForCommercialBlockAsync(core, "copy", "commercial_rate_backoff", ct);
            var wait = Assert.Single(core.Events.Replay(0), row => row.Model == "copy" && row.QueueDispatch?.Reason == "commercial_rate_backoff");
            using var independent = await StatelessAsync(client, "other", ct);
            using var local = await StatelessAsync(client, "private-model", ct);
            Assert.Equal(HttpStatusCode.OK, independent.StatusCode);
            Assert.Equal(HttpStatusCode.OK, local.StatusCode);
            Assert.Equal("private", (await TicketAsync(client, local, ct)).GetProperty("Engine").GetString());
            clock.AdvanceTo(due - 1);
            Assert.Same(wait.QueueDispatch, core.TryGetTicket(wait.TicketId!)?.QueueDispatch);
            Assert.Empty(alias.Requests);
            Assert.False(pending.IsCompleted);
            var activeTimers = clock.ActiveTimers;
            clock.AdvanceTo(due, fireTimers: false);
            var expired = Assert.IsType<TicketSnapshot>(core.TryGetTicket(wait.TicketId!));
            Assert.Null(expired.QueueDispatch);
            Assert.Null(expired.QueueWaitReason);
            Assert.Null(expired.QueueWaitScope);
            Assert.Equal(activeTimers, clock.ActiveTimers);
            Assert.Empty(alias.Requests);
            clock.AdvanceTo(due);
            using var eligible = await pending.WaitAsync(ct);
            Assert.Equal(HttpStatusCode.OK, eligible.StatusCode);
            Assert.Single(alias.Requests);
            Assert.Single(rateLimit.Requests);
        }
        finally { never.TrySetResult(); }
    }

    [Theory]
    [InlineData("0", "0", 0)]
    [InlineData("bad", "0", 0)]
    [InlineData("bad", "bad", 150)]
    [InlineData("0", "800", 800)]
    [InlineData("2", "0", 2000)]
    public void ValidMixedDelaysOutrankInvalidValuesAndNeverShortenExistingCooldown(string standard, string mapped, int due)
    {
        var origin = new Uri("http://127.0.0.1:14141");
        var text = Declaration(origin) + """

            [commercial_provider.fixture.limits]
            missing_retry_ms = 150
            [commercial_provider.fixture.response.retry_after]
            source = "header"
            name = "X-Wait"
            unit = "milliseconds"
            """;
        var config = RouterConfigLoader.Load(text);
        var provider = config.CommercialProviders["fixture"];
        var model = provider.Models["public"];
        var clock = new ReadinessDeadlineTests.ManualClock();
        using var capacity = new CommercialCapacity(config.CommercialProviders.Values, CommercialRecovery.EmptyFixture(), clock, static () => { });
        var attempt = Assert.IsType<CommercialCapacity.Attempt>(capacity.TryReserve(provider, model,
            new RouterTicket("one", "one", "public", clock.GetUtcNow())));
        var binding = new DirectChatBinding(attempt.Id, attempt.Writer, "one", provider, model, 1, "fixture-digest");
        Assert.True(attempt.TryAuthorize(binding, new(binding), CancellationToken.None));
        using var response = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
        Assert.True(response.Headers.TryAddWithoutValidation("Retry-After", standard));
        Assert.True(response.Headers.TryAddWithoutValidation("X-Wait", mapped));
        attempt.ObserveHeaders(response);
        attempt.ObserveMappedBackoff(new("available", 0));
        if (due == 0)
        {
            Assert.Null(capacity.Probe(provider, model));
            Assert.Equal(0, clock.ActiveTimers);
            return;
        }
        clock.AdvanceTo(due - 1);
        Assert.Equal("commercial_rate_backoff", capacity.Probe(provider, model)?.Reason);
        clock.AdvanceTo(due);
        Assert.Null(capacity.Probe(provider, model));
    }

    [Theory(Timeout = 20_000)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task InBandRateErrorWithMappedZeroKeepsTheLongerStandardRetry(bool stream)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        var ct = deadline.Token;
        var limited = new Capture(string.Empty, stream)
        {
            Write = context =>
            {
                context.Response.Headers.RetryAfter = "2";
                const string error = "{\"error\":{\"code\":\"quota\",\"retry_ms\":0}}";
                return context.Response.WriteAsync(stream ? "data: " + error + "\n\n" : error, context.RequestAborted);
            },
        };
        var alias = new Capture(Standard);
        await using var limitedApp = await limited.StartAsync(ct);
        await using var aliasApp = await alias.StartAsync(ct);
        var text = Declaration(new(limitedApp.Urls.Single())) + """

            [commercial_provider.fixture.response.codes]
            quota = "rate_limited"
            [commercial_provider.fixture.response.retry_after]
            source = "json"
            name = "error.retry_ms"
            unit = "milliseconds"
            """ + Declaration(new(aliasApp.Urls.Single()), name: "alias", model: "copy", root: false);
        var clock = new ReadinessDeadlineTests.ManualClock();
        await using var app = await RouterAsync(RouterConfigLoader.Load(text), CapacityPermit(CommercialRecovery.EmptyFixture(), clock), ct);
        var router = app.Services.GetRequiredService<RouterCore>();
        using var handler = DirectHandler();
        using var client = ClientAt(app, handler);
        using var refused = await SendAsync(client, Chat, Request("public", stream), ct);
        Assert.Contains("commercial_rate_limited", await refused.Content.ReadAsStringAsync(ct), StringComparison.Ordinal);
        var evidence = await TicketAsync(client, refused, ct);
        Assert.Equal(2000, Metric(evidence, "RetryAfterMilliseconds").GetProperty("Value").GetInt64());
        var next = StatelessAsync(client, "copy", ct);
        await WaitForCommercialBlockAsync(router, "copy", "commercial_rate_backoff", ct);
        clock.AdvanceTo(1999);
        Assert.Empty(alias.Requests);
        clock.AdvanceTo(2000);
        using var accepted = await next.WaitAsync(ct);
        Assert.Equal(HttpStatusCode.OK, accepted.StatusCode);
        Assert.Single(alias.Requests);
    }

    [Theory]
    [InlineData("Sun, 06 Nov 1994 08:49:37 GMT")]
    [InlineData("Sunday, 06-Nov-94 08:49:37 GMT")]
    [InlineData("Sun Nov  6 08:49:37 1994")]
    public void StandardAndLegacyHttpDatesShareTheRetryParser(string date)
    {
        using var response = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
        Assert.True(response.Headers.TryAddWithoutValidation("Retry-After", date));
        var observed = DirectChatRetryAfter.ReadHeaders(response.Headers, mapped: null,
            new DateTimeOffset(1994, 11, 6, 8, 49, 36, TimeSpan.Zero));
        Assert.Equal(new DirectChatMetric("available", 1000), observed);
    }

    [Fact]
    public async Task ThrowingMixedEngineFactoryLeavesRecoveryForOneSuccessfulOpening()
    {
        var origin = new Uri("http://127.0.0.1:14141");
        var config = RouterConfigLoader.Load(Declaration(origin) + PrivateEngine(origin, "private-model"));
        var recovery = CommercialRecovery.EmptyFixture();
        var capacities = new ReadinessDeadlineTests.ManualClock();
        var prepared = CapacityPermit(recovery, capacities, routing: new(CommercialFallback.PaidNow, TimeSpan.Zero));
        config.HttpHandlerFactory = static _ => throw new IOException("fixture factory failed during construction");
        Assert.Throws<IOException>(() => new RouterCore(config, null, null, capacities, directChat: prepared));
        Assert.False(recovery.IsClaimed);
        config.HttpHandlerFactory = static _ => new FakeEngineHandler { LoadedModels = ["private-model"] };
        await using var router = new RouterCore(config, null, null, capacities, directChat: prepared);
        router.Start();
        Assert.True(recovery.IsClaimed);
        Assert.Throws<RouterConfigException>(() => new RouterCore(config, null, null, capacities, directChat: prepared));
    }

    [Fact]
    public void TheRecoveryVectorIsValidatedBeforeItsOneUseClaim()
    {
        var origin = new Uri("http://127.0.0.1:14141");
        var fewer = RouterConfigLoader.Load(Declaration(origin));
        var complete = RouterConfigLoader.Load(Declaration(origin) + Declaration(origin, name: "another", root: false));
        var provider = complete.CommercialProviders["another"];
        var recovery = new CommercialRecovery(Guid.NewGuid(), [new(Guid.NewGuid(), CommercialScopeIdentity.For(provider, provider.Models["public"]))]);
        var clock = new ReadinessDeadlineTests.ManualClock();
        Assert.Throws<RouterConfigException>(() => new CommercialCapacity(fewer.CommercialProviders.Values, recovery, clock, static () => { }));
        using var active = new CommercialCapacity(complete.CommercialProviders.Values, recovery, clock, static () => { });
        Assert.Equal(1, active.Status().UnknownAttempts);
        Assert.Throws<RouterConfigException>(() => new CommercialCapacity(complete.CommercialProviders.Values, recovery, clock, static () => { }));
    }

    [Fact(Timeout = 20_000)]
    public async Task ServiceUnavailableWithACompleteErrorBodyStillRetainsUnknownAccountOccupancy()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        var ct = deadline.Token;
        var service = new Capture(string.Empty)
        {
            Write = context =>
            {
                context.Response.StatusCode = 503;
                return context.Response.WriteAsync("{\"error\":{\"code\":\"other\"}}", context.RequestAborted);
            },
        };
        var alias = new Capture(Standard);
        await using var failedApp = await service.StartAsync(ct);
        await using var aliasApp = await alias.StartAsync(ct);
        var text = Declaration(new(failedApp.Urls.Single())) + "\n[commercial_provider.fixture.limits]\naccount_limit = 1\n" +
            Declaration(new(aliasApp.Urls.Single()), name: "alias", model: "copy", root: false);
        await using var app = await RouterAsync(RouterConfigLoader.Load(text), PermitAll(), ct);
        var router = app.Services.GetRequiredService<RouterCore>();
        using var handler = DirectHandler();
        using var client = ClientAt(app, handler);
        using var first = await StatelessAsync(client, "public", ct);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, first.StatusCode);
        await WaitUntilAsync(() => router.Engines["fixture"].Inflight == 0, ct);
        Assert.Equal("unknown", (await TicketAsync(client, first, ct)).GetProperty("CommercialAttemptState").GetString());
        Assert.Equal(1, router.GetStats().CommercialCapacity?.UnknownAttempts);
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var pending = StatelessAsync(client, "copy", cancel.Token);
        await WaitForCommercialBlockAsync(router, "copy", "commercial_scope_capacity", ct);
        Assert.Empty(alias.Requests);
        await cancel.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await pending);
    }

    [Fact(Timeout = 25_000)]
    public async Task SocketCancellationAndResetCannotFreeUnknownOccupancyAndRecoveryRemainsClosedWithoutProof()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(18));
        var ct = deadline.Token;
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var socketClosed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = new Capture(string.Empty)
        {
            Write = async context =>
            {
                started.TrySetResult();
                try { await Task.Delay(Timeout.InfiniteTimeSpan, context.RequestAborted); }
                catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested) { socketClosed.TrySetResult(); }
            },
        };
        var alias = new Capture(Standard);
        await using var firstApp = await first.StartAsync(ct);
        await using var aliasApp = await alias.StartAsync(ct);
        var text = Declaration(new(firstApp.Urls.Single())) + """

            [commercial_provider.fixture.limits]
            account_limit = 1
            requests_per_window = 1
            window_ms = 100
            """ + Declaration(new(aliasApp.Urls.Single()), name: "alias", model: "copy", root: false);
        var config = RouterConfigLoader.Load(text);
        var clock = new ReadinessDeadlineTests.ManualClock();
        var recovery = CommercialRecovery.EmptyFixture();
        var bindings = new ConcurrentQueue<DirectChatBinding>();
        var permit = CapacityPermit(recovery, clock, bound => bindings.Enqueue(bound));
        Assert.Throws<RouterConfigException>(() => new RouterCore(config, null, null, clock,
            directChat: new ControlledDirectChat((_, _) => throw new InvalidOperationException(), (_, _) => throw new InvalidOperationException())));
        DirectChatBinding proof;
        await using (var app = await RouterAsync(config, permit, ct))
        {
            var core = app.Services.GetRequiredService<RouterCore>();
            var ticket = await core.EnqueueAsync("owner", new InferenceRequest
            {
                Model = "public", Options = new(), Body = Encoding.UTF8.GetBytes(Request("public")),
            }, ct);
            await started.Task.WaitAsync(ct);
            proof = Assert.Single(bindings);
            Assert.True(core.TryCancel(ticket.Id));
            await Assert.ThrowsAsync<RouterRequestException>(() => ticket.CompletionTask.WaitAsync(ct));
            await socketClosed.Task.WaitAsync(ct);
            await WaitUntilAsync(() => core.Engines["fixture"].Inflight == 0, ct);
            Assert.Equal("unknown", core.TryGetTicket(ticket.Id)?.CommercialAttemptState);
            Assert.Equal(1, core.GetStats().CommercialCapacity?.UnknownAttempts);
            clock.AdvanceTo(1000);
            Assert.Equal(1, core.GetStats().CommercialCapacity?.UnknownAttempts);
            Assert.Empty(alias.Requests);
        }
        Assert.Throws<RouterConfigException>(() => new RouterCore(config, null, null, clock, directChat: permit));
        var recovered = new CommercialRecovery(Guid.NewGuid(), [new(proof.Invocation, CommercialScopeIdentity.For(proof.Provider, proof.Model))]);
        var recoveredClock = new ReadinessDeadlineTests.ManualClock();
        await using var successor = await RouterAsync(config, CapacityPermit(recovered, recoveredClock), ct);
        var router = successor.Services.GetRequiredService<RouterCore>();
        using var handler = DirectHandler();
        using var client = ClientAt(successor, handler);
        var queued = StatelessAsync(client, "copy", ct);
        await WaitForCommercialBlockAsync(router, "copy", "commercial_rate_window", ct);
        recoveredClock.AdvanceTo(100);
        await WaitForCommercialBlockAsync(router, "copy", "commercial_scope_capacity", ct);
        Assert.False(router.ConfirmCommercialRetirementForTests(recovery.Writer, proof.Invocation));
        Assert.Empty(alias.Requests);
        Assert.True(router.ConfirmCommercialRetirementForTests(recovered.Writer, proof.Invocation));
        using var finished = await queued.WaitAsync(ct);
        Assert.Equal(HttpStatusCode.OK, finished.StatusCode);
        Assert.Equal(0, router.GetStats().CommercialCapacity?.UnknownAttempts);
        Assert.Single(alias.Requests);
        Assert.Single(first.Requests);
    }

    [Fact(Timeout = 20_000)]
    public async Task ReadyKnownCostBeatsUnknownAndBusyPreferredRouteDoesNotHideAlternative()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        var ct = deadline.Token;
        var received = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var preferred = new Capture(Standard)
        {
            Write = async context =>
            {
                received.TrySetResult();
                await finish.Task.WaitAsync(context.RequestAborted);
                await context.Response.WriteAsync(Standard, context.RequestAborted);
            },
        };
        var alternate = new Capture(Standard);
        await using var first = await preferred.StartAsync(ct);
        await using var second = await alternate.StartAsync(ct);
        var config = RouterConfigLoader.Load(Declaration(new(first.Urls.Single()), name: "z-known")
            .Replace("per_million = 15", "per_million = 0", StringComparison.Ordinal) + """

            [commercial_provider.z-known.limits]
            provider_limit = 1
            """ + Declaration(new(second.Urls.Single()), name: "a-unknown", root: false)
            .Replace("account = \"example\"", "account = \"other-account\"", StringComparison.Ordinal));
        await using var app = await RouterAsync(config, PermitAll(), ct);
        using var handler = DirectHandler();
        using var client = ClientAt(app, handler);
        var pending = StatelessAsync(client, "public", ct);
        try
        {
            await received.Task.WaitAsync(ct);
            Assert.Empty(alternate.Requests);
            using var next = await StatelessAsync(client, "public", ct);
            Assert.Equal(HttpStatusCode.OK, next.StatusCode);
            Assert.Equal("a-unknown", (await TicketAsync(client, next, ct)).GetProperty("Engine").GetString());
            Assert.False(pending.IsCompleted);
            finish.TrySetResult();
            using var original = await pending.WaitAsync(ct);
            Assert.Equal("z-known", (await TicketAsync(client, original, ct)).GetProperty("Engine").GetString());
            Assert.Single(preferred.Requests);
            Assert.Single(alternate.Requests);
        }
        finally { finish.TrySetResult(); }
    }

    [Theory(Timeout = 20_000)]
    [InlineData("private")]
    [InlineData("wait")]
    [InlineData("paid")]
    public async Task PriorityDoesNotGrantOrAccelerateCommercialFallback(string mode)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        var ct = deadline.Token;
        var paid = new Capture(Standard);
        var local = new Capture(Standard)
        {
            Write = context => context.Request.Method == HttpMethods.Get
                ? context.Response.WriteAsync("{\"data\":[{\"id\":\"public\"}]}", context.RequestAborted)
                : context.Response.WriteAsync(Standard, context.RequestAborted),
        };
        await using var first = await paid.StartAsync(ct);
        await using var second = await local.StartAsync(ct);
        var text = Declaration(new(first.Urls.Single())) + """

            [commercial_provider.fixture.limits]
            preference = -10
            """ + PrivateEngine(new(second.Urls.Single()), "public");
        var fallback = mode switch
        {
            "private" => CommercialFallback.PrivateOnly,
            "wait" => CommercialFallback.WaitForPrivate,
            _ => CommercialFallback.PaidNow,
        };
        var permit = CapacityPermit(CommercialRecovery.EmptyFixture(), TimeProvider.System,
            routing: new(fallback, TimeSpan.FromSeconds(4), privateEquivalences: new Dictionary<string, string>(StringComparer.Ordinal)
            { ["public"] = "fixture-revision" }));
        await using var app = await RouterAsync(RouterConfigLoader.Load(text), permit, ct);
        var router = app.Services.GetRequiredService<RouterCore>();
        await WaitUntilAsync(() => router.GetStats().Engines.Any(e => e.Engine == "private" && e.LoadedModels.Contains("public", StringComparer.Ordinal)), ct);
        using var handler = DirectHandler();
        using var client = ClientAt(app, handler);
        using var request = new HttpRequestMessage(HttpMethod.Post, Chat)
        {
            Content = new StringContent(Request("public"), Encoding.UTF8, "application/json"),
        };
        request.Headers.Add("X-Inference-Priority", "interactive:255");
        using var result = await client.SendAsync(request, ct);
        Assert.Equal(HttpStatusCode.OK, result.StatusCode);
        var sendsCommercial = fallback == CommercialFallback.PaidNow;
        Assert.Equal(sendsCommercial ? "fixture" : "private", (await TicketAsync(client, result, ct)).GetProperty("Engine").GetString());
        Assert.Equal(sendsCommercial ? 1 : 0, paid.Requests.Count);
    }

    [Theory(Timeout = 20_000)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PendingPriorityOnlyChangesTheOrderOfCompetingTickets(bool elevateSecond)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        var ct = deadline.Token;
        var capture = new Capture(Standard);
        await using var upstream = await capture.StartAsync(ct);
        var text = Declaration(new(upstream.Urls.Single())) + """

            [commercial_provider.fixture.limits]
            account_limit = 1
            """;
        var config = RouterConfigLoader.Load(text);
        var provider = config.CommercialProviders["fixture"];
        var occupied = Guid.NewGuid();
        var recovery = new CommercialRecovery(Guid.NewGuid(), [new(occupied, CommercialScopeIdentity.For(provider, provider.Models["public"]))]);
        var sender = new ConcurrentQueue<DirectChatBinding>();
        var permit = CapacityPermit(recovery, TimeProvider.System, sender.Enqueue);
        await using var app = await RouterAsync(config, permit, ct);
        var router = app.Services.GetRequiredService<RouterCore>();
        var request = new InferenceRequest { Model = "public", Options = new(), Body = Encoding.UTF8.GetBytes(Request("public")) };
        var first = await router.EnqueueAsync("first", request, ct);
        var second = await router.EnqueueAsync("second", request, ct);
        await WaitUntilAsync(() => router.TryGetTicket(first.Id)?.QueueWaitScope == "account" &&
            router.TryGetTicket(second.Id)?.QueueWaitScope == "account", ct);
        if (elevateSecond) router.SetThreadPriority("second", new(ThreadPriorityClass.Interactive, 255));
        Assert.Empty(sender);
        Assert.True(router.ConfirmCommercialRetirementForTests(recovery.Writer, occupied));
        await Task.WhenAll(first.CompletionTask, second.CompletionTask).WaitAsync(ct);
        Assert.Equal(elevateSecond ? new[] { second.Id, first.Id } : [first.Id, second.Id], sender.Select(static bound => bound.Ticket));
        Assert.All(sender, bound =>
        {
            Assert.Equal(provider, bound.Provider);
            Assert.Equal(recovery.Writer, bound.Writer);
        });
        Assert.Equal(2, capture.Requests.Count);
    }

    [Fact(Timeout = 20_000)]
    public async Task AWaitingPaidAlternativeBecomesEligibleOnlyAtTheOriginalWaitBoundary()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        var ct = deadline.Token;
        var capture = new Capture(Standard);
        await using var upstream = await capture.StartAsync(ct);
        var settings = RouterConfigLoader.Load(Declaration(new(upstream.Urls.Single())));
        var clock = new ReadinessDeadlineTests.ManualClock();
        var permit = CapacityPermit(CommercialRecovery.EmptyFixture(), clock,
            routing: new(CommercialFallback.WaitForPrivate, TimeSpan.FromMilliseconds(500)));
        await using var router = new RouterCore(settings, null, null, clock, directChat: permit);
        router.Start();
        var ticket = await router.EnqueueAsync("waiting", new InferenceRequest
        {
            Model = "public", Options = new(), Body = Encoding.UTF8.GetBytes(Request("public")),
        }, ct);
        await WaitForCommercialBlockAsync(router, "public", "commercial_wait_for_private", ct);
        router.SetThreadPriority("waiting", new(ThreadPriorityClass.Interactive, 255));
        clock.AdvanceTo(499);
        Assert.Empty(capture.Requests);
        Assert.False(ticket.CompletionTask.IsCompleted);
        clock.AdvanceTo(500);
        Assert.Equal(Standard, Encoding.UTF8.GetString(await ticket.CompletionTask.WaitAsync(ct)));
        Assert.Single(capture.Requests);
    }

    [Fact]
    public void ANewHeaderRestrictionFencesAnUnspentReservationAtFirstWrite()
    {
        var settings = RouterConfigLoader.Load(Declaration(new Uri("http://127.0.0.1:14141")));
        var provider = settings.CommercialProviders["fixture"];
        var model = provider.Models["public"];
        var clock = new ReadinessDeadlineTests.ManualClock();
        using var capacity = new CommercialCapacity(settings.CommercialProviders.Values, CommercialRecovery.EmptyFixture(), clock, static () => { });
        var first = Reserve("first");
        var pending = Reserve("pending");
        var firstBinding = new DirectChatBinding(first.Id, first.Writer, "first", provider, model, 1, "fixture-digest");
        Assert.True(first.TryAuthorize(firstBinding, new(firstBinding), CancellationToken.None));
        var pendingBinding = new DirectChatBinding(pending.Id, pending.Writer, "pending", provider, model, 2, "fixture-other-digest");
        var permit = new ControlledChatPermit(pendingBinding);
        using var refusal = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
        Assert.True(refusal.Headers.TryAddWithoutValidation("Retry-After", "1"));
        first.ObserveHeaders(refusal);
        Assert.False(pending.TryAuthorize(pendingBinding, permit, CancellationToken.None));
        pending.Finish(upstreamRetired: false);
        clock.AdvanceTo(1000);
        Assert.False(pending.TryAuthorize(pendingBinding, permit, CancellationToken.None));
        Assert.False(permit.Consumed);
        Assert.Equal(CommercialAttemptState.NeverSent, pending.State);

        CommercialCapacity.Attempt Reserve(string id) => Assert.IsType<CommercialCapacity.Attempt>(
            capacity.TryReserve(provider, model, new RouterTicket(id, id, "public", clock.GetUtcNow())));
    }

    [Fact]
    public void LimitsLoadFromGeneratedJsonAndConflictingStableScopeDeclarationsRefuse()
    {
        var origin = new Uri("http://127.0.0.1:14141");
        var json = JsonDeclaration(origin).Replace("\"enabled\":true", "\"enabled\":true,\"limits\":{\"provider_limit\":3,\"requests_per_window\":2,\"window_ms\":10,\"rate_scope\":\"key\"}", StringComparison.Ordinal);
        var limits = RouterConfigLoader.Load(json, isJson: true).CommercialProviders["fixture"].Limits;
        Assert.Equal(3, limits.ProviderLimit);
        Assert.Equal(CommercialScopeKind.Key, limits.RateScope);
        Assert.Equal(TimeSpan.FromMilliseconds(10), limits.RateWindow);
        Assert.Throws<RouterConfigException>(() => RouterConfigLoader.Load(json.Replace("requests_per_window", "unknown_limit", StringComparison.Ordinal), isJson: true));
        var conflicting = Declaration(origin) + "\n[commercial_provider.fixture.limits]\naccount_limit = 1\n" +
            Declaration(origin, name: "another", root: false) + "\n[commercial_provider.another.limits]\naccount_limit = 2\n";
        Assert.Throws<RouterConfigException>(() => RouterConfigLoader.Load(conflicting));
    }

    [Fact]
    public void HeaderAllowanceChargesUncoveredCommitmentsAndCannotBeRaisedByLaterOrStaleEvidence()
    {
        var text = Declaration(new Uri("http://127.0.0.1:14141")) + """

            [commercial_provider.fixture.limits]
            requests_per_window = 3
            window_ms = 100
            remaining_after_attempt_header = "X-Remaining"
            """;
        var config = RouterConfigLoader.Load(text);
        var provider = config.CommercialProviders["fixture"];
        var model = provider.Models["public"];
        var clock = new ReadinessDeadlineTests.ManualClock();
        var wakes = 0;
        using var capacity = new CommercialCapacity(config.CommercialProviders.Values, CommercialRecovery.EmptyFixture(), clock,
            () => Interlocked.Increment(ref wakes));
        var older = Possible("earlier");
        var recent = Possible("recent");
        Respond(older, "1");
        Assert.Equal("commercial_observed_rate_limit", capacity.Probe(provider, model)?.Reason);
        Respond(recent, "3");
        Respond(recent, "invalid");
        Assert.Equal("commercial_observed_rate_limit", capacity.Probe(provider, model)?.Reason);
        older.Finish(upstreamRetired: true);
        clock.AdvanceTo(100);
        Assert.Null(capacity.Probe(provider, model)?.Reason);
        var fresh = Possible("fresh");
        Respond(fresh, "0");
        Respond(recent, "3");
        Assert.Equal("commercial_observed_rate_limit", capacity.Probe(provider, model)?.Reason);
        Assert.True(wakes > 0);
        recent.Finish(upstreamRetired: true);
        fresh.Finish(upstreamRetired: true);
        clock.AdvanceTo(200);
        Assert.Null(capacity.Probe(provider, model)?.Reason);

        CommercialCapacity.Attempt Possible(string name)
        {
            var attempt = Assert.IsType<CommercialCapacity.Attempt>(capacity.TryReserve(provider, model,
                new RouterTicket(name, name, "public", clock.GetUtcNow())));
            var binding = new DirectChatBinding(attempt.Id, attempt.Writer, name, provider, model, 1, "fixture-digest");
            Assert.True(attempt.TryAuthorize(binding, new(binding), CancellationToken.None));
            return attempt;
        }

        static void Respond(CommercialCapacity.Attempt attempt, string remaining)
        {
            using var response = new HttpResponseMessage(HttpStatusCode.OK);
            Assert.True(response.Headers.TryAddWithoutValidation("X-Remaining", remaining));
            attempt.ObserveHeaders(response);
        }
    }

    [Theory(Timeout = 20_000)]
    [InlineData(400, 400, "commercial_provider_bad_request")]
    [InlineData(401, 502, "commercial_provider_authorization")]
    [InlineData(402, 402, "commercial_provider_billing")]
    [InlineData(403, 502, "commercial_provider_authorization")]
    [InlineData(404, 404, "commercial_provider_model_unavailable")]
    [InlineData(503, 503, "commercial_provider_unavailable")]
    public async Task ProviderHttpRefusalsStayDistinctAndNeverInventACooldown(int status, int returned, string code)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        var ct = deadline.Token;
        var capture = new Capture(Standard)
        {
            Write = context =>
            {
                context.Response.StatusCode = status;
                return context.Response.WriteAsync("{\"error\":{\"code\":\"conflict\",\"message\":\"untrusted detail\"}}", context.RequestAborted);
            },
        };
        await using var upstream = await capture.StartAsync(ct);
        var text = Declaration(new(upstream.Urls.Single())) + """

            [commercial_provider.fixture.response.codes]
            conflict = "rate_limited"
            """;
        await using var app = await RouterAsync(RouterConfigLoader.Load(text), PermitAll(), ct);
        using var handler = DirectHandler();
        using var client = ClientAt(app, handler);
        using var result = await StatelessAsync(client, "public", ct);
        Assert.Equal(returned, (int)result.StatusCode);
        var body = await result.Content.ReadAsStringAsync(ct);
        Assert.Contains(code, body, StringComparison.Ordinal);
        Assert.DoesNotContain("untrusted detail", body, StringComparison.Ordinal);
        Assert.Equal(0, app.Services.GetRequiredService<RouterCore>().GetStats().CommercialCapacity?.CoolingScopes);
    }

    private static string PrivateEngine(Uri origin, string model) => FormattableString.Invariant($$"""

        [engine.private]
        kind = "openai-compatible"
        endpoint = "{{origin.GetLeftPart(UriPartial.Authority)}}/v1"
        lifecycle_owner = "external"
        [engine.private.catalog.{{model}}]
        """);

    private static ControlledDirectChat CapacityPermit(CommercialRecovery recovery, TimeProvider clock,
        Action<DirectChatBinding>? binding = null, ControlledCommercialRouting? routing = null) =>
        new((_, _) => ValueTask.FromResult<ControlledChatCredential?>(new(1, "fixture-only")), (bound, _) =>
        {
            binding?.Invoke(bound);
            return ValueTask.FromResult<ControlledChatPermit?>(new(bound));
        }) { Recovery = recovery, CapacityClockForTests = clock, Routing = routing };

    private static async Task<HttpResponseMessage> StatelessAsync(HttpClient client, string model, CancellationToken ct)
    {
        using var body = new StringContent(Request(model), Encoding.UTF8, "application/json");
        return await client.PostAsync(Chat, body, ct);
    }

    private static Task WaitForCommercialBlockAsync(RouterCore core, string model, string reason, CancellationToken ct) =>
        WaitUntilAsync(() => core.Events.Replay(0).Any(row => row.Model == model && row.QueueDispatch?.Reason == reason), ct);

    private static async Task WaitUntilAsync(Func<bool> ready, CancellationToken ct)
    {
        while (!ready()) await Task.Delay(TimeSpan.FromMilliseconds(2), ct);
    }
}
