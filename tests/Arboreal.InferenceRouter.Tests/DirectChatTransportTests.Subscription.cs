using System.Collections.Concurrent;
using System.Net;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;

namespace Arboreal.InferenceRouter.Tests;

public sealed partial class DirectChatTransportTests
{
    [Fact(Timeout = 65_000)]
    public async Task ProtectedServeChecksSubscriptionAndMoneyAtTheShippedHttpsWrite()
    {
        if (!OperatingSystem.IsLinux() || RuntimeInformation.ProcessArchitecture != Architecture.X64) return;
        using var time = new CancellationTokenSource(TimeSpan.FromSeconds(53));
        var directory = Directory.CreateTempSubdirectory("air-subscription-https-");
        try { await RunProtectedServeAsync(directory.FullName, time.Token, subscription: true); }
        finally { directory.Delete(recursive: true); }
    }

    private static async Task RunProtectedSubscriptionAsync(string directory, ExternalCommercialAuthority authority,
        HttpClient paid, HttpClient local, HttpClient overflow, ExternalTlsHold tlsHold, ConcurrentQueue<string> handshakes,
        ConcurrentQueue<Captured> requests, CancellationToken ct)
    {
        authority.ReleaseAccountCommit.TrySetResult();
        await using var child = ServingChild.Start(["serve", "--commercial-authority", directory]);
        await child.AwaitHealthAsync(paid, ct);
        var now = DateTimeOffset.UtcNow;
        var weekly = Window(SubscriptionMeter.WeeklyOutput, now, 15);
        foreach (var meter in CommercialSubscription.Meters)
        {
            var window = meter == SubscriptionMeter.WeeklyOutput ? weekly : Window(meter, now, 1_000_000);
            await ObserveAsync(new(1, window, null, []), $"seed-{meter}");
        }

        // Reading models creates no capacity, quota, or monetary commitment.
        var initial = ReadCommercialJournal(directory, "example").Sequence;
        using var models = await paid.GetAsync("/v1/models", ct);
        Assert.Equal(HttpStatusCode.OK, models.StatusCode);
        Assert.Equal(initial, ReadCommercialJournal(directory, "example").Sequence);
        Assert.Empty(requests);
        Assert.Equal(0, authority.CredentialReads);

        var hold = authority.HoldNextAccountWrite("example");
        var first = SendMeteredAsync(paid, "public", ct);
        using var endAlias = CancellationTokenSource.CreateLinkedTokenSource(ct);
        try
        {
            await hold.Entered.Task.WaitAsync(ct);
            var alias = SendMeteredAsync(paid, "copy", endAlias.Token);
            await WaitForStatusAsync(paid, status => status.GetProperty("QueueDepths").TryGetProperty("copy", out var depth) && depth.GetInt32() == 1, ct);
            Assert.False(alias.IsCompleted);
            Assert.Empty(handshakes);
            Assert.Empty(requests);
            using var independent = await SendMeteredAsync(local, "private-model", ct);
            Assert.Equal(HttpStatusCode.OK, independent.StatusCode);
            hold.Release.TrySetResult();
            using var response = await first.WaitAsync(ct);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Single(requests);
            Assert.Single(handshakes);
            Assert.False(alias.IsCompleted);
            await endAlias.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => alias);
        }
        finally { hold.Release.TrySetResult(); }

        var included = Assert.Single(ReadCommercialJournal(directory, "example").Attempts);
        Assert.Equal(SubscriptionPrediction.Included, included.Subscription!.Prediction);
        Assert.Equal(MeteredMaximum, included.MaximumMicroUsd);
        var providerStart = new SubscriptionObservation(2, weekly, included.Attempt, []);
        await ObserveAsync(providerStart, "request-start");

