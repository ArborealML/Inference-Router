using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;

namespace Arboreal.InferenceRouter.Tests;

public sealed partial class DirectChatTransportTests
{
    [Theory(Timeout = 20_000)]
    [InlineData(false, 0)]
    [InlineData(true, 0)]
    [InlineData(true, 1)]
    public async Task PartialSubscriptionUsageKeepsTheMaximumInAnUnexcludedEpochAfterRestart(bool reset, int nextEpochPartial)
    {
        if (!OperatingSystem.IsLinux()) return;
        using var time = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = time.Token;
        var capture = new Capture(Standard);
        await using var upstream = await capture.StartAsync(ct);
        var config = RouterConfigLoader.Load(MeteredDeclaration(new(upstream.Urls.Single())));
        var provider = config.CommercialProviders["fixture"];
        var clock = new SubscriptionClock(new(2025, 10, 2, 12, 0, 0, TimeSpan.Zero));
        var prior = Window(SubscriptionMeter.WeeklyOutput, clock.UtcNow, 30);
        var scope = CommercialScopeIdentity.For(provider, provider.Models["public"]);
        using var proof = await SpendProof.CreateAsync(config, subscriptions: [SubscriptionPlanFor(config)], cancellationToken: ct);
        CommercialSpendRecord first;
        SubscriptionUpdate usage;
        SubscriptionUpdate raised;
        await using (var store = await proof.OpenSubscriptionAsync(true, clock, ct))
        {
            await using var app = await RouterAsync(config, SpendPermit(store), ct);
            var core = app.Services.GetRequiredService<RouterCore>();
            using var handler = DirectHandler();
            using var client = ClientAt(app, handler);
            await SeedWindowsAsync(proof, core, clock.UtcNow, weeklyOutput: 30, ct);
            using var response = await SendMeteredAsync(client, "public", ct);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            await WaitUntilAsync(() => core.GetStats().CommercialLiability?.HeldAttempts == 0, ct);
            first = Assert.Single(proof.Read("example").Attempts);
            usage = new SubscriptionUpdate("example", "partial-prior-usage", Settlement: new(first.Attempt, first.BindingStamp,
                SubscriptionDisposition.Unknown, [new(SubscriptionMeter.WeeklyOutput, prior.Epoch, 2)]));
            proof.Authority.AnnounceSubscription(usage);
            await core.ApplyCommercialSubscriptionAsync(usage, ct);
            var current = prior with { Remaining = 20 };
            if (reset)
            {
                clock.UtcNow = prior.ResetsAt;
                var previousInput = Window(SubscriptionMeter.WeeklyInput, clock.UtcNow.AddDays(-1), 1_000_000);
                await ApplyWindowAsync(proof, core, new(2, previousInput with
                {
                    StartsAt = clock.UtcNow, ResetsAt = clock.UtcNow.AddDays(7), Epoch = "week-two",
                }, null, []), "weekly-input-reset", ct);
                current = current with { StartsAt = clock.UtcNow, ResetsAt = clock.UtcNow.AddDays(7), Epoch = "week-two" };
            }
            await ApplyWindowAsync(proof, core, new(2, current, null, []), "weekly-output-open", ct);
            raised = usage with
            {
                EvidenceId = "larger-partial",
                Settlement = usage.Settlement! with { Usage = [new(SubscriptionMeter.WeeklyOutput, prior.Epoch, 3)] },
            };
            proof.Authority.AnnounceSubscription(raised);
            proof.Authority.AcknowledgeThenFail = "example";
            await Assert.ThrowsAsync<RouterRequestException>(() => core.ApplyCommercialSubscriptionAsync(raised, ct));
            Assert.True(File.Exists(proof.AccountPath("example") + ".proposed"));
        }

        await using (var reopened = await proof.OpenSubscriptionAsync(false, clock, ct))
        {
            var quote = Assert.IsType<SubscriptionQuote>(first.Subscription?.Quote);
            Assert.Equal(SubscriptionPrediction.NotEnrolled, reopened.PreviewSubscription(scope, MeteredMaximum, quote, overflow: false));
            Assert.Single(capture.Requests);
            await using var app = await RouterAsync(config, SpendPermit(reopened), ct);
            var core = app.Services.GetRequiredService<RouterCore>();
            Assert.Equal("commercial_subscription_authority_unavailable", reopened.Probe(scope, MeteredMaximum, quote));
            await core.ApplyCommercialSubscriptionAsync(raised, ct);
            var retained = proof.Read("example").Attempts[0].Subscription!.Settlement!;
            Assert.Equal(SubscriptionDisposition.Unknown, retained.Disposition);
            Assert.Equal(3, Assert.Single(retained.Usage).Consumed);
            Assert.Equal("commercial_subscription_fit_unavailable", reopened.Probe(scope, MeteredMaximum, quote));
            var partialHead = proof.Read("example").Sequence;
            proof.Authority.AnnounceSubscription(usage);
            await core.ApplyCommercialSubscriptionAsync(usage, ct);
            Assert.Equal(partialHead, proof.Read("example").Sequence);
            Assert.Equal("commercial_subscription_fit_unavailable", reopened.Probe(scope, MeteredMaximum, quote));
            if (reset)
            {
                var otherEpoch = usage with
                {
                    EvidenceId = "partial-other-epoch",
                    Settlement = usage.Settlement! with { Usage = [new(SubscriptionMeter.WeeklyOutput, "week-two", nextEpochPartial)] },
                };
                proof.Authority.AnnounceSubscription(otherEpoch);
                await core.ApplyCommercialSubscriptionAsync(otherEpoch, ct);
                var acrossEpochs = proof.Read("example").Attempts[0].Subscription!.Settlement!.Usage;
                Assert.Equal(new long[] { 3, nextEpochPartial }, acrossEpochs.Select(static usage => usage.Consumed));
                Assert.Equal("commercial_subscription_fit_unavailable", reopened.Probe(scope, MeteredMaximum, quote));
            }
            var complete = usage with
            {
                EvidenceId = "complete-attribution",
                Settlement = usage.Settlement! with
                {
                    Usage = [new(SubscriptionMeter.WeeklyOutput, prior.Epoch, 4, CompleteExclusive: true)],
                },
            };
            proof.Authority.AnnounceSubscription(complete);
            if (nextEpochPartial > 0)
            {
                var beforeConflict = proof.Read("example").Sequence;
                await Assert.ThrowsAsync<RouterRequestException>(() => core.ApplyCommercialSubscriptionAsync(complete, ct));
                Assert.Equal("commercial_subscription_authority_unavailable", reopened.Probe(scope, MeteredMaximum, quote));
                Assert.Equal(beforeConflict, proof.Read("example").Sequence);
                Assert.Single(capture.Requests);
                return;
            }

            await core.ApplyCommercialSubscriptionAsync(complete, ct);
            Assert.True(Assert.Single(proof.Read("example").Attempts[0].Subscription!.Settlement!.Usage).CompleteExclusive);
            Assert.Equal(SubscriptionPrediction.Included, reopened.PreviewSubscription(scope, MeteredMaximum, quote, overflow: false));
            var sequence = proof.Read("example").Sequence;
            proof.Authority.AnnounceSubscription(usage);
            await core.ApplyCommercialSubscriptionAsync(usage, ct);
            Assert.Equal(sequence, proof.Read("example").Sequence);
            using var handler = DirectHandler();
            using var client = ClientAt(app, handler);
            using var next = await SendMeteredAsync(client, "public", ct);
            Assert.Equal(HttpStatusCode.OK, next.StatusCode);
            Assert.Equal(2, capture.Requests.Count);
        }
    }

