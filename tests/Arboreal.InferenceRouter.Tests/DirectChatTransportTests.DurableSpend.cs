using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace Arboreal.InferenceRouter.Tests;

public sealed partial class DirectChatTransportTests
{
    private const long MeteredMaximum = 7;

    [Fact(Timeout = 25_000)]
    public async Task HeldAccountPublicationOwnsNeitherEngineNorThreadAndOtherRoutesServe()
    {
        if (!OperatingSystem.IsLinux()) return;
        using var time = new CancellationTokenSource(TimeSpan.FromSeconds(16));
        var ct = time.Token;
        var alpha = new Capture(Standard);
        var beta = new Capture(Standard);
        var local = new Capture(Standard)
        {
            Write = context => context.Request.Method == HttpMethods.Get
                ? context.Response.WriteAsync("{\"data\":[{\"id\":\"private-model\"}]}", context.RequestAborted)
                : context.Response.WriteAsync(Standard, context.RequestAborted),
        };
        await using var alphaApp = await alpha.StartAsync(ct);
        await using var betaApp = await beta.StartAsync(ct);
        await using var localApp = await local.StartAsync(ct);
        var config = RouterConfigLoader.Load(MeteredDeclaration(new(alphaApp.Urls.Single())) +
            MeteredDeclaration(new(betaApp.Urls.Single()), "beta", "other", "other-account", root: false) +
            PrivateEngine(new(localApp.Urls.Single()), "private-model"));
        using var fixture = await SpendProof.CreateAsync(config, cancellationToken: ct);
        await using var store = await fixture.OpenAsync(initialize: true, ct);
        var issued = new ConcurrentQueue<DirectChatBinding>();
        var authority = SpendPermit(store, issue: binding =>
        {
            Assert.Contains(fixture.Read(binding.Provider.Account).Attempts, record => record.Attempt == binding.Invocation);
            issued.Enqueue(binding);
        }, routing: new(CommercialFallback.PaidNow, TimeSpan.Zero));
        await using var app = await RouterAsync(config, authority, ct);
        var router = app.Services.GetRequiredService<RouterCore>();
        using var handler = DirectHandler();
        using var client = ClientAt(app, handler);
        var hold = fixture.Authority.Hold("example");
        var first = SendMeteredAsync(client, "public", ct);
        try
        {
            await hold.Entered.Task.WaitAsync(ct);
            Assert.Empty(issued);
            Assert.Empty(alpha.Requests);
            Assert.Equal(0, router.Engines["fixture"].Inflight);
            Assert.Equal(MeteredMaximum, router.GetStats().CommercialLiability?.ProvisionalMicroUsd);
            await Assert.ThrowsAsync<IOException>(() => fixture.OpenAsync(initialize: false, ct));
            using var independent = await SendMeteredAsync(client, "other", ct);
            using var unmetered = await SendMeteredAsync(client, "private-model", ct);
            Assert.Equal(HttpStatusCode.OK, independent.StatusCode);
            Assert.Equal(HttpStatusCode.OK, unmetered.StatusCode);
            Assert.Single(issued);
            Assert.Equal("beta", issued.Single().Provider.Name);
            Assert.False(first.IsCompleted);
            hold.Release.TrySetResult();
            using var response = await first.WaitAsync(ct);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Single(alpha.Requests);
            Assert.Single(beta.Requests);
            await WaitUntilAsync(() => router.GetStats().CommercialLiability?.HeldAttempts == 0, ct);
            using var stats = await client.GetAsync("/admin/status", ct);
            var status = await stats.Content.ReadAsStringAsync(ct);
            Assert.Contains("\"UnresolvedMicroUsd\":14", status, StringComparison.Ordinal);
            Assert.DoesNotContain("other-account", status, StringComparison.Ordinal);
            Assert.DoesNotContain("test-reference", status, StringComparison.Ordinal);
        }
        finally { hold.Release.TrySetResult(); }
    }

    [Theory(Timeout = 25_000)]
    [InlineData("policy_first")]
    [InlineData("send_first")]
    [InlineData("credential_revoked")]
    public async Task DurableReservationAndCurrentPolicyAreBothRequiredAtFirstWrite(string ordering)
    {
        if (!OperatingSystem.IsLinux()) return;
        using var time = new CancellationTokenSource(TimeSpan.FromSeconds(16));
        var ct = time.Token;
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var sendFirst = ordering == "send_first";
        var capture = new Capture(Standard)
        {
            Write = async context =>
            {
                if (sendFirst)
                {
                    entered.TrySetResult();
                    await release.Task.WaitAsync(context.RequestAborted);
                }
                await context.Response.WriteAsync(Standard, context.RequestAborted);
            },
        };
        await using var upstream = await capture.StartAsync(ct);
        var config = RouterConfigLoader.Load(MeteredDeclaration(new(upstream.Urls.Single())));
        using var fixture = await SpendProof.CreateAsync(config, cancellationToken: ct);
        await using var store = await fixture.OpenAsync(initialize: true, ct);
        var permit = SpendPermit(store);
        if (!sendFirst)
            permit.BeforeConnectForTests = async (_, token) =>
            {
                entered.TrySetResult();
                await release.Task.WaitAsync(token);
            };
        await using var app = await RouterAsync(config, permit, ct);
        var router = app.Services.GetRequiredService<RouterCore>();
        using var handler = DirectHandler();
        using var client = ClientAt(app, handler);
        var running = SendMeteredAsync(client, "public", ct);
        try
        {
            await entered.Task.WaitAsync(ct);
            var armed = Assert.Single(fixture.Read("example").Attempts);
            Assert.Equal(CommercialSpendPhase.Armed, armed.Phase);
            Assert.Equal(MeteredMaximum, armed.MaximumMicroUsd);
            Assert.Equal(fixture.Enrollment.Group.Revision, armed.PolicyRevision);
            Assert.Equal(sendFirst ? 1 : 0, capture.Requests.Count);
            if (ordering == "credential_revoked") fixture.Authority.CredentialEpoch = 2;
            else await fixture.Policy.EscalateAsync(fixture.Enrollment.Group, "raise", armed.PolicyRevision, ct);
            release.TrySetResult();
            using var result = await running.WaitAsync(ct);
            Assert.Equal(sendFirst ? HttpStatusCode.OK : HttpStatusCode.ServiceUnavailable, result.StatusCode);
            Assert.Equal(sendFirst ? 1 : 0, capture.Requests.Count);
            await WaitUntilAsync(() => router.GetStats().CommercialLiability?.HeldAttempts == 0, ct);
            var final = Assert.Single(fixture.Read("example").Attempts);
            Assert.Equal(sendFirst ? CommercialSpendPhase.Armed : CommercialSpendPhase.NeverSent, final.Phase);
            Assert.True(final.UpstreamRetired);
            Assert.Equal(sendFirst ? MeteredMaximum : 0, router.GetStats().CommercialLiability?.UnresolvedMicroUsd);
        }
        finally { release.TrySetResult(); }
    }

    [Fact(Timeout = 25_000)]
    public async Task VerifiedSettlementAndRecentRateDebitBothSurviveRestart()
    {
        if (!OperatingSystem.IsLinux()) return;
        using var time = new CancellationTokenSource(TimeSpan.FromSeconds(16));
        var ct = time.Token;
        var capture = new Capture(Standard);
        await using var upstream = await capture.StartAsync(ct);
        var config = RouterConfigLoader.Load(MeteredDeclaration(new(upstream.Urls.Single())) + """

            [commercial_provider.fixture.limits]
            account_limit = 1
            requests_per_window = 1
            window_ms = 1000
            """);
        using var fixture = await SpendProof.CreateAsync(config, accountLimit: 10, cancellationToken: ct);
        CommercialSpendRecord recorded;
        Guid firstWriter;
        await using (var store = await fixture.OpenAsync(initialize: true, ct))
        {
            firstWriter = store.Writer;
            await using var app = await RouterAsync(config, SpendPermit(store), ct);
            var core = app.Services.GetRequiredService<RouterCore>();
            using var handler = DirectHandler();
            using var client = ClientAt(app, handler);
            using var response = await SendMeteredAsync(client, "public", ct);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            await WaitUntilAsync(() => core.GetStats().CommercialLiability?.HeldAttempts == 0, ct);
            recorded = Assert.Single(fixture.Read("example").Attempts);
            Assert.True(recorded.UpstreamRetired);
            Assert.Equal(MeteredMaximum, core.GetStats().CommercialLiability?.UnresolvedMicroUsd);
            var receipt = Receipt(recorded, amount: 2);
            await Assert.ThrowsAsync<RouterRequestException>(() => core.ReconcileCommercialSpendAsync(receipt, ct));
            fixture.Authority.Receipts.Add(receipt);
            Assert.Equal(2, (await core.ReconcileCommercialSpendAsync(receipt, ct)).SettledMicroUsd);
            Assert.Equal(2, (await core.ReconcileCommercialSpendAsync(receipt, ct)).SettledMicroUsd);
            Assert.Equal(0, core.GetStats().CommercialLiability?.UnresolvedMicroUsd);
        }
        var clock = new ReadinessDeadlineTests.ManualClock();
        await using var restored = await fixture.OpenAsync(initialize: false, ct);
        Assert.NotEqual(firstWriter, restored.Writer);
        await using var routerApp = await RouterAsync(config, SpendPermit(restored, clock), ct);
        var router = routerApp.Services.GetRequiredService<RouterCore>();
        Assert.Equal(2, router.GetStats().CommercialLiability?.SettledMicroUsd);
        Assert.Equal(0, router.GetStats().CommercialCapacity?.UnknownAttempts);
        using var transport = DirectHandler();
        using var nextClient = ClientAt(routerApp, transport);
        var next = SendMeteredAsync(nextClient, "public", ct);
        await WaitForCommercialBlockAsync(router, "public", "commercial_rate_window", ct);
        clock.AdvanceTo(999);
        Assert.Single(capture.Requests);
        Assert.False(next.IsCompleted);
        clock.AdvanceTo(1000);
        using var result = await next.WaitAsync(ct);
        Assert.Equal(HttpStatusCode.OK, result.StatusCode);
        Assert.Equal(2, capture.Requests.Count);
        Assert.Equal(recorded.Attempt, fixture.Read("example").Attempts[0].Attempt);
    }