        using var allowedOverflow = await SendMeteredAsync(overflow, "copy", ct);
        Assert.Equal(HttpStatusCode.OK, allowedOverflow.StatusCode);
        await WaitForStatusAsync(paid, status => status.GetProperty("CommercialLiability").GetProperty("HeldAttempts").GetInt32() == 0, ct);
        Assert.Equal(2, requests.Count);
        var rows = ReadCommercialJournal(directory, "example").Attempts;
        var metered = Assert.Single(rows, row => row.Attempt != included.Attempt);
        Assert.Equal(SubscriptionPrediction.PaidOverflow, metered.Subscription!.Prediction);
        Assert.Equal(MeteredMaximum, metered.MaximumMicroUsd);
        var actual = new SubscriptionUpdate("example", "correlated-included-and-fees", Settlement: new(included.Attempt,
            included.BindingStamp, SubscriptionDisposition.IncludedPlusFees, [], FeesMicroUsd: 2));
        authority.AnnounceSubscription(actual);
        await WaitUntilAsync(() => authority.PendingSubscriptions == 0, ct);
        var withFee = ReadCommercialJournal(directory, "example").Attempts[0];
        Assert.Equal(2, withFee.Subscription!.Settlement!.FeesMicroUsd);
        Assert.Equal(CommercialSpendPhase.Armed, withFee.Phase);
        Assert.Null(withFee.SettledMicroUsd);