    [Fact(Timeout = 20_000)]
    public async Task VerifiedInapplicableMetersSkipLegacyExposureButMeasuredMetersStillRequireCoverage()
    {
        if (!OperatingSystem.IsLinux()) return;
        using var time = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = time.Token;
        var capture = new Capture(Standard);
        await using var upstream = await capture.StartAsync(ct);
        var config = RouterConfigLoader.Load(MeteredDeclaration(new(upstream.Urls.Single())));
        var provider = config.CommercialProviders["fixture"];
        var clock = new SubscriptionClock(new(2025, 10, 2, 12, 0, 0, TimeSpan.Zero));
        using var proof = await SpendProof.CreateAsync(config, cancellationToken: ct);
        var originalPlan = SubscriptionPlanFor(config);
        CommercialSpendRecord legacy;
        await using (var store = await proof.OpenSubscriptionAsync(true, clock, ct))
        {
            await using var app = await RouterAsync(config, SpendPermit(store), ct);
            var core = app.Services.GetRequiredService<RouterCore>();
            using var handler = DirectHandler();
            using var client = ClientAt(app, handler);
            using var result = await SendMeteredAsync(client, "public", ct);
            Assert.Equal(HttpStatusCode.OK, result.StatusCode);
            await WaitUntilAsync(() => core.GetStats().CommercialLiability?.HeldAttempts == 0, ct);
            legacy = Assert.Single(proof.Read("example").Attempts);
            Assert.Null(legacy.Subscription);
        }

        await using (var reopened = await proof.OpenSubscriptionAsync(false, clock, ct, [originalPlan]))
        {
            await using var app = await RouterAsync(config, SpendPermit(reopened), ct);
            var core = app.Services.GetRequiredService<RouterCore>();
            var required = Window(SubscriptionMeter.WeeklyOutput, clock.UtcNow, 30);
            foreach (var meter in CommercialSubscription.Meters)
            {
                var window = meter == required.Meter ? required : Window(meter, clock.UtcNow, 0) with
                {
                    Availability = SubscriptionAvailability.Inapplicable,
                    Remaining = null,
                };
                await ApplyWindowAsync(proof, core, new(1, window, null, []), $"legacy-{meter}", ct);
            }
            var stored = Assert.Single(proof.Read("example").Attempts);
            Assert.Equal(legacy.BindingStamp, stored.BindingStamp);
            var scope = CommercialScopeIdentity.For(provider, provider.Models["public"]);
            var quote = Assert.IsType<SubscriptionQuote>(reopened.QuoteSubscription(provider, "public",
                Encoding.UTF8.GetBytes(Assert.Single(capture.Requests).Body)));
            Assert.Equal(SubscriptionPrediction.NotEnrolled, reopened.PreviewSubscription(scope, MeteredMaximum, quote, overflow: false));
            await ApplyWindowAsync(proof, core, new(2, required, null, [legacy.Attempt]), "covered-legacy-measured", ct);
            Assert.Equal(SubscriptionPrediction.Included, reopened.PreviewSubscription(scope, MeteredMaximum, quote, overflow: false));
            using var handler = DirectHandler();
            using var client = ClientAt(app, handler);
            using var reply = await SendMeteredAsync(client, "public", ct);
            Assert.Equal(HttpStatusCode.OK, reply.StatusCode);
            Assert.Equal(2, capture.Requests.Count);
        }

        var changed = originalPlan with { Routes = originalPlan.Routes.Select(static route => route with { FactorMilli = 2000 }).ToArray() };
        await using (var rotated = await proof.OpenSubscriptionAsync(false, clock, ct, [changed]))
        {
            var saved = proof.Read("example");
            Assert.Equal(2, saved.Attempts.Length);
            Assert.Equal(legacy.BindingStamp, saved.Attempts[0].BindingStamp);
            var quote = Assert.IsType<SubscriptionQuote>(rotated.QuoteSubscription(provider, "public",
                Encoding.UTF8.GetBytes(capture.Requests.First().Body)));
            Assert.NotEqual(saved.Subscription!.PlanStamp, quote.PlanStamp);
            Assert.Equal("commercial_subscription_authority_unavailable", rotated.Probe(
                CommercialScopeIdentity.For(provider, provider.Models["public"]), MeteredMaximum, quote));
        }

        await using (var restored = await proof.OpenSubscriptionAsync(false, clock, ct, [originalPlan]))
        {
            var quote = Assert.IsType<SubscriptionQuote>(restored.QuoteSubscription(provider, "public",
                Encoding.UTF8.GetBytes(capture.Requests.First().Body)));
            Assert.Equal(proof.Read("example").Subscription!.PlanStamp, quote.PlanStamp);
            Assert.Null(restored.Probe(CommercialScopeIdentity.For(provider, provider.Models["public"]), MeteredMaximum, quote));
        }
    }