    [Fact(Timeout = 25_000)]
    public async Task UncertainHeadAcknowledgmentRefusesWritesAndRestoresThePossibleCommitment()
    {
        if (!OperatingSystem.IsLinux()) return;
        using var time = new CancellationTokenSource(TimeSpan.FromSeconds(16));
        var ct = time.Token;
        var capture = new Capture(Standard);
        await using var upstream = await capture.StartAsync(ct);
        var config = RouterConfigLoader.Load(MeteredDeclaration(new(upstream.Urls.Single())));
        using var fixture = await SpendProof.CreateAsync(config, accountLimit: MeteredMaximum, cancellationToken: ct);
        await using (var store = await fixture.OpenAsync(initialize: true, ct))
        {
            fixture.Authority.AcknowledgeThenFail = "example";
            await using var app = await RouterAsync(config, SpendPermit(store), ct);
            var router = app.Services.GetRequiredService<RouterCore>();
            using var handler = DirectHandler();
            using var client = ClientAt(app, handler);
            using var refused = await SendMeteredAsync(client, "public", ct);
            Assert.Equal(HttpStatusCode.ServiceUnavailable, refused.StatusCode);
            Assert.Empty(capture.Requests);
            Assert.Equal(1, router.GetStats().CommercialLiability?.UncertainAccounts);
            Assert.Equal(MeteredMaximum, router.GetStats().CommercialLiability?.ProvisionalMicroUsd);
        }
        await using var restored = await fixture.OpenAsync(initialize: false, ct);
        await using var nextApp = await RouterAsync(config, SpendPermit(restored), ct);
        var next = nextApp.Services.GetRequiredService<RouterCore>();
        Assert.Equal(MeteredMaximum, next.GetStats().CommercialLiability?.UnresolvedMicroUsd);
        Assert.Equal(1, next.GetStats().CommercialCapacity?.UnknownAttempts);
        var prior = Assert.Single(fixture.Read("example").Attempts);
        var proof = Receipt(prior, amount: 0, neverSent: true);
        fixture.Authority.Receipts.Add(proof);
        Assert.Equal(CommercialSpendPhase.NeverSent, (await next.ReconcileCommercialSpendAsync(proof, ct)).Phase);
        Assert.Equal(0, next.GetStats().CommercialCapacity?.UnknownAttempts);
        Assert.Equal(0, next.GetStats().CommercialLiability?.UnresolvedMicroUsd);
        Assert.Empty(capture.Requests);
    }

    [Fact(Timeout = 25_000)]
    public async Task UnboundedControlsRefuseAndBudgetBlockedPreferredRouteLeavesEligibleAlternate()
    {
        if (!OperatingSystem.IsLinux()) return;
        using var time = new CancellationTokenSource(TimeSpan.FromSeconds(16));
        var ct = time.Token;
        var primary = new Capture(Standard);
        var alternate = new Capture(Standard);
        await using var first = await primary.StartAsync(ct);
        await using var second = await alternate.StartAsync(ct);
        var config = RouterConfigLoader.Load(MeteredDeclaration(new(first.Urls.Single())) + """

            [commercial_provider.fixture.limits]
            preference = -10
            """ + MeteredDeclaration(new(second.Urls.Single()), "another", "public", "other-account", root: false));
        using var fixture = await SpendProof.CreateAsync(config, accountLimit: MeteredMaximum - 1,
            otherLimit: MeteredMaximum, cancellationToken: ct);
        await using var store = await fixture.OpenAsync(initialize: true, ct);
        await using var app = await RouterAsync(config, SpendPermit(store), ct);
        using var handler = DirectHandler();
        using var client = ClientAt(app, handler);
        foreach (var body in new[] { Request("public"), MeteredBody("public").Insert(1, "\"n\":2,"),
            MeteredBody("public").Insert(1, "\"tools\":[],"), MeteredBody("public").Replace(":10", ":900001", StringComparison.Ordinal) })
        {
            using var refused = await SendMeteredAsync(client, "public", body, ct);
            Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
            Assert.Contains("commercial_charge_unbounded", await refused.Content.ReadAsStringAsync(ct), StringComparison.Ordinal);
        }
        Assert.Empty(primary.Requests);
        Assert.Empty(alternate.Requests);
        using var allowed = await SendMeteredAsync(client, "public", ct);
        Assert.Equal(HttpStatusCode.OK, allowed.StatusCode);
        Assert.Equal("another", (await TicketAsync(client, allowed, ct)).GetProperty("Engine").GetString());
        Assert.Empty(primary.Requests);
        Assert.Single(alternate.Requests);
        var router = app.Services.GetRequiredService<RouterCore>();
        await WaitUntilAsync(() => router.GetStats().CommercialLiability?.HeldAttempts == 0, ct);
        Assert.Empty(fixture.Read("example").Attempts);
        Assert.Single(fixture.Read("other-account").Attempts);
    }

    [Fact(Timeout = 25_000)]
    public async Task TimedOutPreparationAndRouterShutdownKeepTheWriterThroughLatePublication()
    {
        if (!OperatingSystem.IsLinux()) return;
        using var time = new CancellationTokenSource(TimeSpan.FromSeconds(16));
        var ct = time.Token;
        var capture = new Capture(Standard);
        await using var upstream = await capture.StartAsync(ct);
        var config = RouterConfigLoader.Load(MeteredDeclaration(new(upstream.Urls.Single())));
        using var fixture = await SpendProof.CreateAsync(config, cancellationToken: ct);
        await using var store = await fixture.OpenAsync(initialize: true, ct);
        await using var app = await RouterAsync(config, SpendPermit(store), ct);
        var router = app.Services.GetRequiredService<RouterCore>();
        router.CommercialSpendPreparationLimitForTests = TimeSpan.FromMilliseconds(300);
        var hold = fixture.Authority.Hold("example");
        using var handler = DirectHandler();
        using var client = ClientAt(app, handler);
        var running = SendMeteredAsync(client, "public", ct);
        try
        {
            await hold.Entered.Task.WaitAsync(ct);
            using var refused = await running.WaitAsync(ct);
            Assert.Equal(HttpStatusCode.ServiceUnavailable, refused.StatusCode);
            Assert.Empty(capture.Requests);
            Assert.Equal(MeteredMaximum, router.GetStats().CommercialLiability?.ProvisionalMicroUsd);
            await router.DisposeAsync();
            var drained = store.DisposeAsync().AsTask();
            Assert.False(drained.IsCompleted);
            await Assert.ThrowsAsync<IOException>(() => fixture.OpenAsync(initialize: false, ct));
            hold.Release.TrySetResult();
            await drained.WaitAsync(ct);
            var retired = Assert.Single(fixture.Read("example").Attempts);
            Assert.Equal(CommercialSpendPhase.NeverSent, retired.Phase);
            await using var reopened = await fixture.OpenAsync(initialize: false, ct);
            Assert.Equal(0, reopened.Status().UnresolvedMicroUsd);
            Assert.Empty(capture.Requests);
        }
        finally { hold.Release.TrySetResult(); }
    }

    [Fact(Timeout = 25_000)]
    public async Task LostResponseRestoresOccupancyAndLiabilityAndNeverReplaysTheOriginal()
    {
        if (!OperatingSystem.IsLinux()) return;
        using var time = new CancellationTokenSource(TimeSpan.FromSeconds(16));
        var ct = time.Token;
        var invocations = 0;
        var capture = new Capture(Standard)
        {
            Write = async context =>
            {
                if (Interlocked.Increment(ref invocations) == 1) context.Abort();
                else await context.Response.WriteAsync(Standard, context.RequestAborted);
            },
        };
        await using var upstream = await capture.StartAsync(ct);
        var config = RouterConfigLoader.Load(MeteredDeclaration(new(upstream.Urls.Single())) + "\n[commercial_provider.fixture.limits]\naccount_limit = 1\n");
        using var fixture = await SpendProof.CreateAsync(config, accountLimit: 10, cancellationToken: ct);
        CommercialSpendRecord prior;
        await using (var store = await fixture.OpenAsync(initialize: true, ct))
        {
            await using var app = await RouterAsync(config, SpendPermit(store), ct);
            var router = app.Services.GetRequiredService<RouterCore>();
            using var handler = DirectHandler();
            using var client = ClientAt(app, handler);
            using var failed = await SendMeteredAsync(client, "public", ct);
            Assert.Equal(HttpStatusCode.BadGateway, failed.StatusCode);
            await WaitUntilAsync(() => router.GetStats().CommercialLiability?.HeldAttempts == 0, ct);
            prior = Assert.Single(fixture.Read("example").Attempts);
            Assert.False(prior.UpstreamRetired);
            Assert.Equal("unknown", (await TicketAsync(client, failed, ct)).GetProperty("CommercialAttemptState").GetString());
            Assert.Equal(1, router.GetStats().CommercialCapacity?.UnknownAttempts);
        }
        await using var restored = await fixture.OpenAsync(initialize: false, ct);
        await using var newApp = await RouterAsync(config, SpendPermit(restored), ct);
        var core = newApp.Services.GetRequiredService<RouterCore>();
        Assert.Equal(1, core.GetStats().CommercialCapacity?.UnknownAttempts);
        Assert.Equal(MeteredMaximum, core.GetStats().CommercialLiability?.UnresolvedMicroUsd);
        Assert.Single(capture.Requests);
        var verified = Receipt(prior, amount: 2) with { RateHoldTicks = 0 };
        fixture.Authority.Receipts.Add(verified);
        await core.ReconcileCommercialSpendAsync(verified, ct);
        using var nextHandler = DirectHandler();
        using var nextClient = ClientAt(newApp, nextHandler);
        using var replacement = await SendMeteredAsync(nextClient, "public", ct);
        Assert.Equal(HttpStatusCode.OK, replacement.StatusCode);
        Assert.Equal(2, capture.Requests.Count);
        var attempts = fixture.Read("example").Attempts;
        Assert.Equal(2, attempts.Length);
        Assert.NotEqual(attempts[0].Attempt, attempts[1].Attempt);
    }