        // Both earlier uses are explicitly represented by this observation. Pause the next
        // real HTTPS exchange after its handshake begins and narrow headroom before first write.
        var covered = new SubscriptionObservation(3, weekly, null, rows.Select(static row => row.Attempt).ToArray());
        await ObserveAsync(covered, "covered");
        await authority.RedeliverAcknowledgedSubscriptionAsync(new("example", "covered", covered), ct);
        tlsHold.Next();
        var late = SendMeteredAsync(paid, "public", ct);
        try
        {
            await tlsHold.Entered.Task.WaitAsync(ct);
            Assert.Equal(3, handshakes.Count);
            Assert.Equal(2, requests.Count);
            await ObserveAsync(new(4, weekly with { Remaining = 0 }, null, [included.Attempt, metered.Attempt]), "restrict");
        }
        finally { tlsHold.Release.TrySetResult(); }
        using var refused = await late.WaitAsync(ct);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, refused.StatusCode);
        Assert.Equal(2, requests.Count);
        await WaitForStatusAsync(paid, status => status.GetProperty("CommercialLiability").GetProperty("HeldAttempts").GetInt32() == 0, ct);
        var recoveredRows = ReadCommercialJournal(directory, "example").Attempts;
        Assert.Equal(3, recoveredRows.Length);
        Assert.Equal(CommercialSpendPhase.NeverSent, recoveredRows[^1].Phase);
        Assert.Equal(5, recoveredRows[^1].Subscription!.Commitments.Length);

        async Task ObserveAsync(SubscriptionObservation observation, string id)
        {
            authority.AnnounceSubscription(new("example", id, observation));
            await WaitUntilAsync(() => authority.PendingSubscriptions == 0, ct);
        }
    }

    [Fact(Timeout = 35_000)]
    public async Task SubscriptionAliasesShareOneAtomicHoldAndAccountingCannotEraseUnreflectedExposure()
    {
        if (!OperatingSystem.IsLinux()) return;
        using var time = new CancellationTokenSource(TimeSpan.FromSeconds(27));
        var ct = time.Token;
        var alpha = new Capture(Standard);
        var beta = new Capture(Standard);
        await using var upstream = await alpha.StartAsync(ct);
        await using var independent = await beta.StartAsync(ct);
        var config = RouterConfigLoader.Load(MeteredDeclaration(new(upstream.Urls.Single())) + """

            [commercial_provider.fixture.limits]
            account_limit = 4
            """ + MeteredDeclaration(new(upstream.Urls.Single()), "alias", "copy", root: false) + """

            [commercial_provider.alias.limits]
            account_limit = 4
            """ + MeteredDeclaration(new(independent.Urls.Single()), "independent", "separate", "separate-account", root: false));
        var plan = SubscriptionPlanFor(config);
        var clock = new SubscriptionClock(new(2025, 10, 2, 12, 0, 0, TimeSpan.Zero));
        using var proof = await SpendProof.CreateAsync(config, subscriptions: [plan], cancellationToken: ct);
        SubscriptionObservation responseStart;
        SubscriptionUpdate openRestriction;
        CommercialSpendRecord first;
        await using (var store = await proof.OpenSubscriptionAsync(initialize: true, clock, ct))
        {
            await using var app = await RouterAsync(config, SpendPermit(store), ct);
            var core = app.Services.GetRequiredService<RouterCore>();
            using var handler = DirectHandler();
            using var client = ClientAt(app, handler);
            await SeedWindowsAsync(proof, core, clock.UtcNow, weeklyOutput: 15, ct);
            var hold = proof.Authority.Hold("example");
            var firstRequest = SendMeteredAsync(client, "public", ct);
            using var stopAlias = CancellationTokenSource.CreateLinkedTokenSource(ct);
            try
            {
                await hold.Entered.Task.WaitAsync(ct);
                var pending = SendMeteredAsync(client, "copy", stopAlias.Token);
                await WaitUntilAsync(() => core.GetStats().QueueDepths.GetValueOrDefault("copy") == 1, ct);
                Assert.False(pending.IsCompleted);
                Assert.Empty(alpha.Requests);
                Assert.Empty(proof.Read("example").Attempts);
                Assert.Equal(MeteredMaximum, core.GetStats().CommercialLiability?.ProvisionalMicroUsd);
                using var separate = await SendMeteredAsync(client, "separate", ct);
                Assert.Equal(HttpStatusCode.OK, separate.StatusCode);
                Assert.Single(beta.Requests);
                hold.Release.TrySetResult();
                using var response = await firstRequest.WaitAsync(ct);
                Assert.Equal(HttpStatusCode.OK, response.StatusCode);
                await WaitUntilAsync(() => core.GetStats().CommercialLiability?.HeldAttempts == 0, ct);
                first = Assert.Single(proof.Read("example").Attempts);
                var quota = Assert.IsType<SubscriptionAttemptRecord>(first.Subscription);
                Assert.Equal(SubscriptionPrediction.Included, quota.Prediction);
                Assert.Equal(MeteredMaximum, first.MaximumMicroUsd);
                var sent = Assert.Single(alpha.Requests);
                var projected = Encoding.UTF8.GetBytes(sent.Body);
                Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(projected)), quota.Quote.BodySha256);
                Assert.Equal(2 * projected.Length + 12, quota.Quote.InputTokens);
                Assert.Equal(15, quota.Quote.WeightedOutput);
                Assert.Equal(5, quota.Commitments.Length);
                Assert.Equal(3, quota.Quote.MaximumFeesMicroUsd);
                var paid = Receipt(first, amount: 0);
                proof.Authority.Receipts.Add(paid);
                Assert.Equal(0, (await core.ReconcileCommercialSpendAsync(paid, ct)).SettledMicroUsd);
                responseStart = new(2, Window(SubscriptionMeter.WeeklyOutput, clock.UtcNow, 15), first.Attempt, []);
                await ApplyWindowAsync(proof, core, responseStart, "reporter-not-covered", ct);
                Assert.False(pending.IsCompleted);
                Assert.Single(alpha.Requests);
                await stopAlias.CancelAsync();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
                openRestriction = new("example", "unacknowledged-restriction",
                    responseStart with { Revision = 3, Window = responseStart.Window with { Remaining = 0 } });
                proof.Authority.AnnounceSubscription(openRestriction);
                proof.Authority.AcknowledgeThenFail = "example";
                await Assert.ThrowsAsync<RouterRequestException>(() => core.ApplyCommercialSubscriptionAsync(openRestriction, ct));
                // The provider's new restriction reached the anchor. AIR never received the CAS acknowledgment.
                Assert.True(File.Exists(proof.AccountPath("example") + ".proposed"));
            }
            finally { hold.Release.TrySetResult(); }
        }

        await using (var reopened = await proof.OpenSubscriptionAsync(initialize: false, clock, ct))
        {
            await using var app = await RouterAsync(config, SpendPermit(reopened), ct);
            var core = app.Services.GetRequiredService<RouterCore>();
            using var handler = DirectHandler();
            using var client = ClientAt(app, handler);
            var next = SendMeteredAsync(client, "copy", ct);
            await WaitUntilAsync(() => core.GetStats().QueueDepths.GetValueOrDefault("copy") == 1, ct);
            Assert.False(next.IsCompleted);
            await core.ApplyCommercialSubscriptionAsync(openRestriction, ct);
            Assert.Equal(0, proof.Read("example").Subscription!.Windows.Single(row =>
                row.Observation.Window.Meter == SubscriptionMeter.WeeklyOutput).Observation.Window.Remaining);
            var receipt = new SubscriptionSettlement(first.Attempt, first.BindingStamp, SubscriptionDisposition.Included,
                [new(SubscriptionMeter.WeeklyOutput, responseStart.Window.Epoch, 12, CompleteExclusive: true)], CachedInputTokens: 0, FeesMicroUsd: 0);
            var apply = new SubscriptionUpdate("example", "exact-but-not-reflected", Settlement: receipt);
            proof.Authority.AnnounceSubscription(apply);
            await core.ApplyCommercialSubscriptionAsync(apply, ct);
            Assert.False(next.IsCompleted);
            Assert.Single(alpha.Requests);
            var revision = proof.Read("example").Sequence;
            proof.Authority.AnnounceSubscription(apply);
            await core.ApplyCommercialSubscriptionAsync(apply, ct);
            Assert.Equal(revision, proof.Read("example").Sequence);
            Assert.Equal(SubscriptionDisposition.Included, proof.Read("example").Attempts[0].Subscription!.Settlement!.Disposition);

            // Explicit coverage is the event that removes the remaining 12 units from this window.
            await ApplyWindowAsync(proof, core, new(4, responseStart.Window, null, [first.Attempt]), "verified-coverage", ct);
            using var response = await next.WaitAsync(ct);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Equal(2, alpha.Requests.Count);
            Assert.Equal(2, proof.Read("example").Attempts.Length);
            Assert.All(proof.Read("example").Attempts, row => Assert.Equal(MeteredMaximum, row.MaximumMicroUsd));
            await WaitUntilAsync(() => core.GetStats().CommercialLiability?.HeldAttempts == 0, ct);
            var newest = proof.Read("example").Sequence;
            await ApplyWindowAsync(proof, core, responseStart, "reporter-not-covered", ct);
            Assert.Equal(newest, proof.Read("example").Sequence);
            var conflicting = apply with { EvidenceId = "conflicting-usage", Settlement = receipt with
            {
                Usage = [new(SubscriptionMeter.WeeklyOutput, responseStart.Window.Epoch, 11, CompleteExclusive: true)],
            } };
            proof.Authority.AnnounceSubscription(conflicting);
            await Assert.ThrowsAsync<RouterRequestException>(() => core.ApplyCommercialSubscriptionAsync(conflicting, ct));
            Assert.Equal(newest, proof.Read("example").Sequence);
        }
    }

    [Fact(Timeout = 25_000)]
    public async Task SubscriptionResetAtFirstWriteKeepsMonthlyEpochAndReleasesOnlyProvedUnsent()
    {
        if (!OperatingSystem.IsLinux()) return;
        using var time = new CancellationTokenSource(TimeSpan.FromSeconds(18));
        var ct = time.Token;
        var capture = new Capture(Standard);
        await using var upstream = await capture.StartAsync(ct);
        var config = RouterConfigLoader.Load(MeteredDeclaration(new(upstream.Urls.Single())));
        var clock = new SubscriptionClock(new(2025, 10, 2, 12, 0, 0, TimeSpan.Zero));
        using var proof = await SpendProof.CreateAsync(config, subscriptions: [SubscriptionPlanFor(config)], cancellationToken: ct);
        await using var store = await proof.OpenSubscriptionAsync(true, clock, ct);
        var permit = SpendPermit(store);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resumed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        permit.BeforeConnectForTests = async (_, token) =>
        {
            entered.TrySetResult();
            await resumed.Task.WaitAsync(token);
        };
        await using var app = await RouterAsync(config, permit, ct);
        var core = app.Services.GetRequiredService<RouterCore>();
        using var handler = DirectHandler();
        using var client = ClientAt(app, handler);
        await SeedWindowsAsync(proof, core, clock.UtcNow, weeklyOutput: 15, ct);
        var pending = SendMeteredAsync(client, "public", ct);
        try
        {
            await entered.Task.WaitAsync(ct);
            clock.UtcNow += TimeSpan.FromDays(1);
            var weekly = Window(SubscriptionMeter.WeeklyOutput, clock.UtcNow.AddDays(-1), 15);
            await ApplyWindowAsync(proof, core, new(2, weekly with
            {
                Epoch = "week-two", StartsAt = weekly.ResetsAt, ResetsAt = weekly.ResetsAt.AddDays(7),
            }, null, []), "week-rollover", ct);
            resumed.TrySetResult();
            using var response = await pending.WaitAsync(ct);
            Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
            Assert.Empty(capture.Requests);
            await WaitUntilAsync(() => core.GetStats().CommercialLiability?.HeldAttempts == 0, ct);
            var saved = proof.Read("example");
            Assert.Equal(CommercialSpendPhase.NeverSent, Assert.Single(saved.Attempts).Phase);
            Assert.Equal("month-one", saved.Subscription!.Windows.Single(row => row.Observation.Window.Meter == SubscriptionMeter.MonthlyOutput)
                .Observation.Window.Epoch);
            Assert.Equal("week-one", saved.Subscription.Windows.Single(row => row.Observation.Window.Meter == SubscriptionMeter.WeeklyInput)
                .Observation.Window.Epoch);
            Assert.Equal(0, core.GetStats().CommercialLiability?.UnresolvedMicroUsd);
        }
        finally { resumed.TrySetResult(); }
    }

    [Fact]
    public void LegacySubscriptionAbsencePreservesLiteralJournalBytes()
    {
        const string literal = """
            {"Domain":"11111111-1111-1111-1111-111111111111","Enrollment":"original","Account":"fixture","Sequence":1,"Attempts":[{"Attempt":"22222222-2222-2222-2222-222222222222","Writer":"33333333-3333-3333-3333-333333333333","CapacityStamp":"capacity","BindingStamp":"binding","PolicyRevision":4,"MaximumMicroUsd":7,"Budgets":["fixture"],"Phase":0,"UpstreamRetired":false,"SettledMicroUsd":null,"ReceiptStamp":null,"Billing":null,"SupersededBilling":null,"SupersededReceiptStamp":null,"RetirementReceiptStamp":null,"RateScope":null,"RateKnown":false,"RateHoldTicks":0,"RateReceiptStamp":null,"PriorRateReceiptStamps":null}]}
            """;
        var raw = Encoding.UTF8.GetBytes(literal);
        var parsed = JsonSerializer.Deserialize(raw, CommercialSpendJson.Default.CommercialSpendSnapshot);
        Assert.NotNull(parsed);
        Assert.Null(parsed.Subscription);
        Assert.Null(Assert.Single(parsed.Attempts).Subscription);
        Assert.Equal(raw, JsonSerializer.SerializeToUtf8Bytes(parsed, CommercialSpendJson.Default.CommercialSpendSnapshot));
        var next = parsed with { Sequence = 2 };
        Assert.Equal(literal.Replace("\"Sequence\":1", "\"Sequence\":2", StringComparison.Ordinal),
            JsonSerializer.Serialize(next, CommercialSpendJson.Default.CommercialSpendSnapshot));
        Assert.Equal(1000, new SubscriptionRoute("p", "m", null, DocumentedOmission: true).Factor);
        Assert.Null(new SubscriptionRoute("p", "m", null).Factor);
        Assert.Null(new SubscriptionRoute("p", "m", 0).Factor);
        Assert.Equal(2, CommercialSubscription.RoundUp(1001, 1000));
        Assert.Null(CommercialSubscription.RoundUp(UInt128.MaxValue, 1000));
    }

    [Theory(Timeout = 25_000)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StrictIncludedModeRequiresVerifiedUpstreamNoOverage(bool verified)
    {
        if (!OperatingSystem.IsLinux()) return;
        using var time = new CancellationTokenSource(TimeSpan.FromSeconds(18));
        var ct = time.Token;
        var capture = new Capture(Standard);
        await using var upstream = await capture.StartAsync(ct);
        var config = RouterConfigLoader.Load(MeteredDeclaration(new(upstream.Urls.Single())));
        var clock = new SubscriptionClock(new(2025, 10, 2, 12, 0, 0, TimeSpan.Zero));
        using var proof = await SpendProof.CreateAsync(config,
            subscriptions: [SubscriptionPlanFor(config, SubscriptionMode.IncludedOnly, verified)], cancellationToken: ct);
        await using var store = await proof.OpenSubscriptionAsync(true, clock, ct);
        await using var app = await RouterAsync(config, SpendPermit(store), ct);
        var core = app.Services.GetRequiredService<RouterCore>();
        using var handler = DirectHandler();
        using var client = ClientAt(app, handler);
        await SeedWindowsAsync(proof, core, clock.UtcNow, weeklyOutput: 15, ct);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var request = SendMeteredAsync(client, "public", stop.Token);
        if (verified)
        {
            using var response = await request.WaitAsync(ct);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Single(capture.Requests);
            Assert.Equal(MeteredMaximum, Assert.Single(proof.Read("example").Attempts).MaximumMicroUsd);
        }
        else
        {
            await WaitUntilAsync(() => core.GetStats().QueueDepths.GetValueOrDefault("public") == 1, ct);
            Assert.Empty(capture.Requests);
            Assert.Empty(proof.Read("example").Attempts);
            await stop.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => request);
        }
    }

    [Fact(Timeout = 25_000)]
    public async Task APreparedSubscriptionAttemptFromAnExpiredEpochFailsExactTakeBeforeAnOriginalCanRequalify()
    {
        if (!OperatingSystem.IsLinux()) return;
        using var time = new CancellationTokenSource(TimeSpan.FromSeconds(18));
        var ct = time.Token;
        var capture = new Capture(Standard);
        await using var upstream = await capture.StartAsync(ct);
        var config = RouterConfigLoader.Load(MeteredDeclaration(new(upstream.Urls.Single())));
        var clock = new SubscriptionClock(new(2025, 10, 2, 12, 0, 0, TimeSpan.Zero));
        using var proof = await SpendProof.CreateAsync(config, subscriptions: [SubscriptionPlanFor(config)], cancellationToken: ct);
        await using var store = await proof.OpenSubscriptionAsync(true, clock, ct);
        await using var app = await RouterAsync(config, SpendPermit(store), ct);
        var core = app.Services.GetRequiredService<RouterCore>();
        using var handler = DirectHandler();
        using var client = ClientAt(app, handler);
        var originalTime = clock.UtcNow;
        await SeedWindowsAsync(proof, core, originalTime, weeklyOutput: 15, ct);
        var account = proof.Authority.Hold("example");
        var request = SendMeteredAsync(client, "public", ct);
        try
        {
            await account.Entered.Task.WaitAsync(ct);
            await WaitForCommercialBlockAsync(core, "public", "route_preparing", ct);
            var wait = Assert.Single(core.Events.Replay(0), row => row.Model == "public" && row.QueueDispatch?.Reason == "route_preparing");
            Assert.Same(wait.QueueDispatch, core.TryGetTicket(wait.TicketId!)?.QueueDispatch);
            clock.UtcNow = originalTime.AddDays(1);
            Assert.Null(core.TryGetTicket(wait.TicketId!)?.QueueDispatch);
            Assert.Empty(capture.Requests);
        }
        finally { account.Release.TrySetResult(); }
        await WaitUntilAsync(() => proof.Read("example").Attempts is [{ Phase: CommercialSpendPhase.NeverSent }], ct);
        Assert.Empty(capture.Requests);
        Assert.False(request.IsCompleted);
        foreach (var meter in new[] { SubscriptionMeter.WeeklyInput, SubscriptionMeter.WeeklyOutput })
        {
            var prior = Window(meter, originalTime, meter == SubscriptionMeter.WeeklyOutput ? 15 : 1_000_000);
            var newer = prior with { Epoch = "week-two", StartsAt = prior.ResetsAt, ResetsAt = prior.ResetsAt.AddDays(7) };
            await ApplyWindowAsync(proof, core, new(2, newer, null, []), $"period-{meter}", ct);
        }
        using var response = await request.WaitAsync(ct);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Single(capture.Requests);
        Assert.Single(core.Events.Replay(0), entry => entry.Kind == "request.enqueued" && entry.Model == "public");
        Assert.Equal(2, proof.Read("example").Attempts.Length);
    }

    [Theory(Timeout = 30_000)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LosingSharedSubscriptionFitAtTakeUsesTheRealEligibleAlternate(bool losesFit)
    {
        if (!OperatingSystem.IsLinux()) return;
        using var time = new CancellationTokenSource(TimeSpan.FromSeconds(23));
        var ct = time.Token;
        var primary = new Capture(Standard);
        var alternate = new Capture(Standard);
        await using var primaryApp = await primary.StartAsync(ct);
        await using var alternateApp = await alternate.StartAsync(ct);
        var config = RouterConfigLoader.Load(MeteredDeclaration(new(primaryApp.Urls.Single())) +
            MeteredDeclaration(new(primaryApp.Urls.Single()), "alias", "copy", root: false) +
            MeteredDeclaration(new(alternateApp.Urls.Single()), "metered", "copy", "separate-account", root: false));
        var clock = new SubscriptionClock(new(2025, 10, 2, 12, 0, 0, TimeSpan.Zero));
        using var proof = await SpendProof.CreateAsync(config, subscriptions: [SubscriptionPlanFor(config)], cancellationToken: ct);
        await using var store = await proof.OpenSubscriptionAsync(true, clock, ct);
        await using var app = await RouterAsync(config, SpendPermit(store), ct);
        var core = app.Services.GetRequiredService<RouterCore>();
        using var handler = DirectHandler();
        using var client = ClientAt(app, handler);
        await SeedWindowsAsync(proof, core, clock.UtcNow, weeklyOutput: 30, ct);
        using var first = await SendMeteredAsync(client, "public", ct);
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        await WaitUntilAsync(() => core.GetStats().CommercialLiability?.HeldAttempts == 0, ct);
        var reporter = Assert.Single(proof.Read("example").Attempts);
        var preparing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var advance = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        core.BeforeAdmissionCommitForTests = ticket =>
        {
            if (ticket.Model == "copy" && preparing.TrySetResult()) advance.Task.WaitAsync(ct).GetAwaiter().GetResult();
        };
        var pending = SendMeteredAsync(client, "copy", ct);
        try
        {
            await preparing.Task.WaitAsync(ct);
            Assert.Single(primary.Requests);
            Assert.Empty(alternate.Requests);
            if (losesFit)
                await ApplyWindowAsync(proof, core, new(2, Window(SubscriptionMeter.WeeklyOutput, clock.UtcNow, 15), reporter.Attempt, []),
                    "last-allowance", ct);
        }
        finally { advance.TrySetResult(); }
        using var result = await pending.WaitAsync(ct);
        Assert.Equal(HttpStatusCode.OK, result.StatusCode);
        Assert.Equal(losesFit ? 1 : 2, primary.Requests.Count);
        Assert.Equal(losesFit ? 1 : 0, alternate.Requests.Count);
        Assert.Equal(losesFit ? 1 : 2, proof.Read("example").Attempts.Length);
        Assert.Equal(losesFit ? 1 : 0, proof.Read("separate-account").Attempts.Length);
        Assert.Single(core.Events.Replay(0), entry => entry.Kind == "request.enqueued" && entry.Model == "copy");
    }

    private sealed class SubscriptionClock(DateTimeOffset utc) : TimeProvider
    {
        internal DateTimeOffset UtcNow { get; set; } = utc;
        public override DateTimeOffset GetUtcNow() => UtcNow;
    }

    private static SubscriptionPlan SubscriptionPlanFor(RouterConfig config, SubscriptionMode mode = SubscriptionMode.PreferIncluded,
        bool noOverage = false) => new("example", mode, noOverage,
        [.. config.CommercialProviders.Values.Where(static provider => provider.Enabled && provider.Account == "example")
            .SelectMany(provider => provider.Models.Keys.Select(model => new SubscriptionRoute(provider.Name, model, 1500)))]);

    private static SubscriptionWindow Window(SubscriptionMeter meter, DateTimeOffset now, long remaining)
    {
        var weekly = meter is SubscriptionMeter.WeeklyInput or SubscriptionMeter.WeeklyOutput;
        return new(meter, weekly ? "week-one" : "month-one", now.AddDays(-1), now.AddDays(weekly ? 1 : 20),
            SubscriptionAvailability.Measured, remaining);
    }

    private static async Task SeedWindowsAsync(SpendProof proof, RouterCore core, DateTimeOffset now, long weeklyOutput, CancellationToken ct)
    {
        foreach (var meter in CommercialSubscription.Meters)
        {
            var window = Window(meter, now, meter == SubscriptionMeter.WeeklyOutput ? weeklyOutput : 1_000_000);
            await ApplyWindowAsync(proof, core, new(1, window, null, []), $"fixture-{meter}", ct);
        }
    }

    private static async Task ApplyWindowAsync(SpendProof proof, RouterCore core, SubscriptionObservation observation, string id,
        CancellationToken ct)
    {
        var update = new SubscriptionUpdate("example", id, observation);
        proof.Authority.AnnounceSubscription(update);
        await core.ApplyCommercialSubscriptionAsync(update, ct);
    }
}