    [Fact]
    public void OldSubscriptionReceiptRetainsItsVerifiedIdentityAndPartialMeaning()
    {
        const string literal = """
            {"Account":"example","EvidenceId":"old-receipt","Observation":null,"Settlement":{"Attempt":"22222222-2222-2222-2222-222222222222","BindingStamp":"aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa","Disposition":0,"Usage":[{"Meter":2,"Epoch":"week-one","Consumed":2}],"CachedInputTokens":null,"ReasoningTokens":null,"FeesMicroUsd":null}}
            """;
        var bytes = Encoding.UTF8.GetBytes(literal);
        var decoded = Assert.IsType<SubscriptionUpdate>(JsonSerializer.Deserialize(bytes, CommercialSpendJson.Default.SubscriptionUpdate));
        Assert.True(decoded.Valid);
        Assert.False(Assert.Single(decoded.Settlement!.Usage).CompleteExclusive);
        Assert.Equal(bytes, JsonSerializer.SerializeToUtf8Bytes(decoded, CommercialSpendJson.Default.SubscriptionUpdate));
        Assert.Equal("f68670e177c5da9409f717513927d8487a0554bf1e4505bad84198d95cdbd01e", CommercialSubscription.Ingress(decoded).Stamp);
        var complete = decoded with { Settlement = decoded.Settlement with
        {
            Usage = [new(SubscriptionMeter.WeeklyOutput, "week-one", 2, CompleteExclusive: true)],
        } };
        Assert.NotEqual(CommercialSubscription.Ingress(decoded), CommercialSubscription.Ingress(complete));
    }
}