    [Fact(Timeout = 25_000)]
    public async Task ASettledAttemptAcceptsLaterRetirementWithoutReplacingBilling()
    {
        if (!OperatingSystem.IsLinux()) return;
        using var time = new CancellationTokenSource(TimeSpan.FromSeconds(16));
        var ct = time.Token;
        var capture = new Capture(Standard) { Write = context => { context.Abort(); return Task.CompletedTask; } };
        await using var upstream = await capture.StartAsync(ct);
        var config = RouterConfigLoader.Load(MeteredDeclaration(new(upstream.Urls.Single())) +
            "\n[commercial_provider.fixture.limits]\naccount_limit = 1\n");
        using var fixture = await SpendProof.CreateAsync(config, accountLimit: 20, cancellationToken: ct);
        CommercialSpendReceipt settled;
        CommercialSpendReceipt retired;
        string? settlementStamp;
        await using (var store = await fixture.OpenAsync(initialize: true, ct))
        {
            await using var app = await RouterAsync(config, SpendPermit(store), ct);
            var router = app.Services.GetRequiredService<RouterCore>();
            using var handler = DirectHandler();
            using var client = ClientAt(app, handler);
            using var lost = await SendMeteredAsync(client, "public", ct);
            Assert.Equal(HttpStatusCode.BadGateway, lost.StatusCode);
            await WaitUntilAsync(() => router.GetStats().CommercialLiability?.HeldAttempts == 0, ct);
            var prior = Assert.Single(fixture.Read("example").Attempts);
            settled = Receipt(prior, amount: 2) with { UpstreamRetired = false };
            retired = settled with { EvidenceId = "fixture-retirement", UpstreamRetired = true };
            fixture.Authority.Receipts.Add(settled);
            fixture.Authority.Receipts.Add(retired);
            var financial = await router.ReconcileCommercialSpendAsync(settled, ct);
            settlementStamp = financial.ReceiptStamp;
            Assert.Equal(2, financial.SettledMicroUsd);
            Assert.False(financial.UpstreamRetired);
            Assert.Equal(1, router.GetStats().CommercialCapacity?.UnknownAttempts);
        }
        await using (var store = await fixture.OpenAsync(initialize: false, ct))
        {
            await using var app = await RouterAsync(config, SpendPermit(store), ct);
            var router = app.Services.GetRequiredService<RouterCore>();
            Assert.Equal(1, router.GetStats().CommercialCapacity?.UnknownAttempts);
            var opposing = retired with { Billing = new(0, 2, 0, 0) };
            fixture.Authority.Receipts.Add(opposing);
            await Assert.ThrowsAsync<RouterRequestException>(() => router.ReconcileCommercialSpendAsync(opposing, ct));
            var hold = fixture.Authority.Hold("example");
            var release = router.ReconcileCommercialSpendAsync(retired, ct);
            try
            {
                if (await Task.WhenAny(hold.Entered.Task, release).WaitAsync(ct) == release) await release;
                Assert.Equal(1, router.GetStats().CommercialCapacity?.UnknownAttempts);
                Assert.False(Assert.Single(fixture.Read("example").Attempts).UpstreamRetired);
            }
            finally { hold.Release.TrySetResult(); }
            var updated = await release.WaitAsync(ct);
            Assert.True(updated.UpstreamRetired);
            Assert.Equal(settlementStamp, updated.ReceiptStamp);
            Assert.NotNull(updated.RetirementReceiptStamp);
            Assert.Equal(settled.Billing, updated.Billing);
            Assert.Equal(2, updated.SettledMicroUsd);
            Assert.Equal(0, router.GetStats().CommercialCapacity?.UnknownAttempts);
            var sequence = fixture.Read("example").Sequence;
            Assert.Equal(updated, await router.ReconcileCommercialSpendAsync(retired, ct));
            Assert.Equal(updated, await router.ReconcileCommercialSpendAsync(settled, ct));
            Assert.Equal(sequence, fixture.Read("example").Sequence);
        }
        await using var reopened = await fixture.OpenAsync(initialize: false, ct);
        await using var reopenedApp = await RouterAsync(config, SpendPermit(reopened), ct);
        var reopenedRouter = reopenedApp.Services.GetRequiredService<RouterCore>();
        Assert.Equal(0, reopenedRouter.GetStats().CommercialCapacity?.UnknownAttempts);
        Assert.Equal(1, reopenedRouter.GetStats().CommercialCapacity?.UncertainRateScopes);
        Assert.Equal(2, reopenedRouter.GetStats().CommercialLiability?.SettledMicroUsd);
        Assert.Single(capture.Requests);
    }

    [Theory(Timeout = 25_000)]
    [InlineData("account", "confirmed", "header")]
    [InlineData("model", "confirmed", "header")]
    [InlineData("key", "confirmed", "header")]
    [InlineData("account", "acknowledgment_lost", "header")]
    [InlineData("model", "commit_unproved", "header")]
    [InlineData("model", "confirmed", "buffered")]
    [InlineData("key", "confirmed", "stream")]
    public Task LongRetryAfterSurvivesReopenBeyondTheRateWindow(string scope, string publication, string responseMode) =>
        VerifyLongRetryAfterReopenAsync(scope, publication, responseMode);

    [Theory(Timeout = 25_000)]
    [InlineData(1_000)]
    [InlineData(60_000)]
    [InlineData(120_000)]
    public Task ReopenedRateDeadlineSurvivesTimerRegistrationSkew(int registrationAt) =>
        VerifyLongRetryAfterReopenAsync("model", "commit_unproved", "header", registrationAt);

    private static async Task VerifyLongRetryAfterReopenAsync(string scope, string publication, string responseMode,
        int? registrationAt = null)
    {
        if (!OperatingSystem.IsLinux()) return;
        using var time = new CancellationTokenSource(TimeSpan.FromSeconds(16));
        var ct = time.Token;
        Action? beforeRefusal = null;
        var headerOnly = responseMode == "header";
        var stream = responseMode == "stream";
        var provider = new Capture(Standard, stream)
        {
            Write = context =>
            {
                beforeRefusal?.Invoke();
                context.Response.Headers.RetryAfter = "120";
                if (headerOnly)
                {
                    context.Response.StatusCode = StatusCodes.Status429TooManyRequests;
                    return Task.CompletedTask;
                }
                const string error = "{\"error\":{\"code\":\"quota\",\"retry_ms\":0}}";
                return context.Response.WriteAsync(stream ? "data: " + error + "\n\n" : error, context.RequestAborted);
            },
        };
        var alias = new Capture(Standard);
        var independent = new Capture(Standard);
        await using var upstream = await provider.StartAsync(ct);
        await using var related = await alias.StartAsync(ct);
        await using var separate = await independent.StartAsync(ct);
        var config = RouterConfigLoader.Load(MeteredDeclaration(new(upstream.Urls.Single())) + $"""

            [commercial_provider.fixture.limits]
            rate_scope = "{scope}"
            requests_per_window = 1
            window_ms = 1000
            [commercial_provider.fixture.response.codes]
            quota = "rate_limited"
            [commercial_provider.fixture.response.retry_after]
            source = "json"
            name = "error.retry_ms"
            unit = "milliseconds"
            """ + MeteredDeclaration(new(related.Urls.Single()), "alias", "copy", root: false) +
            MeteredDeclaration(new(separate.Urls.Single()), "another", "other", "other-account", root: false));
        using var fixture = await SpendProof.CreateAsync(config, cancellationToken: ct);
        beforeRefusal = publication switch
        {
            "acknowledgment_lost" => () => fixture.Authority.AcknowledgeThenFail = "example",
            "commit_unproved" => () => fixture.Authority.RefuseAdvance = "example",
            _ => null,
        };
        await using (var store = await fixture.OpenAsync(initialize: true, ct))
        {
            await using var app = await RouterAsync(config, SpendPermit(store), ct);
            var router = app.Services.GetRequiredService<RouterCore>();
            using var handler = DirectHandler();
            using var client = ClientAt(app, handler);
            var request = stream ? MeteredBody("public").Insert(1, "\"stream\":true,") : null;
            using var refused = await SendMeteredAsync(client, "public", request, ct);
            Assert.Contains("commercial_rate_limited", await refused.Content.ReadAsStringAsync(ct), StringComparison.Ordinal);
            await WaitUntilAsync(() => router.GetStats().CommercialLiability?.HeldAttempts == 0, ct);
            Assert.Equal(headerOnly && publication == "confirmed", Assert.Single(fixture.Read("example").Attempts).UpstreamRetired);
            Assert.Equal(publication == "confirmed" ? 0 : 1, router.GetStats().CommercialLiability?.UncertainAccounts);
            Assert.Equal(1, router.GetStats().CommercialCapacity?.CoolingScopes);
        }
        var clock = new ReadinessDeadlineTests.ManualClock();
        await using var reopened = await fixture.OpenAsync(initialize: false, ct);
        await using var afterRestart = await RouterAsync(config, SpendPermit(reopened, clock), ct);
        var restoredRouter = afterRestart.Services.GetRequiredService<RouterCore>();
        var parks = Channel.CreateUnbounded<(long Timestamp, Task Wake)>();
        if (registrationAt is not null)
            restoredRouter.AfterDispatchParkForTests = wake => parks.Writer.TryWrite((clock.GetTimestamp(), wake));
        using var restoredHandler = DirectHandler();
        using var restoredClient = ClientAt(afterRestart, restoredHandler);
        var unresolved = publication == "commit_unproved";
        Assert.Equal(unresolved ? 0 : 1, restoredRouter.GetStats().CommercialCapacity?.CoolingScopes);
        Assert.Equal(unresolved ? 1 : 0, restoredRouter.GetStats().CommercialCapacity?.UncertainRateScopes);
        var next = SendMeteredAsync(restoredClient, "copy", ct);
        await WaitForCommercialBlockAsync(restoredRouter, "copy", unresolved ? "commercial_rate_recovery_required" : "commercial_rate_backoff", ct);
        using var unrelated = await SendMeteredAsync(restoredClient, "other", ct);
        Assert.Equal(HttpStatusCode.OK, unrelated.StatusCode);
        if (unresolved)
        {
            var prior = Assert.Single(fixture.Read("example").Attempts);
            var billed = Receipt(prior, amount: 0);
            fixture.Authority.Receipts.Add(billed);
            await restoredRouter.ReconcileCommercialSpendAsync(billed, ct);
            Assert.Equal(0, restoredRouter.GetStats().CommercialCapacity?.UnknownAttempts);
            Assert.Equal(1, restoredRouter.GetStats().CommercialCapacity?.UncertainRateScopes);
            Assert.Empty(alias.Requests);
            var provenRate = billed with { EvidenceId = "fixture-rate-disposition", RateHoldTicks = TimeSpan.FromSeconds(120).Ticks };
            fixture.Authority.Receipts.Add(provenRate);
            var resolved = await restoredRouter.ReconcileCommercialSpendAsync(provenRate, ct);
            Assert.True(resolved.RateKnown);
            Assert.NotNull(resolved.RateReceiptStamp);
            Assert.Equal(0, restoredRouter.GetStats().CommercialCapacity?.UncertainRateScopes);
            await WaitForCommercialBlockAsync(restoredRouter, "copy", "commercial_rate_backoff", ct);
        }
        if (registrationAt is { } at)
            await AdvanceAcrossRegistrationAsync(at);
        else
        {
            clock.AdvanceTo(1000);
            clock.AdvanceTo(119999);
            Assert.False(next.IsCompleted);
            Assert.Single(provider.Requests);
            Assert.Empty(alias.Requests);
            clock.AdvanceTo(120000);
        }
        using var eligible = await next.WaitAsync(ct);
        Assert.Equal(HttpStatusCode.OK, eligible.StatusCode);
        Assert.Single(provider.Requests);
        Assert.Single(alias.Requests);
        Assert.Single(independent.Requests);
        if (registrationAt is not null)
        {
            Assert.Single(restoredRouter.Events.Replay(0), row => row is { Kind: "request.selected", Model: "copy" });
            Assert.Equal(0, clock.ActiveTimers);
        }

        async Task AdvanceAcrossRegistrationAsync(int at)
        {
            const int expiresAt = 120_000;
            var due = TimeSpan.FromMilliseconds(expiresAt).Ticks;
            await WaitForDispatchParkAsync(0);
            Assert.Equal(TimeSpan.FromSeconds(1).Ticks, clock.NextDue);
            using var registration = new ConfigReloadRaceTests.Cut();
            clock.BeforeTimerRegistration = delay =>
            {
                if (delay == TimeSpan.FromSeconds(119)) registration.Hold();
            };
            try
            {
                clock.AdvanceTo(1_000);
                await registration.Entered.Task.WaitAsync(ct);
                if (at == expiresAt)
                {
                    // The dispatcher is still inside the commercial gate. Check the observed
                    // request state without calling into admission or firing any callbacks.
                    clock.AdvanceTo(expiresAt - 1, fireTimers: false);
                    AssertStillQueued();
                }
                clock.AdvanceTo(at, fireTimers: false);
            }
            finally
            {
                clock.BeforeTimerRegistration = null;
                registration.Release();
            }
            await WaitForDispatchParkAsync(at);
            if (at == expiresAt)
                Assert.Null(clock.NextDue);
            else
            {
                Assert.Equal(due, clock.NextDue);
                clock.AdvanceTo(expiresAt - 1);
                restoredRouter.CommercialAuthorityChanged();
                await WaitForDispatchParkAsync(expiresAt - 1);
                AssertStillQueued();
                Assert.Equal(due, clock.NextDue);
                clock.AdvanceTo(expiresAt);
            }
        }

        async Task WaitForDispatchParkAsync(int milliseconds)
        {
            var expected = TimeSpan.FromMilliseconds(milliseconds).Ticks;
            while (true)
            {
                var park = await parks.Reader.ReadAsync(ct);
                if (park.Timestamp == expected && !park.Wake.IsCompleted) return;
            }
        }

        void AssertStillQueued()
        {
            Assert.False(next.IsCompleted);
            Assert.Empty(alias.Requests);
            Assert.DoesNotContain(restoredRouter.Events.Replay(0), row => row is { Kind: "request.selected", Model: "copy" });
        }
    }

    [Fact(Timeout = 25_000)]
    public async Task OverBudgetEvidenceQuarantinesAndAuditedCorrectionKeepsTheOriginalAmount()
    {
        if (!OperatingSystem.IsLinux()) return;
        using var time = new CancellationTokenSource(TimeSpan.FromSeconds(16));
        var ct = time.Token;
        var invocations = 0;
        var capture = new Capture(Standard)
        {
            Write = async context =>
            {
                if (Interlocked.Increment(ref invocations) == 1) context.Abort();
                else await context.Response.WriteAsync(Standard, context.RequestAborted);
            },
        };
        await using var upstream = await capture.StartAsync(ct);
        var config = RouterConfigLoader.Load(MeteredDeclaration(new(upstream.Urls.Single())));
        using var fixture = await SpendProof.CreateAsync(config, cancellationToken: ct);
        await using var store = await fixture.OpenAsync(initialize: true, ct);
        await using var app = await RouterAsync(config, SpendPermit(store), ct);
        var router = app.Services.GetRequiredService<RouterCore>();
        using var handler = DirectHandler();
        using var client = ClientAt(app, handler);
        using var first = await SendMeteredAsync(client, "public", ct);
        Assert.Equal(HttpStatusCode.BadGateway, first.StatusCode);
        await WaitUntilAsync(() => router.GetStats().CommercialLiability?.HeldAttempts == 0, ct);
        var prior = Assert.Single(fixture.Read("example").Attempts);
        var excess = Receipt(prior, amount: 9) with { UpstreamRetired = false };
        fixture.Authority.Receipts.Add(excess);
        var quarantine = await router.ReconcileCommercialSpendAsync(excess, ct);
        Assert.Equal(CommercialSpendPhase.Quarantined, quarantine.Phase);
        Assert.Equal(9, quarantine.Billing?.InputMicroUsd);
        Assert.Equal(1, router.GetStats().CommercialCapacity?.UnknownAttempts);
        Assert.Equal(1, router.GetStats().CommercialCapacity?.UncertainRateScopes);
        Assert.Equal(1, router.GetStats().CommercialLiability?.QuarantinedAttempts);
        using var refusal = await SendMeteredAsync(client, "public", ct);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, refusal.StatusCode);
        Assert.Single(capture.Requests);
        var retirement = excess with { EvidenceId = "fixture-dispute-retirement", UpstreamRetired = true };
        var rate = excess with { EvidenceId = "fixture-dispute-rate", RateHoldTicks = 0 };
        fixture.Authority.Receipts.Add(retirement);
        fixture.Authority.Receipts.Add(rate);
        var retired = await router.ReconcileCommercialSpendAsync(retirement, ct);
        Assert.Equal(CommercialSpendPhase.Quarantined, retired.Phase);
        Assert.Equal(quarantine.ReceiptStamp, retired.ReceiptStamp);
        Assert.NotNull(retired.RetirementReceiptStamp);
        Assert.Equal(0, router.GetStats().CommercialCapacity?.UnknownAttempts);
        Assert.Equal(1, router.GetStats().CommercialCapacity?.UncertainRateScopes);
        var rateKnown = await router.ReconcileCommercialSpendAsync(rate, ct);
        Assert.Equal(CommercialSpendPhase.Quarantined, rateKnown.Phase);
        Assert.Equal(quarantine.ReceiptStamp, rateKnown.ReceiptStamp);
        Assert.Equal(retired.RetirementReceiptStamp, rateKnown.RetirementReceiptStamp);
        Assert.NotNull(rateKnown.RateReceiptStamp);
        Assert.Equal(0, router.GetStats().CommercialCapacity?.UncertainRateScopes);
        Assert.Equal(1, router.GetStats().CommercialLiability?.QuarantinedAttempts);
        var correction = Receipt(prior, amount: 3) with { EvidenceId = "fixture-correction", Corrects = quarantine.ReceiptStamp };
        fixture.Authority.Receipts.Add(correction);
        var settled = await router.ReconcileCommercialSpendAsync(correction, ct);
        Assert.Equal(3, settled.SettledMicroUsd);
        Assert.Equal(9, settled.SupersededBilling?.InputMicroUsd);
        Assert.Equal(quarantine.ReceiptStamp, settled.SupersededReceiptStamp);
        Assert.Equal(retired.RetirementReceiptStamp, settled.RetirementReceiptStamp);
        Assert.Equal(rateKnown.RateReceiptStamp, settled.RateReceiptStamp);
        var sequence = fixture.Read("example").Sequence;
        Assert.Equal(settled, await router.ReconcileCommercialSpendAsync(excess, ct));
        Assert.Equal(settled, await router.ReconcileCommercialSpendAsync(retirement, ct));
        Assert.Equal(settled, await router.ReconcileCommercialSpendAsync(rate, ct));
        Assert.Equal(sequence, fixture.Read("example").Sequence);
        Assert.Equal(0, router.GetStats().CommercialLiability?.QuarantinedAttempts);
        using var second = await SendMeteredAsync(client, "public", ct);
        Assert.Equal(HttpStatusCode.OK, second.StatusCode);
        Assert.Equal(2, capture.Requests.Count);
    }

    [Fact(Timeout = 25_000)]
    public async Task LaterStricterRateReceiptBlocksSharedAliasesBeforeHeadAcknowledgmentAndAfterReopen()
    {
        if (!OperatingSystem.IsLinux()) return;
        using var time = new CancellationTokenSource(TimeSpan.FromSeconds(16));
        var ct = time.Token;
        var first = new Capture(Standard);
        var alias = new Capture(Standard);
        await using var upstream = await first.StartAsync(ct);
        await using var related = await alias.StartAsync(ct);
        var config = RouterConfigLoader.Load(MeteredDeclaration(new(upstream.Urls.Single())) + """

            [commercial_provider.fixture.limits]
            provider_scope = "same-provider"
            rate_scope = "provider"
            """ + MeteredDeclaration(new(related.Urls.Single()), "alias", "copy", "another-account", root: false) + """

            [commercial_provider.alias.limits]
            provider_scope = "same-provider"
            rate_scope = "provider"
            """);
        using var fixture = await SpendProof.CreateAsync(config, cancellationToken: ct);
        CommercialSpendReceipt firstRate;
        CommercialSpendReceipt laterRate;
        var clock = new ReadinessDeadlineTests.ManualClock();
        await using (var store = await fixture.OpenAsync(initialize: true, ct))
        {
            await using var app = await RouterAsync(config, SpendPermit(store, clock), ct);
            var router = app.Services.GetRequiredService<RouterCore>();
            using var handler = DirectHandler();
            using var client = ClientAt(app, handler);
            using var original = await SendMeteredAsync(client, "public", ct);
            Assert.Equal(HttpStatusCode.OK, original.StatusCode);
            await WaitUntilAsync(() => router.GetStats().CommercialLiability?.HeldAttempts == 0, ct);
            var prior = Assert.Single(fixture.Read("example").Attempts);
            Assert.True(prior.RateKnown);
            Assert.Equal(0, prior.RateHoldTicks);
            var bill = Receipt(prior, amount: 2);
            fixture.Authority.Receipts.Add(bill);
            await router.ReconcileCommercialSpendAsync(bill, ct);
            firstRate = bill with { EvidenceId = "fixture-first-rate", RateHoldTicks = TimeSpan.FromSeconds(2).Ticks };
            laterRate = bill with { EvidenceId = "fixture-later-rate", RateHoldTicks = TimeSpan.FromSeconds(120).Ticks };
            fixture.Authority.Receipts.Add(firstRate);
            fixture.Authority.Receipts.Add(laterRate);
            await Assert.ThrowsAsync<RouterRequestException>(() => router.ReconcileCommercialSpendAsync(firstRate, ct));
            Assert.Equal(0, router.GetStats().CommercialCapacity?.UncertainRateScopes);
            fixture.Authority.RegisterRate(firstRate);
            var firstRateProof = await router.ReconcileCommercialSpendAsync(firstRate, ct);
            Assert.NotNull(firstRateProof.RateReceiptStamp);
            clock.AdvanceTo(1500);
            Assert.Equal(firstRateProof, await router.ReconcileCommercialSpendAsync(firstRate, ct));
            clock.AdvanceTo(2000);
            Assert.Equal(0, router.GetStats().CommercialCapacity?.CoolingScopes);

            fixture.Authority.RegisterRate(laterRate);
            var hold = fixture.Authority.Hold("example");
            var updating = router.ReconcileCommercialSpendAsync(laterRate, ct);
            Task<HttpResponseMessage> waiting;
            try
            {
                if (await Task.WhenAny(hold.Entered.Task, updating).WaitAsync(ct) == updating) await updating;
                waiting = SendMeteredAsync(client, "copy", ct);
                await WaitForCommercialBlockAsync(router, "copy", "commercial_rate_recovery_required", ct);
                Assert.Empty(alias.Requests);
                Assert.Equal(firstRateProof.RateReceiptStamp, Assert.Single(fixture.Read("example").Attempts).RateReceiptStamp);
            }
            finally { hold.Release.TrySetResult(); }
            var stricter = await updating.WaitAsync(ct);
            Assert.NotEqual(firstRateProof.RateReceiptStamp, stricter.RateReceiptStamp);
            Assert.Equal(firstRateProof.RateReceiptStamp, Assert.Single(stricter.PriorRateReceiptStamps!));
            await WaitForCommercialBlockAsync(router, "copy", "commercial_rate_backoff", ct);
            clock.AdvanceTo(121999);
            Assert.Empty(alias.Requests);
            Assert.False(waiting.IsCompleted);
            clock.AdvanceTo(122000);
            using var result = await waiting.WaitAsync(ct);
            Assert.Equal(HttpStatusCode.OK, result.StatusCode);
            Assert.Single(alias.Requests);
        }
        var reopenedClock = new ReadinessDeadlineTests.ManualClock();
        await using var restored = await fixture.OpenAsync(initialize: false, ct);
        await using var nextApp = await RouterAsync(config, SpendPermit(restored, reopenedClock), ct);
        var nextRouter = nextApp.Services.GetRequiredService<RouterCore>();
        using var nextHandler = DirectHandler();
        using var nextClient = ClientAt(nextApp, nextHandler);
        var next = SendMeteredAsync(nextClient, "copy", ct);
        await WaitForCommercialBlockAsync(nextRouter, "copy", "commercial_rate_backoff", ct);
        reopenedClock.AdvanceTo(119999);
        var bookmarked = fixture.Read("example").Sequence;
        var current = await nextRouter.ReconcileCommercialSpendAsync(laterRate, ct);
        Assert.Equal(current, await nextRouter.ReconcileCommercialSpendAsync(firstRate, ct));
        Assert.Equal(bookmarked, fixture.Read("example").Sequence);
        Assert.Single(alias.Requests);
        reopenedClock.AdvanceTo(120000);
        using var accepted = await next.WaitAsync(ct);
        Assert.Equal(HttpStatusCode.OK, accepted.StatusCode);
        Assert.Equal(2, alias.Requests.Count);
        Assert.Single(first.Requests);
    }

    [Fact(Timeout = 25_000)]
    public async Task ReservedMarkerIsNotUsedAsALiveProviderPermit()
    {
        if (!OperatingSystem.IsLinux()) return;
        using var time = new CancellationTokenSource(TimeSpan.FromSeconds(16));
        var ct = time.Token;
        var capture = new Capture(Standard);
        await using var upstream = await capture.StartAsync(ct);
        var config = RouterConfigLoader.Load(MeteredDeclaration(new(upstream.Urls.Single())));
        using var fixture = await SpendProof.CreateAsync(config, cancellationToken: ct);
        await using var store = await fixture.OpenAsync(initialize: true, ct);
        await using var app = await RouterAsync(config, SpendPermit(store), ct);
        var router = app.Services.GetRequiredService<RouterCore>();
        using var handler = DirectHandler();
        using var client = ClientAt(app, handler);
        using var completed = await SendMeteredAsync(client, "public", ct);
        Assert.Equal(HttpStatusCode.OK, completed.StatusCode);
        await WaitUntilAsync(() => router.GetStats().CommercialLiability?.HeldAttempts == 0, ct);
        var prior = Assert.Single(fixture.Read("example").Attempts);
        var unverified = Receipt(prior, amount: 0) with { EvidenceId = "unverified-ingress", RateHoldTicks = TimeSpan.FromSeconds(120).Ticks };
        fixture.Authority.RegisterRate(unverified);
        await Assert.ThrowsAsync<RouterRequestException>(() => router.ReconcileCommercialSpendAsync(unverified with { Account = "wrong" }, ct));
        Assert.Equal(0, router.GetStats().CommercialCapacity?.UncertainRateScopes);
        await Assert.ThrowsAsync<RouterRequestException>(() => router.ReconcileCommercialSpendAsync(unverified, ct));
        Assert.Equal(1, router.GetStats().CommercialCapacity?.UncertainRateScopes);
        Assert.Equal(0, router.GetStats().CommercialCapacity?.CoolingScopes);
        Assert.Equal(prior.RateHoldTicks, Assert.Single(fixture.Read("example").Attempts).RateHoldTicks);
        Assert.Single(capture.Requests);
    }

    [Theory(Timeout = 25_000)]
    [InlineData("before_intake")]
    [InlineData("unconfirmed_head")]
    [InlineData("lost_acknowledgment")]
    public async Task ExternalRateIngressFencesAKnownShorterHoldUntilAnExactReopenAcknowledgment(string loss)
    {
        if (!OperatingSystem.IsLinux()) return;
        using var time = new CancellationTokenSource(TimeSpan.FromSeconds(16));
        var ct = time.Token;
        var limited = new Capture(string.Empty)
        {
            Write = context =>
            {
                context.Response.StatusCode = StatusCodes.Status429TooManyRequests;
                context.Response.Headers.RetryAfter = "2";
                return Task.CompletedTask;
            },
        };
        var alias = new Capture(Standard);
        var independent = new Capture(Standard);
        await using var original = await limited.StartAsync(ct);
        await using var shared = await alias.StartAsync(ct);
        await using var separate = await independent.StartAsync(ct);
        var config = RouterConfigLoader.Load(MeteredDeclaration(new(original.Urls.Single())) + """

            [commercial_provider.fixture.limits]
            provider_scope = "same-provider"
            rate_scope = "provider"
            """ + MeteredDeclaration(new(shared.Urls.Single()), "alias", "copy", "alias-account", root: false) + """

            [commercial_provider.alias.limits]
            provider_scope = "same-provider"
            rate_scope = "provider"
            """ + MeteredDeclaration(new(separate.Urls.Single()), "separate", "other", "other-account", root: false));
        using var fixture = await SpendProof.CreateAsync(config, cancellationToken: ct);
        CommercialSpendReceipt newer;
        await using (var store = await fixture.OpenAsync(initialize: true, ct))
        {
            await using var app = await RouterAsync(config, SpendPermit(store), ct);
            var router = app.Services.GetRequiredService<RouterCore>();
            using var handler = DirectHandler();
            using var client = ClientAt(app, handler);
            using var response = await SendMeteredAsync(client, "public", ct);
            Assert.Equal(HttpStatusCode.TooManyRequests, response.StatusCode);
            await WaitUntilAsync(() => router.GetStats().CommercialLiability?.HeldAttempts == 0, ct);
            var prior = Assert.Single(fixture.Read("example").Attempts);
            Assert.Equal(TimeSpan.FromSeconds(2).Ticks, prior.RateHoldTicks);
            var bill = Receipt(prior, amount: 0);
            fixture.Authority.Receipts.Add(bill);
            await router.ReconcileCommercialSpendAsync(bill, ct);
            newer = bill with { EvidenceId = "fixture-recovered-rate", RateHoldTicks = TimeSpan.FromSeconds(120).Ticks };
            fixture.Authority.Receipts.Add(newer);
            fixture.Authority.RegisterRate(newer);
            if (loss != "before_intake")
            {
                if (loss == "unconfirmed_head") fixture.Authority.RefuseAdvance = "example";
                else fixture.Authority.AcknowledgeThenFail = "example";
                await Assert.ThrowsAsync<RouterRequestException>(() => router.ReconcileCommercialSpendAsync(newer, ct));
                Assert.Equal(1, router.GetStats().CommercialCapacity?.UncertainRateScopes);
                Assert.Equal(prior.RateHoldTicks, Assert.Single(fixture.Read("example").Attempts).RateHoldTicks);
            }
        }
        var clock = new ReadinessDeadlineTests.ManualClock();
        await using var reopened = await fixture.OpenAsync(initialize: false, ct);
        await using var afterRestart = await RouterAsync(config, SpendPermit(reopened, clock), ct);
        var restored = afterRestart.Services.GetRequiredService<RouterCore>();
        using var nextHandler = DirectHandler();
        using var nextClient = ClientAt(afterRestart, nextHandler);
        var committed = loss == "lost_acknowledgment";
        var snapshot = fixture.Read("example");
        Assert.Equal(TimeSpan.FromSeconds(committed ? 120 : 2).Ticks, Assert.Single(snapshot.Attempts).RateHoldTicks);
        var blocked = SendMeteredAsync(nextClient, "copy", ct);
        await WaitForCommercialBlockAsync(restored, "copy", "commercial_rate_recovery_required", ct);
        clock.AdvanceTo(2000);
        Assert.Empty(alias.Requests);
        Assert.False(blocked.IsCompleted);
        using var unrelated = await SendMeteredAsync(nextClient, "other", ct);
        Assert.Equal(HttpStatusCode.OK, unrelated.StatusCode);
        var accepted = await restored.ReconcileCommercialSpendAsync(newer, ct);
        Assert.Equal(newer.RateHoldTicks, accepted.RateHoldTicks);
        Assert.Equal(snapshot.Sequence + (committed ? 0 : 1), fixture.Read("example").Sequence);
        await WaitForCommercialBlockAsync(restored, "copy", "commercial_rate_backoff", ct);
        var due = committed ? 120000 : 122000;
        clock.AdvanceTo(due - 1);
        Assert.Empty(alias.Requests);
        clock.AdvanceTo(due);
        using var result = await blocked.WaitAsync(ct);
        Assert.Equal(HttpStatusCode.OK, result.StatusCode);
        Assert.Single(alias.Requests);
        Assert.Single(limited.Requests);
        Assert.Single(independent.Requests);
    }

    [Fact(Timeout = 25_000)]
    public async Task FinalLiabilityRefusalAfterRankingContinuesToTheOtherPermittedRoute()
    {
        if (!OperatingSystem.IsLinux()) return;
        using var time = new CancellationTokenSource(TimeSpan.FromSeconds(16));
        var ct = time.Token;
        var primary = new Capture(Standard);
        var alternate = new Capture(Standard);
        await using var first = await primary.StartAsync(ct);
        await using var second = await alternate.StartAsync(ct);
        var config = RouterConfigLoader.Load(MeteredDeclaration(new(first.Urls.Single())) + """

            [commercial_provider.fixture.limits]
            preference = -10
            """ + MeteredDeclaration(new(second.Urls.Single()), "another", "public", "other-account", root: false));
        using var fixture = await SpendProof.CreateAsync(config, cancellationToken: ct);
        await using var store = await fixture.OpenAsync(initialize: true, ct);
        await using var app = await RouterAsync(config, SpendPermit(store), ct);
        var router = app.Services.GetRequiredService<RouterCore>();
        using var handler = DirectHandler();
        using var client = ClientAt(app, handler);
        using var original = await SendMeteredAsync(client, "public", ct);
        Assert.Equal("fixture", (await TicketAsync(client, original, ct)).GetProperty("Engine").GetString());
        await WaitUntilAsync(() => router.GetStats().CommercialLiability?.HeldAttempts == 0, ct);
        var before = Assert.Single(fixture.Read("example").Attempts);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim(false);
        var calls = 0;
        router.BeforeAdmissionCommitForTests = _ =>
        {
            if (Interlocked.Increment(ref calls) != 1) return;
            entered.TrySetResult();
            release.Wait(ct);
        };
        var replacement = SendMeteredAsync(client, "public", ct);
        try
        {
            await entered.Task.WaitAsync(ct);
            var excess = Receipt(before, amount: MeteredMaximum + 1);
            fixture.Authority.Receipts.Add(excess);
            Assert.Equal(CommercialSpendPhase.Quarantined, (await router.ReconcileCommercialSpendAsync(excess, ct)).Phase);
            Assert.Single(fixture.Read("example").Attempts);
            Assert.Empty(alternate.Requests);
            release.Set();
            using var result = await replacement.WaitAsync(ct);
            Assert.Equal(HttpStatusCode.OK, result.StatusCode);
            Assert.Equal("another", (await TicketAsync(client, result, ct)).GetProperty("Engine").GetString());
            Assert.Single(primary.Requests);
            Assert.Single(alternate.Requests);
            Assert.Single(fixture.Read("example").Attempts);
            Assert.Single(fixture.Read("other-account").Attempts);
        }
        finally { release.Set(); }
    }

    [Fact(Timeout = 25_000)]
    public async Task ProvisionalSharedBudgetPreventsTwoAccountsFromReservingTheSameHeadroom()
    {
        if (!OperatingSystem.IsLinux()) return;
        using var time = new CancellationTokenSource(TimeSpan.FromSeconds(16));
        var ct = time.Token;
        var a = new Capture(Standard);
        var b = new Capture(Standard);
        await using var first = await a.StartAsync(ct);
        await using var second = await b.StartAsync(ct);
        var config = RouterConfigLoader.Load(MeteredDeclaration(new(first.Urls.Single())) +
            MeteredDeclaration(new(second.Urls.Single()), "other", "copy", "other-account", root: false));
        using var fixture = await SpendProof.CreateAsync(config, globalLimit: MeteredMaximum, cancellationToken: ct);
        await using var store = await fixture.OpenAsync(initialize: true, ct);
        await using var app = await RouterAsync(config, SpendPermit(store), ct);
        var core = app.Services.GetRequiredService<RouterCore>();
        using var handler = DirectHandler();
        using var client = ClientAt(app, handler);
        var hold = fixture.Authority.Hold("example");
        var pending = SendMeteredAsync(client, "public", ct);
        try
        {
            await hold.Entered.Task.WaitAsync(ct);
            using var refused = await SendMeteredAsync(client, "copy", ct);
            Assert.Equal(HttpStatusCode.PaymentRequired, refused.StatusCode);
            Assert.Empty(fixture.Read("other-account").Attempts);
            Assert.Empty(b.Requests);
            Assert.Equal(MeteredMaximum, core.GetStats().CommercialLiability?.ProvisionalMicroUsd);
            hold.Release.TrySetResult();
            using var original = await pending.WaitAsync(ct);
            Assert.Equal(HttpStatusCode.OK, original.StatusCode);
            await WaitUntilAsync(() => core.GetStats().CommercialLiability?.HeldAttempts == 0, ct);
            var cost = Receipt(Assert.Single(fixture.Read("example").Attempts), amount: 0);
            fixture.Authority.Receipts.Add(cost);
            await core.ReconcileCommercialSpendAsync(cost, ct);
            using var eligible = await SendMeteredAsync(client, "copy", ct);
            Assert.Equal(HttpStatusCode.OK, eligible.StatusCode);
            Assert.Single(a.Requests);
            Assert.Single(b.Requests);
        }
        finally { hold.Release.TrySetResult(); }
    }

    [Fact(Timeout = 25_000)]
    public async Task StaleFileRestoreAndReloadCannotReplaceTheEnrolledLedger()
    {
        if (!OperatingSystem.IsLinux()) return;
        using var time = new CancellationTokenSource(TimeSpan.FromSeconds(16));
        var ct = time.Token;
        var capture = new Capture(Standard);
        await using var upstream = await capture.StartAsync(ct);
        var text = MeteredDeclaration(new(upstream.Urls.Single()));
        var loaded = RouterConfigLoader.LoadForReload(text, "metered.toml");
        using var fixture = await SpendProof.CreateAsync(loaded.Config, cancellationToken: ct);
        byte[] older;
        await using (var store = await fixture.OpenAsync(initialize: true, ct))
        {
            older = File.ReadAllBytes(fixture.AccountPath("example"));
            var hold = fixture.Authority.Hold("example");
            await using var core = new RouterCore(loaded.Config, null, null, TimeProvider.System, reload: loaded, directChat: SpendPermit(store));
            core.Start();
            var queued = await core.EnqueueAsync("metered", new InferenceRequest
            {
                Model = "public", Options = new(), Body = Encoding.UTF8.GetBytes(MeteredBody("public")),
            }, ct);
            try
            {
                await hold.Entered.Task.WaitAsync(ct);
                var edited = RouterConfigLoader.LoadForReload(text.Replace("default_model = \"public\"", "default_model = \"other\"", StringComparison.Ordinal), "metered.toml");
                var change = await core.ApplyConfigurationAsync(edited, expected: 1, ct);
                Assert.Equal(ConfigReloadStatus.RestartRequired, change.Status);
                Assert.Equal(1, change.Generation);
                hold.Release.TrySetResult();
                Assert.Equal(Standard, Encoding.UTF8.GetString(await queued.CompletionTask.WaitAsync(ct)));
            }
            finally { hold.Release.TrySetResult(); }
        }
        var path = fixture.AccountPath("example");
        var current = File.ReadAllBytes(path);
        await File.WriteAllBytesAsync(path, older, ct);
        await Assert.ThrowsAsync<IOException>(() => fixture.OpenAsync(initialize: false, ct));
        await File.WriteAllBytesAsync(path, current, ct);
        await using var restored = await fixture.OpenAsync(initialize: false, ct);
        Assert.Equal(MeteredMaximum, restored.Status().UnresolvedMicroUsd);
        Assert.Single(capture.Requests);
    }

    [Fact]
    public async Task EnrolledManifestBindsRateConfigurationEvenFromADisabledAccountAlias()
    {
        if (!OperatingSystem.IsLinux()) return;
        using var time = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        var ct = time.Token;
        var origin = new Uri("http://127.0.0.1:14141");
        var text = MeteredDeclaration(origin) + Declaration(origin, enabled: false, name: "alias", root: false) + """

            [commercial_provider.alias.limits]
            requests_per_window = 1
            window_ms = 1000
            """;
        var first = RouterConfigLoader.Load(text);
        var changed = RouterConfigLoader.Load(text.Replace("window_ms = 1000", "window_ms = 500", StringComparison.Ordinal));
        using var fixture = await SpendProof.CreateAsync(first, cancellationToken: ct);
        var stableKey = new byte[32];
        var start = Enrollment(first);
        var withSubscription = Enrollment(first, [SubscriptionPlanFor(first)]);
        Assert.Equal(start.Stamp, withSubscription.Stamp);
        var provider = first.CommercialProviders["fixture"];
        var binding = new DirectChatBinding(Guid.NewGuid(), Guid.NewGuid(), "test-ticket", provider,
            provider.Models["public"], 1, new string('a', 64));
        Assert.Equal(start.Bind(binding, MeteredMaximum, ["account-budget"]),
            withSubscription.Bind(binding, MeteredMaximum, ["account-budget"]));
        Assert.NotEqual(start.Stamp, Enrollment(changed).Stamp);
        Assert.True(start.Covers(first.CommercialProviders));
        Assert.False(start.Covers(changed.CommercialProviders));

        CommercialSpendEnrollment Enrollment(RouterConfig config, SubscriptionPlan[]? subscriptions = null) => new(fixture.Policy, fixture.Enrollment.Group, "fixture-period",
            stableKey, [new(config.CommercialProviders["fixture"], "max_completion_tokens", 1024, 2, 12, 16, 2, 3)],
            [new("account-budget", new(CommercialScopeKind.Account, "example"), 100)], config.CommercialProviders.Values,
            subscriptions: subscriptions);
    }

    internal static string MeteredDeclaration(Uri origin, string name = "fixture", string model = "public", string account = "example", bool root = true) =>
        Declaration(origin, name: name, model: model, root: root)
            .Replace("account = \"example\"", $"account = \"{account}\"", StringComparison.Ordinal)
            .Replace("allows_reasoning = true", "allows_reasoning = false", StringComparison.Ordinal)
            .Replace("reasoning_efforts = [\"low\"]", string.Empty, StringComparison.Ordinal)
            .Replace("input_price_microusd_per_million = 0", "input_price_microusd_per_million = 1", StringComparison.Ordinal)
            .Replace("output_price_microusd_per_million = 15", "output_price_microusd_per_million = 100000", StringComparison.Ordinal);

    private static string MeteredBody(string model) => FormattableString.Invariant(
        $$"""{"model":"{{model}}","max_completion_tokens":10,"messages":[{"role":"user","content":"fixture-only prompt"}]}""");

    private static Task<HttpResponseMessage> SendMeteredAsync(HttpClient client, string model, CancellationToken cancellationToken) =>
        SendMeteredAsync(client, model, null, cancellationToken);

    private static async Task<HttpResponseMessage> SendMeteredAsync(HttpClient client, string model, string? json, CancellationToken cancellationToken)
    {
        using var body = new StringContent(json ?? MeteredBody(model), Encoding.UTF8, "application/json");
        return await client.PostAsync(Chat, body, cancellationToken);
    }

    private static ControlledDirectChat SpendPermit(CommercialSpendStore store, TimeProvider? clock = null,
        Action<DirectChatBinding>? issue = null, ControlledCommercialRouting? routing = null) =>
        new((_, _) => ValueTask.FromResult<ControlledChatCredential?>(new(1, "fixture-only")), (binding, _) =>
        {
            issue?.Invoke(binding);
            return ValueTask.FromResult<ControlledChatPermit?>(new(binding));
        }) { Spend = store, CapacityClockForTests = clock, Routing = routing };

    private static CommercialSpendReceipt Receipt(CommercialSpendRecord record, long amount, bool neverSent = false) =>
        new(record.Attempt, "example", record.BindingStamp, "fixture-receipt", Final: true, neverSent, UpstreamRetired: true,
            new(amount, 0, 0, 0));

    private sealed class SpendProof(DirectoryInfo directory, OwnedPolicyStore policy,
        Func<SubscriptionPlan[]?, CommercialSpendEnrollment> enroll, CommercialSpendEnrollment enrollment) : IDisposable
    {
        private readonly Guid _domain = Guid.NewGuid();
        internal OwnedPolicyStore Policy { get; } = policy;
        internal CommercialSpendEnrollment Enrollment { get; } = enrollment;
        internal SpendHeadAuthority Authority { get; } = new(enrollment.Stamp);

        internal static async Task<SpendProof> CreateAsync(RouterConfig config, long accountLimit = 100, long? otherLimit = null,
            long? globalLimit = null, SubscriptionPlan[]? subscriptions = null, CancellationToken cancellationToken = default)
        {
            var directory = Directory.CreateTempSubdirectory("air-metered-spend-");
            OwnedPolicyStore? store = null;
            try
            {
                store = await OwnedPolicyStore.OpenWithGroupAuthorityAsync(System.IO.Path.Combine(directory.FullName, "policy"),
                    new OwnedPrivatePolicyTests.Authority(), new OwnedPrivatePolicyTests.GroupAuthority(), initialize: true, cancellationToken);
                var group = Assert.IsType<OwnedPolicyGroup>(await store.ResolveAsync(
                    new("fixture-owner", OwnedInferencePermission.Inference, newRootIntent: "root"), null, true, cancellationToken));
                var tariffs = config.CommercialProviders.Values.Where(static provider => provider.Enabled).Select(static provider =>
                    new CommercialTariff(provider, "max_completion_tokens", 1024, 2, 12, 16, 2, 3));
                var budgets = config.CommercialProviders.Values.Select(static provider => provider.Account).Distinct(StringComparer.Ordinal)
                    .Select(account => new CommercialBudget(account, new(CommercialScopeKind.Account, account),
                        account == "example" ? accountLimit : otherLimit ?? accountLimit));
                if (globalLimit is { } shared) budgets = budgets.Append(new("group-cap", null, shared));
                var bindingKey = RandomNumberGenerator.GetBytes(32);
                CommercialSpendEnrollment Enroll(SubscriptionPlan[]? plans) => new(store, group, "fixture-period", bindingKey,
                    tariffs, budgets, config.CommercialProviders.Values, subscriptions: plans);
                return new(directory, store, Enroll, Enroll(subscriptions));
            }
            catch
            {
                store?.Dispose();
                directory.Delete(recursive: true);
                throw;
            }
        }

        internal Task<CommercialSpendStore> OpenAsync(bool initialize, CancellationToken cancellationToken) =>
            CommercialSpendStore.OpenAsync(directory.FullName, _domain, Enrollment, Authority, initialize, cancellationToken);

        internal Task<CommercialSpendStore> OpenSubscriptionAsync(bool initialize, TimeProvider clock, CancellationToken cancellationToken,
            SubscriptionPlan[]? replacement = null) =>
            CommercialSpendStore.OpenAsync(directory.FullName, _domain, replacement is null ? Enrollment : enroll(replacement), Authority,
                initialize, clock, cancellationToken);

        internal string AccountPath(string account) => System.IO.Path.Combine(directory.FullName,
            Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(account))));

        internal CommercialSpendSnapshot Read(string account)
        {
            var raw = File.ReadAllBytes(AccountPath(account));
            Assert.DoesNotContain("fixture-only prompt", Encoding.UTF8.GetString(raw), StringComparison.Ordinal);
            Assert.DoesNotContain("test-reference", Encoding.UTF8.GetString(raw), StringComparison.Ordinal);
            return Assert.IsType<CommercialSpendSnapshot>(JsonSerializer.Deserialize(raw, CommercialSpendJson.Default.CommercialSpendSnapshot));
        }

        [System.Diagnostics.CodeAnalysis.SuppressMessage("IDisposableAnalyzers.Correctness", "IDISP007:Don't dispose injected",
            Justification = "The fixture owns the created policy store and temporary directory.")]
        public void Dispose()
        {
            Policy.Dispose();
            directory.Delete(recursive: true);
        }
    }

    internal sealed class CommitHold
    {
        internal TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    [System.Diagnostics.CodeAnalysis.SuppressMessage("Microsoft.Design", "CA1001:Types that own disposable fields should be disposable",
        Justification = "The opened store owns the lease. The fake retains a reference only to reject competing opens.")]
    private sealed class SpendHeadAuthority(string stamp) : ICommercialSpendAuthority
    {
        private readonly object _gate = new();
        private readonly Dictionary<string, CommercialSpendHead> _heads = new(StringComparer.Ordinal);
        private readonly Dictionary<Guid, CommercialRateIngress> _pendingRates = [];
        private readonly HashSet<CommercialRateIngress> _acknowledgedRates = [];
        private readonly HashSet<SubscriptionIngress> _pendingSubscriptions = [];
        private readonly HashSet<SubscriptionIngress> _acknowledgedSubscriptions = [];
        private readonly ConcurrentDictionary<string, CommitHold> _holds = new(StringComparer.Ordinal);
        private Lease? _active;
        internal HashSet<CommercialSpendReceipt> Receipts { get; } = [];
        private int _credentialEpoch = 1;
        internal int CredentialEpoch
        {
            get { lock (_gate) return _credentialEpoch; }
            set { lock (_gate) _credentialEpoch = value; }
        }
        internal volatile string? AcknowledgeThenFail;
        internal volatile string? RefuseAdvance;

        internal void RegisterRate(CommercialSpendReceipt receipt)
        {
            lock (_gate) Assert.True(_pendingRates.TryAdd(receipt.Attempt, CommercialSpendStore.DescribeRateIngress(receipt)));
        }

        internal void AnnounceSubscription(SubscriptionUpdate update)
        {
            lock (_gate) _pendingSubscriptions.Add(CommercialSubscription.Ingress(update));
        }

        internal CommitHold Hold(string account)
        {
            var hold = new CommitHold();
            Assert.True(_holds.TryAdd(account, hold));
            return hold;
        }

        public ValueTask<ICommercialSpendWriter?> OpenExclusiveAsync(Guid domain, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            lock (_gate)
            {
                if (_active is not null) return ValueTask.FromResult<ICommercialSpendWriter?>(null);
                _active = new Lease(this, domain, stamp);
                return ValueTask.FromResult<ICommercialSpendWriter?>(_active);
            }
        }


        private sealed class Lease(SpendHeadAuthority owner, Guid domain, string stamp) : ICommercialSpendWriter, ICommercialSubscriptionWriter
        {
            public Guid Domain { get; } = domain;
            public Guid Epoch { get; } = Guid.NewGuid();
            public string EnrollmentStamp { get; } = stamp;
            public bool IsCurrent { get { lock (owner._gate) return ReferenceEquals(owner._active, this); } }
            public bool AllowsCredential(string account, string provider, long epoch)
            {
                lock (owner._gate) return IsCurrent && epoch == owner._credentialEpoch;
            }

            public bool TryConsumeForCredential(string account, string provider, long epoch, Func<bool> consume)
            {
                lock (owner._gate) return AllowsCredential(account, provider, epoch) && IsSubscriptionCurrent(account) && consume();
            }

            public bool IsSubscriptionCurrent(string account)
            {
                lock (owner._gate) return IsCurrent && !owner._pendingSubscriptions.Any(row => row.Account == account);
            }

            public ValueTask<CommercialSpendHead?> ReadAsync(string account, CancellationToken cancellationToken)
            {
                cancellationToken.ThrowIfCancellationRequested();
                lock (owner._gate) return ValueTask.FromResult(owner._heads.GetValueOrDefault(account));
            }

            public async ValueTask<bool> AdvanceAsync(string account, CommercialSpendHead? previous, CommercialSpendHead next,
                CancellationToken cancellationToken)
            {
                if (owner._holds.TryRemove(account, out var hold))
                {
                    hold.Entered.TrySetResult();
                    await hold.Release.Task;
                }
                lock (owner._gate)
                {
                    if (!IsCurrent || owner._heads.GetValueOrDefault(account) != previous) return false;
                    if (owner.RefuseAdvance == account)
                    {
                        owner.RefuseAdvance = null;
                        return false;
                    }
                    owner._heads[account] = next;
                    if (owner.AcknowledgeThenFail == account)
                    {
                        owner.AcknowledgeThenFail = null;
                        throw new IOException("controlled loss of head acknowledgement");
                    }
                    return true;
                }
            }

            public ValueTask<bool> VerifyReceiptAsync(CommercialSpendReceipt receipt, CancellationToken cancellationToken)
            {
                cancellationToken.ThrowIfCancellationRequested();
                return ValueTask.FromResult(owner.Receipts.Contains(receipt));
            }

            public ValueTask<IReadOnlyList<CommercialRateIngress>> ReadPendingRatesAsync(CancellationToken cancellationToken)
            {
                cancellationToken.ThrowIfCancellationRequested();
                lock (owner._gate)
                {
                    if (!IsCurrent) throw new IOException("The controlled rate authority is unavailable.");
                    return ValueTask.FromResult<IReadOnlyList<CommercialRateIngress>>([.. owner._pendingRates.Values]);
                }
            }

            public ValueTask<bool> AcknowledgeRateAsync(CommercialRateIngress ingress, CommercialSpendHead confirmed,
                CancellationToken cancellationToken)
            {
                cancellationToken.ThrowIfCancellationRequested();
                lock (owner._gate)
                {
                    if (!IsCurrent || owner._heads.GetValueOrDefault(ingress.Account) != confirmed) return ValueTask.FromResult(false);
                    if (owner._pendingRates.GetValueOrDefault(ingress.Attempt) == ingress)
                    {
                        owner._pendingRates.Remove(ingress.Attempt);
                        owner._acknowledgedRates.Add(ingress);
                    }
                    return ValueTask.FromResult(owner._acknowledgedRates.Contains(ingress));
                }
            }

            public ValueTask DisposeAsync()
            {
                lock (owner._gate) if (ReferenceEquals(owner._active, this)) owner._active = null;
                return ValueTask.CompletedTask;
            }

            public ValueTask<IReadOnlyList<SubscriptionIngress>> ReadPendingSubscriptionsAsync(CancellationToken cancellationToken)
            {
                cancellationToken.ThrowIfCancellationRequested();
                lock (owner._gate) return ValueTask.FromResult<IReadOnlyList<SubscriptionIngress>>([.. owner._pendingSubscriptions]);
            }

            public ValueTask<bool> VerifySubscriptionAsync(SubscriptionUpdate update, CancellationToken cancellationToken)
            {
                cancellationToken.ThrowIfCancellationRequested();
                lock (owner._gate) return ValueTask.FromResult(owner._pendingSubscriptions.Contains(CommercialSubscription.Ingress(update)));
            }

            public ValueTask<bool> AcknowledgeSubscriptionAsync(SubscriptionIngress ingress, CommercialSpendHead confirmed,
                CancellationToken cancellationToken)
            {
                cancellationToken.ThrowIfCancellationRequested();
                lock (owner._gate)
                {
                    if (!IsCurrent || owner._heads.GetValueOrDefault(ingress.Account) != confirmed) return ValueTask.FromResult(false);
                    if (owner._pendingSubscriptions.Remove(ingress)) owner._acknowledgedSubscriptions.Add(ingress);
                    return ValueTask.FromResult(owner._acknowledgedSubscriptions.Contains(ingress));
                }
            }
        }
    }
}
