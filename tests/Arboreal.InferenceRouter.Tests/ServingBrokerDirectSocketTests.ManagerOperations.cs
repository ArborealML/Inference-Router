using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Net;
using Arboreal.InferenceRouter.Lifecycle;
using Arboreal.InferenceRouter.Server;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;

namespace Arboreal.InferenceRouter.Tests;

public sealed partial class ServingBrokerDirectSocketTests
{
    [Fact]
    public void ManagerOperationRestartsWithTheAcceptedIntentAndTheCancellationFence()
    {
        using var fixture = new BrokerDiskFixture();
        var ledger = OpenManagerLedger(fixture, out var authority);
        var now = DateTimeOffset.UtcNow;
        var delayed = ManagerUse(fixture.Binding, authority, 1, now);
        Assert.Equal(ManagerReplyKind.Unknown, ledger.ReconcileManager(delayed).Outcome);
        var cancelled = ledger.SignalManager(new(delayed, Delivery: null), now);
        Assert.Equal(ManagerReplyKind.Known, cancelled.Outcome);
        Assert.True(cancelled.Disposition?.IsSettled);

        var first = ManagerUse(fixture.Binding, authority, 2, now);
        var second = ManagerUse(fixture.Binding, authority, 3, now);
        var excess = ManagerUse(fixture.Binding, authority, 4, now);
        Assert.Equal(ManagerReplyKind.Accepted, ledger.OfferManager(first, now).Outcome);
        Assert.Equal(ManagerReplyKind.Accepted, ledger.OfferManager(second, now).Outcome);
        Assert.Equal(ManagerReplyKind.Refused, ledger.OfferManager(excess, now).Outcome);
        Assert.True(ledger.TryBeginManagerEffect(first, now));
        Assert.True(ledger.IsCurrentManagerDispatch(first, now));
        Assert.False(ledger.IsCurrentManagerDispatch(first, first.Deadline));

        var reopened = fixture.Ledger();
        Assert.True(reopened.BindManager(authority));
        var old = authority with { Writer = Guid.NewGuid() };
        Assert.False(reopened.BindManager(old));
        Assert.Equal(ManagerReplyKind.Fenced, reopened.OfferManager(ManagerUse(fixture.Binding, old, 5, now), now).Outcome);
        Assert.Equal(cancelled, reopened.OfferManager(delayed, now));
        Assert.False(reopened.TryBeginManagerEffect(delayed, now));
        Assert.Equal(ManagerReplyKind.Conflict, reopened.OfferManager(first with { BodyDigest = new string('E', 64) }, now).Outcome);
        var recovered = reopened.OfferManager(first, now);
        Assert.Equal(ManagerReplyKind.Known, recovered.Outcome);
        Assert.Equal(ManagerEffect.Possible, recovered.Disposition?.Effect);
        Assert.False(reopened.TryBeginManagerEffect(first, now));

        Assert.True(reopened.MarkManagerResponseEnd(first, now));
        Assert.False(reopened.SettleManagerUse(first, new(VerifiedRetirement.Confirmed), now));
        var departed = reopened.SignalManager(new(first, ManagerDelivery.Departed), now);
        Assert.Equal(ManagerRetirement.Pending, departed.Disposition?.Retirement);
        Assert.False(departed.Disposition?.IsSettled);
        Assert.False(reopened.IsCurrentManagerDispatch(first, now));
        Assert.False(reopened.SettleManagerUse(first, new(VerifiedRetirement.Unconfirmed), now));
        Assert.True(reopened.SettleManagerUse(first, new(VerifiedRetirement.Confirmed), now));
        Assert.Equal(ManagerRetirement.Retired, fixture.Ledger().ReconcileManager(first).Disposition?.Retirement);
        Assert.Equal(ManagerReplyKind.Accepted, reopened.OfferManager(excess, now).Outcome);
    }

    [Fact]
    public void ManagedOperationDeadlineKeepsAnAnchoredOfferAcrossPolicyShrinkAndRefusesUnacceptedOversizedWork()
    {
        using var fixture = new BrokerDiskFixture(slots: 2);
        var originalLedger = OpenManagerLedger(fixture, out var authority, 600_000);
        var issued = DateTimeOffset.UtcNow;
        var original = WithDeadline(ManagerUse(fixture.Binding, authority, 1, issued), issued, 600_000);
        var delayed = WithDeadline(ManagerUse(fixture.Binding, authority, 2, issued), issued, 600_000);
        Assert.Equal(ManagerReplyKind.Accepted, originalLedger.OfferManager(original, issued).Outcome);

        var current = issued.AddMinutes(9);
        var reopened = fixture.Ledger(90_000);
        Assert.True(reopened.BindManager(authority));
        Assert.Equal(original, reopened.OfferManager(original, current).Disposition?.Offer);
        Assert.True(reopened.TryBeginManagerEffect(original, current));
        Assert.False(reopened.TryBeginManagerEffect(original, current));
        Assert.True(reopened.IsCurrentManagerDispatch(original, original.Deadline.AddTicks(-1)));
        Assert.False(reopened.IsCurrentManagerDispatch(original, original.Deadline));
        Assert.Equal(ManagerRetirement.Pending, reopened.ReconcileManager(original).Disposition?.Retirement);
        Assert.Equal(ManagerReplyKind.Conflict, reopened.OfferManager(original with { Deadline = current.AddSeconds(1) }, current).Outcome);
        Assert.Equal(ManagerReplyKind.Refused, reopened.OfferManager(delayed, current).Outcome);
        Assert.Equal(ManagerReplyKind.Unknown, reopened.ReconcileManager(delayed).Outcome);
        Assert.Equal(ManagerRetirement.NoUse, reopened.SignalManager(new(delayed, null), current).Disposition?.Retirement);
        Assert.Equal(ManagerRetirement.NoUse, reopened.OfferManager(delayed, current).Disposition?.Retirement);
        Assert.False(reopened.TryBeginManagerEffect(delayed, current));

        var compliant = WithDeadline(ManagerUse(fixture.Binding, authority, 3, current), current, 90_000);
        Assert.Equal(ManagerReplyKind.Accepted, reopened.OfferManager(compliant, current).Outcome);
        var legacy = ManagerUse(fixture.Binding, authority, 4, current);
        Assert.False(ManagedOperationDeadline.AllowsNew(legacy, current, 90_000));
        Assert.True(ManagedOperationDeadline.AllowsNew(legacy, current, 300_000));
    }

    [Theory]
    [InlineData(119_999, true)]
    [InlineData(120_000, true)]
    [InlineData(120_001, true)]
    [InlineData(300_001, true)]
    [InlineData(599_999, true)]
    [InlineData(600_000, false)]
    public void ManagedOperationDeadlineBoundsActivationReadinessAtTheOfferedCutoff(int elapsedMs, bool expected)
    {
        using var fixture = new BrokerDiskFixture();
        var ledger = OpenManagerLedger(fixture, out var authority, 600_000);
        var issued = DateTimeOffset.UtcNow;
        var offer = WithDeadline(ManagerUse(fixture.Binding, authority, 1, issued), issued, 600_000) with
        { Kind = ManagerOfferKind.Activate, Route = null };
        Assert.Equal(ManagerReplyKind.Accepted, ledger.OfferManager(offer, issued).Outcome);
        Assert.True(ledger.TryBeginManagerEffect(offer, issued));
        Assert.Equal(expected, ledger.MarkManagerReady(offer, fixture.Binding.Route, issued.AddMilliseconds(elapsedMs)));
        var retained = ledger.ReconcileManager(offer).Disposition;
        Assert.Equal(offer, retained?.Offer);
        Assert.Equal(expected ? ManagerEffect.Ready : ManagerEffect.Possible, retained?.Effect);
        Assert.False(ledger.TryBeginManagerEffect(offer, issued.AddMilliseconds(elapsedMs)));
    }

    private static ManagerOffer WithDeadline(ManagerOffer offer, DateTimeOffset issued, int milliseconds) =>
        offer with { Deadline = issued.AddMilliseconds(milliseconds), HostDeadline = new(issued, milliseconds) };

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ManagerConclusiveNoUseCanBeAnchoredBeforeTheDelegatedWriterReportsDeparture(bool cancel)
    {
        ManagerDelivery? delivery = cancel ? null : ManagerDelivery.Departed;
        using var fixture = new BrokerDiskFixture(slots: 1);
        var ledger = OpenManagerLedger(fixture, out var authority);
        var now = DateTimeOffset.UtcNow;
        var commercial = Guid.NewGuid();
        var delegation = new ManagerDelegationAuthority(commercial, new string('A', 64));
        Assert.True(ledger.BindManager(authority, new string('B', 64), delegation));
        var previous = new ManagerWriterIncarnation(1, ManagerWriterIncarnation.IngressFor(authority.Writer, 1),
            commercial, Guid.NewGuid(), new string('C', 64));
        var writer = previous with { RecoveryEpoch = 2, Ingress = ManagerWriterIncarnation.IngressFor(authority.Writer, 2),
            CommercialEpoch = Guid.NewGuid() };
        var firstGrant = new ManagerWriterGrant(authority, previous, new string('D', 64), now.AddSeconds(-1), now.AddMinutes(1));
        Assert.True(ledger.InstallManagerGrant(firstGrant, now));
        Assert.True(ledger.InstallManagerGrant(firstGrant with { Incarnation = writer }, now));
        var authorization = new ManagerOfferAuthorization(writer, Guid.NewGuid(), "owner", Guid.NewGuid().ToString("N"),
            1, new string('E', 64));
        var original = ManagerUse(fixture.Binding, authority, 1, now) with { Authorization = authorization, RetainProofUntilAdopted = true };
        var next = ManagerUse(fixture.Binding, authority, 2, now) with { Authorization = authorization, RetainProofUntilAdopted = true };
        Assert.Equal(ManagerReplyKind.Accepted, ledger.OfferManager(original, now).Outcome);
        Assert.True(ledger.TryBeginManagerEffect(original, now));
        Assert.Equal(ManagerReplyKind.Fenced, ledger.SignalManager(new(original, ManagerDelivery.Departed), now).Outcome);
        Assert.False(ledger.SettleManagerUse(original, new(VerifiedRetirement.Unconfirmed), now));
        Assert.True(ledger.SettleManagerUse(original, new(VerifiedRetirement.NoUse), now));

        var reopened = fixture.Ledger();
        Assert.Equal(ManagerRetirement.NoUse, reopened.ReconcileManager(original).Disposition?.Retirement);
        Assert.Equal(ManagerDelivery.Pending, reopened.ReconcileManager(original).Disposition?.Delivery);
        Assert.Equal(ManagerReplyKind.Fenced, reopened.SignalManager(new(original, delivery, CurrentWriter: previous), now).Outcome);
        Assert.Equal(ManagerReplyKind.Refused, reopened.OfferManager(next, now).Outcome);
        var departure = reopened.SignalManager(new(original, delivery, CurrentWriter: writer), now);
        Assert.Equal(ManagerReplyKind.Known, departure.Outcome);
        Assert.True(departure.Disposition?.IsSettled);
        Assert.Equal(ManagerRetirement.NoUse, departure.Disposition?.Retirement);
        Assert.True(departure.Disposition?.CancelRequested);
        var later = now.AddSeconds(1);
        Assert.Equal(departure, reopened.SignalManager(new(original, delivery, CurrentWriter: writer), later));
        Assert.Equal(departure, reopened.SignalManager(new(original, ManagerDelivery.Departed, CurrentWriter: writer), later));
        Assert.Equal(ManagerReplyKind.Refused, reopened.SignalManager(new(original, ManagerDelivery.Delivered, CurrentWriter: writer), later).Outcome);
        Assert.Equal(ManagerReplyKind.Known, reopened.OfferManager(original, now).Outcome);
        Assert.Equal(ManagerReplyKind.Accepted, reopened.OfferManager(next, now).Outcome);
    }

    [Fact]
    public void ManagerOperationCompactionRetainsUnsettledWorkAndFencesRetiredSequences()
    {
        using var fixture = new BrokerDiskFixture();
        var ledger = OpenManagerLedger(fixture, out var authority);
        var now = DateTimeOffset.UtcNow;
        var early = ManagerUse(fixture.Binding, authority, 1, now);
        var held = ManagerUse(fixture.Binding, authority, 2, now);
        Assert.Equal(ManagerReplyKind.Known, ledger.SignalManager(new(early, Delivery: null), now).Outcome);
        Assert.Equal(ManagerReplyKind.Accepted, ledger.OfferManager(held, now).Outcome);
        Assert.True(ledger.TryBeginManagerEffect(held, now));

        for (var index = 3; index <= RemoteManagerProtocol.RecordLimit; index++)
            Assert.Equal(ManagerReplyKind.Known, ledger.SignalManager(new(ManagerUse(fixture.Binding, authority, index, now), null), now).Outcome);

        var later = now + RemoteManagerProtocol.Retention + TimeSpan.FromSeconds(1);
        var replacement = ManagerUse(fixture.Binding, authority, RemoteManagerProtocol.RecordLimit + 1, later);
        var reopened = fixture.Ledger();
        Assert.Equal(ManagerReplyKind.Accepted, reopened.OfferManager(replacement, later).Outcome);
        Assert.Equal(ManagerReplyKind.Fenced, reopened.OfferManager(early, later).Outcome);
        Assert.Equal(ManagerReplyKind.Refused, reopened.OfferManager(replacement with { Operation = early.Operation }, later).Outcome);
        Assert.Equal(ManagerEffect.Possible, reopened.ReconcileManager(held).Disposition?.Effect);
        Assert.Equal(ManagerReplyKind.Refused, reopened.OfferManager(ManagerUse(fixture.Binding, authority, replacement.Sequence + 1, later), later).Outcome);
        var records = Assert.IsType<ManagerOperationWindow>(fixture.Store.Read()?.Record.ManagerOperations);
        Assert.Equal(RemoteManagerProtocol.RecordLimit, records.SequenceFloor);
        Assert.Equal(2, records.Records.Length);
    }

    [Fact]
    public void ManagerOperationCanSustainHealthyTrafficAroundAnOlderUnresolvedUse()
    {
        using var fixture = new BrokerDiskFixture();
        var ledger = OpenManagerLedger(fixture, out var authority);
        var now = DateTimeOffset.UtcNow;
        var held = ManagerUse(fixture.Binding, authority, 1, now);
        var delayed = ManagerUse(fixture.Binding, authority, 2, now);
        Assert.Equal(ManagerReplyKind.Accepted, ledger.OfferManager(held, now).Outcome);
        Assert.True(ledger.TryBeginManagerEffect(held, now));

        var firstEvictable = ManagerUse(fixture.Binding, authority, 3, now);
        for (var sequence = 3; sequence < 3 + 2 * RemoteManagerProtocol.RecordLimit; sequence++)
        {
            var offer = ManagerUse(fixture.Binding, authority, sequence, now);
            Assert.Equal(ManagerReplyKind.Accepted, ledger.OfferManager(offer, now).Outcome);
            Assert.True(ledger.TryBeginManagerEffect(offer, now));
            Assert.True(ledger.FinishManagerBeforeIssue(offer, now));
            Assert.True(ledger.SignalManager(new(offer, ManagerDelivery.Delivered), now).Disposition?.IsSettled);
        }

        var reopened = fixture.Ledger();
        var committed = Assert.IsType<ManagerOperationWindow>(fixture.Open().Read()?.Record.ManagerOperations);
        Assert.Equal(RemoteManagerProtocol.RecordLimit, committed.Records.Length);
        Assert.True(committed.SequenceFloor >= firstEvictable.Sequence);
        Assert.Equal(ManagerReplyKind.Fenced, reopened.OfferManager(firstEvictable, now).Outcome);
        Assert.Equal(ManagerReplyKind.Fenced, reopened.OfferManager(delayed, now).Outcome);
        Assert.Equal(ManagerReplyKind.Fenced, reopened.SignalManager(new(delayed, null), now).Outcome);
        Assert.True(reopened.ReconcileManager(held).Disposition is { Effect: ManagerEffect.Possible, IsSettled: false });
        Assert.True(reopened.IsCurrentManagerDispatch(held, now));
        Assert.True(reopened.MarkManagerResponseEnd(held, now));
        Assert.Equal(ManagerReplyKind.Known, reopened.SignalManager(new(held, ManagerDelivery.Departed), now).Outcome);
        Assert.True(reopened.SettleManagerUse(held, new(VerifiedRetirement.Confirmed), now));
        Assert.True(fixture.Ledger().ReconcileManager(held).Disposition is { Retirement: ManagerRetirement.Retired, IsSettled: true });
    }

    [Fact]
    public void ManagerOperationSocketAndDispositionRetireUnderOneAnchorAdvance()
    {
        using var fixture = new BrokerDiskFixture();
        var ledger = OpenManagerLedger(fixture, out var authority);
        var now = DateTimeOffset.UtcNow;
        var offer = ManagerUse(fixture.Binding, authority, 1, now);
        var writer = Assert.IsType<Guid>(fixture.Store.Read()?.Record.ApplicationWriter);
        Assert.Equal(ManagerReplyKind.Accepted, ledger.OfferManager(offer, now).Outcome);
        Assert.True(ledger.TryBeginManagerEffect(offer, now));
        var invocation = new VerifiedInstanceInvocation(fixture.Binding.Route, offer.Operation,
            new("http://127.0.0.1/v1/chat/completions"), 1, writer);
        var use = StartUse(ledger, fixture.Binding, invocation);
        Assert.True(ledger.MarkManagerResponseEnd(offer, now));
        Assert.Equal(ManagerReplyKind.Known, ledger.SignalManager(new(offer, ManagerDelivery.Delivered), now).Outcome);
        var before = Assert.IsType<ServingBrokerSnapshot>(fixture.Store.Read());
        Assert.True(ledger.Retire(use, Terminal(use.Accepted!)));

        var after = Assert.IsType<ServingBrokerSnapshot>(fixture.Open().Read());
        Assert.Equal(before.Record.Revision + 1, after.Record.Revision);
        Assert.DoesNotContain(use, after.Record.Uses);
        Assert.True(fixture.Ledger().ReconcileManager(offer).Disposition is
            { Retirement: ManagerRetirement.Retired, Delivery: ManagerDelivery.Delivered, IsSettled: true });
    }

    [Fact]
    public void ManagerOperationKeepsUnadoptedProofThroughEvictionPressureAndReopen()
    {
        using var fixture = new BrokerDiskFixture();
        var ledger = OpenManagerLedger(fixture, out var authority);
        var now = DateTimeOffset.UtcNow;
        var protectedOffer = ManagerUse(fixture.Binding, authority, 1, now) with { RetainProofUntilAdopted = true };
        var proved = ledger.SignalManager(new(protectedOffer, null), now);
        var proof = Assert.IsType<ManagerDisposition>(proved.Disposition);
        Assert.True(proof is { IsSettled: true, Retirement: ManagerRetirement.NoUse, ProofAdopted: false });

        var horizon = now + RemoteManagerProtocol.Retention + TimeSpan.FromSeconds(1);
        for (var ordinal = 3; ordinal <= RemoteManagerProtocol.RecordLimit + 3; ordinal++)
        {
            var current = ManagerUse(fixture.Binding, authority, ordinal, horizon);
            Assert.Equal(ManagerReplyKind.Known, ledger.SignalManager(new(current, null), horizon).Outcome);
        }

        var reopened = fixture.Ledger();
        var hole = ManagerUse(fixture.Binding, authority, 2, horizon);
        Assert.Equal(ManagerReplyKind.Fenced, reopened.ReconcileManager(hole).Outcome);
        Assert.Equal(proved, reopened.ReconcileManager(protectedOffer));
        Assert.Equal(ManagerReplyKind.Conflict, reopened.SignalManager(new(protectedOffer, null,
            proof with { CancelRequested = false }), horizon).Outcome);
        Assert.Equal(proved, reopened.ReconcileManager(protectedOffer));
        var adopted = new ManagerOfferReply(ManagerReplyKind.Known, proof with { ProofAdopted = true });
        Assert.Equal(adopted, reopened.SignalManager(new(protectedOffer, null, proof), horizon));
        Assert.Equal(adopted, fixture.Ledger().SignalManager(new(protectedOffer, null, proof), horizon));
        var next = ManagerUse(fixture.Binding, authority, RemoteManagerProtocol.RecordLimit + 4, horizon);
        Assert.Equal(ManagerReplyKind.Known, reopened.SignalManager(new(next, null), horizon).Outcome);
        Assert.Equal(ManagerReplyKind.Fenced, fixture.Ledger().ReconcileManager(protectedOffer).Outcome);
    }

    [Theory]
    [InlineData((int)ManagerReplyKind.Fenced, false, (int)VerifiedRetirement.Unconfirmed)]
    [InlineData((int)ManagerReplyKind.Fenced, true, (int)VerifiedRetirement.Unconfirmed)]
    [InlineData((int)ManagerReplyKind.Refused, true, (int)VerifiedRetirement.Unconfirmed)]
    [InlineData((int)ManagerReplyKind.Known, true, (int)VerifiedRetirement.Confirmed)]
    public async Task ManagerOperationRequiresSuccessfulExactPhysicalRetirement(int outcome, bool includeRetirement, int expected)
    {
        using var fixture = new BrokerDiskFixture();
        _ = OpenManagerLedger(fixture, out var authority);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        using var manager = ManagerCertificate("unproved-manager");
        using var router = ManagerCertificate("unproved-router");
        var pin = manager.GetCertHashString(HashAlgorithmName.SHA256);
        var service = new ManagerRetirementHeaders(authority, (ManagerReplyKind)outcome, includeRetirement);
        var options = new ManagerServingSettings(authority, "127.0.0.1", Port: 0, router.GetCertHashString(HashAlgorithmName.SHA256));
        await using var app = ManagerTransportServer.Build(options, manager, service);
        await app.StartAsync(deadline.Token);
        var addresses = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>();
        using var client = new AuthenticatedRemoteHostClient(new(Assert.Single(Assert.IsAssignableFrom<IServerAddressesFeature>(addresses).Addresses)),
            pin, authority, router);
        var recipe = ManagerUse(fixture.Binding, authority, 1, DateTimeOffset.UtcNow).Recipe;
        var bytes = System.Text.Encoding.UTF8.GetBytes($$"""{"model":"{{recipe.Model}}","messages":[]}""");
        var credential = VerifiedDispatchCredential.Capture(new EngineDefinition { Name = recipe.Engine, Endpoint = recipe.Endpoint }, null, 1);
        var envelope = VerifiedDispatchEnvelope.Freeze(recipe, fixture.Binding.Route, Guid.NewGuid(), recipe.Endpoint, recipe.Model, bytes, credential);
        var ticket = new RouterTicket("floor-hole", "fixture", recipe.Model, DateTimeOffset.UtcNow);
        var submitted = client.Dispatch(recipe, envelope, ticket, deadline.Token);
        try
        {
            using var response = await submitted.Primary.WaitAsync(deadline.Token);
            Assert.True(response.IsSuccessStatusCode);
            Assert.Equal("{}", await response.Content.ReadAsStringAsync(deadline.Token));
        }
        finally { submitted.EndBorrow(); }
        Assert.Equal((VerifiedRetirement)expected, (await submitted.Terminal.WaitAsync(deadline.Token)).Retirement);
    }

    private sealed class ManagerRetirementHeaders(ManagerAuthorityBinding authority, ManagerReplyKind outcome,
        bool includeRetirement) : IManagerOperationService
    {
        public ValueTask<ManagerRouteInventory?> ReadInventoryAsync(CancellationToken token) =>
            ValueTask.FromResult<ManagerRouteInventory?>(new(authority, 128, 128, null, null, 0, 0, 0, 0));

        public ManagerOfferReply ReadDisposition(ManagerOffer offer) => new(outcome, includeRetirement
            ? new(offer, ManagerEffect.Ended, ManagerDelivery.Delivered, ManagerRetirement.Retired, false, null, DateTimeOffset.UtcNow)
            : null);
        public ManagerOfferReply Signal(ManagerSignal signal, bool authenticatedProof = false) => ReadDisposition(signal.Offer);
        public ManagerOfferReply AcceptActivation(ManagerOffer offer) => new(ManagerReplyKind.Fenced);

        public async Task<ManagerOfferReply> DispatchAsync(ManagerOffer offer, ReadOnlyMemory<byte> body,
            Func<HttpResponseMessage, CancellationToken, Task> copyResponse,
            Func<CancellationToken, Task> endResponse, CancellationToken transportToken)
        {
            using var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{}") };
            await copyResponse(response, transportToken);
            await endResponse(transportToken);
            return new(ManagerReplyKind.Fenced);
        }
    }

    [Fact]
    public async Task ManagerOperationRecoveryWireAuthenticatesBeforeReadingTheOriginalDisposition()
    {
        using var fixture = new BrokerDiskFixture();
        var ledger = OpenManagerLedger(fixture, out var authority);
        using var time = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        var now = DateTimeOffset.UtcNow;
        var body = "original"u8.ToArray();
        var offer = ManagerUse(fixture.Binding, authority, 1, now) with
        {
            BodyLength = body.Length,
            BodyDigest = Convert.ToHexString(SHA256.HashData(body)),
        };
        Assert.Equal(ManagerReplyKind.Accepted, ledger.OfferManager(offer, now).Outcome);
        Assert.True(ledger.TryBeginManagerEffect(offer, now));
        var anchored = Assert.IsType<ServingBrokerSnapshot>(fixture.Store.Read());

        using var serverCertificate = ManagerCertificate("manager");
        using var routerCertificate = ManagerCertificate("router");
        using var foreignCertificate = ManagerCertificate("foreign");
        var pin = serverCertificate.GetCertHashString(HashAlgorithmName.SHA256);
        var settings = new ManagerServingSettings(authority, "127.0.0.1", Port: 0,
            routerCertificate.GetCertHashString(HashAlgorithmName.SHA256));
        await using var app = ManagerTransportServer.Build(settings, serverCertificate, new RecoveringManager(authority, fixture.Ledger()));
        await app.StartAsync(time.Token);
        var addresses = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>();
        var endpoint = new Uri(Assert.Single(Assert.IsAssignableFrom<IServerAddressesFeature>(addresses).Addresses));
        using var client = new AuthenticatedRemoteHostClient(endpoint, pin, authority, routerCertificate);
        var inventory = await client.ReadInventoryAsync(time.Token);
        Assert.True(inventory is { Authority: { } bound, AcceptingOperations: false, Route: null } && bound == authority);
        var reconciled = await client.ReconcileAsync(offer, time.Token);
        Assert.True(reconciled is { Outcome: ManagerReplyKind.Known, Disposition.Effect: ManagerEffect.Possible });
        Assert.Equal(new ManagerOfferReply(ManagerReplyKind.Refused), await ManagerDispatchWireFixture.OfferAsync(
            endpoint, pin, routerCertificate, offer, "Original"u8.ToArray(), time.Token));
        Assert.Equal(reconciled, await ManagerDispatchWireFixture.OfferAsync(endpoint, pin, routerCertificate, offer, body, time.Token));
        Assert.Null(await client.ActivateAsync(offer.Recipe, ticket: null, request: null, time.Token));
        Assert.Equal(anchored.Digest, fixture.Store.Read()?.Digest);

        using var foreign = new AuthenticatedRemoteHostClient(endpoint, pin, authority, foreignCertificate);
        Assert.Null(await foreign.ReconcileAsync(offer, time.Token));
        using var wrongPin = new AuthenticatedRemoteHostClient(endpoint, new string('A', 64), authority, routerCertificate);
        Assert.Null(await wrongPin.ReadInventoryAsync(time.Token));
    }

    [Fact(Timeout = 35_000)]
    public async Task ManagerOperationFirstInferenceHeadersCanOutlastTheUploadBudget()
    {
        using var fixture = new BrokerDiskFixture();
        var ledger = OpenManagerLedger(fixture, out var authority);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        using var serverCertificate = ManagerCertificate("prefill-manager");
        using var routerCertificate = ManagerCertificate("prefill-router");
        var service = new HeldManagerHeaders(ledger, authority);
        var settings = new ManagerServingSettings(authority, "127.0.0.1", Port: 0,
            routerCertificate.GetCertHashString(HashAlgorithmName.SHA256));
        await using var app = ManagerTransportServer.Build(settings, serverCertificate, service);
        await app.StartAsync(deadline.Token);
        var addresses = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>();
        var endpoint = new Uri(Assert.Single(Assert.IsAssignableFrom<IServerAddressesFeature>(addresses).Addresses));
        using var client = new AuthenticatedRemoteHostClient(endpoint, serverCertificate.GetCertHashString(HashAlgorithmName.SHA256),
            authority, routerCertificate);
        var recipe = ManagerUse(fixture.Binding, authority, 1, DateTimeOffset.UtcNow).Recipe;
        var body = System.Text.Encoding.UTF8.GetBytes($$"""{"model":"{{recipe.Model}}","messages":[]}""");
        var credential = VerifiedDispatchCredential.Capture(new EngineDefinition { Name = recipe.Engine, Endpoint = recipe.Endpoint }, null, 1);
        var envelope = VerifiedDispatchEnvelope.Freeze(recipe, fixture.Binding.Route, Guid.NewGuid(), recipe.Endpoint, recipe.Model,
            body, credential);
        var ticket = new RouterTicket("held-prefill", "prefill", recipe.Model, DateTimeOffset.UtcNow);
        var operation = client.Dispatch(recipe, envelope, ticket, deadline.Token);
        try
        {
            var accepted = await service.Uploaded.Task.WaitAsync(deadline.Token);
            Assert.Equal(ticket.Id, accepted.Ticket);
            Assert.Equal(envelope.Body.Length, accepted.BodyLength);
            // The old client ended this already uploaded inference after its ten-second
            // metadata budget. Keep the headers gated across that boundary.
            await Task.Delay(TimeSpan.FromSeconds(11), deadline.Token);
            Assert.False(operation.Primary.IsCompleted);
            service.ReleaseHeaders.TrySetResult();
            var response = await operation.Primary.WaitAsync(deadline.Token);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Equal("{}", await response.Content.ReadAsStringAsync(deadline.Token));
            ticket.CompletionTcs.TrySetResult("{}"u8.ToArray());
        }
        finally
        {
            service.ReleaseHeaders.TrySetResult();
            operation.EndBorrow();
        }
        Assert.Equal(VerifiedRetirement.Confirmed, (await operation.Terminal.WaitAsync(deadline.Token)).Retirement);
    }

    [Theory(Timeout = 20_000)]
    [InlineData(90_000, null, 90_000)]
    [InlineData(600_000, null, 600_000)]
    [InlineData(600_000, 75_000, 75_000)]
    [InlineData(null, null, 120_000)]
    public async Task ManagedOperationDeadlineUsesEachAuthenticatedHostAndKeepsAShorterOriginalCutoff(
        int? advertised, int? callerBudget, int expected)
    {
        using var fixture = new BrokerDiskFixture();
        var ledger = OpenManagerLedger(fixture, out var authority, advertised ?? 300_000);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        using var managerKey = ManagerCertificate("operation-deadline-manager");
        using var routerKey = ManagerCertificate("operation-deadline-router");
        var service = new HeldManagerHeaders(ledger, authority, advertised);
        var options = new ManagerServingSettings(authority, "127.0.0.1", 0, routerKey.GetCertHashString(HashAlgorithmName.SHA256));
        await using var app = ManagerTransportServer.Build(options, managerKey, service);
        await app.StartAsync(deadline.Token);
        var origin = ManagerAddress(app.Services);
        var pin = managerKey.GetCertHashString(HashAlgorithmName.SHA256);
        var issued = DateTimeOffset.UtcNow;
        using var client = new AuthenticatedRemoteHostClient(origin, pin, authority, routerKey, clock: new DeadlineClock(issued));
        var inventory = Assert.IsType<ManagerRouteInventory>(await client.ReadInventoryAsync(deadline.Token));
        Assert.Equal(advertised, inventory.ManagedOperationTimeoutMs);
        using var legacyHandler = new SocketsHttpHandler
        {
            SslOptions = new()
            {
                ClientCertificates = [routerKey],
                RemoteCertificateValidationCallback = (_, leaf, _, _) => leaf?.GetCertHashString(HashAlgorithmName.SHA256) == pin,
            },
        };
        using var legacy = new HttpClient(legacyHandler, disposeHandler: false) { BaseAddress = origin };
        using var legacyReply = await legacy.GetAsync(ManagerTransportServer.Prefix + "/inventory", deadline.Token);
        legacyReply.EnsureSuccessStatusCode();
        var legacyBytes = await legacyReply.Content.ReadAsByteArrayAsync(deadline.Token);
        Assert.DoesNotContain("ManagedOperationTimeoutMs", System.Text.Encoding.UTF8.GetString(legacyBytes));

        var recipe = ManagerUse(fixture.Binding, authority, 1, issued).Recipe;
        var originalCutoff = callerBudget is { } caller ? issued.AddMilliseconds(caller) : (DateTimeOffset?)null;
        var ticket = new RouterTicket("host-deadline", "fixture", recipe.Model, issued) { WriterDeadline = originalCutoff };
        Assert.Null(await client.ActivateAsync(recipe, ticket, request: null, deadline.Token));
        var activation = await service.Activation.Task.WaitAsync(deadline.Token);
        AssertOffer(activation, ManagerOfferKind.Activate);

        var body = System.Text.Encoding.UTF8.GetBytes($$"""{"model":"{{recipe.Model}}","messages":[]}""");
        var credential = VerifiedDispatchCredential.Capture(new EngineDefinition { Name = recipe.Engine, Endpoint = recipe.Endpoint }, null, 1);
        var envelope = VerifiedDispatchEnvelope.Freeze(recipe, fixture.Binding.Route, Guid.NewGuid(), recipe.Endpoint, recipe.Model,
            body, credential);
        var operation = client.Dispatch(recipe, envelope, ticket, deadline.Token);
        try
        {
            var dispatch = await service.Uploaded.Task.WaitAsync(deadline.Token);
            AssertOffer(dispatch, ManagerOfferKind.Dispatch);
            Assert.NotEqual(activation.Operation, dispatch.Operation);
            Assert.False(operation.Primary.IsCompleted);
            service.ReleaseHeaders.TrySetResult();
            var response = await operation.Primary.WaitAsync(deadline.Token);
            Assert.Equal("{}", await response.Content.ReadAsStringAsync(deadline.Token));
            ticket.CompletionTcs.TrySetResult("{}"u8.ToArray());
        }
        finally
        {
            service.ReleaseHeaders.TrySetResult();
            operation.EndBorrow();
        }
        Assert.Equal(VerifiedRetirement.Confirmed, (await operation.Terminal.WaitAsync(deadline.Token)).Retirement);

        void AssertOffer(ManagerOffer offer, ManagerOfferKind kind)
        {
            Assert.Equal(kind, offer.Kind);
            Assert.Equal(authority, offer.Authority);
            Assert.Equal(ticket.Id, offer.Ticket);
            Assert.Equal(issued.AddMilliseconds(expected), offer.Deadline);
            Assert.Equal(advertised is { } ms ? new ManagedOperationDeadline(issued, ms) : null, offer.HostDeadline);
        }
    }

    private sealed class DeadlineClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    private sealed class HeldManagerHeaders(ServingBrokerLedger ledger, ManagerAuthorityBinding authority, int? advertised = null) : IManagerOperationService
    {
        internal TaskCompletionSource<ManagerOffer> Uploaded { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource ReleaseHeaders { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal TaskCompletionSource<ManagerOffer> Activation { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public ValueTask<ManagerRouteInventory?> ReadInventoryAsync(CancellationToken token) =>
            ValueTask.FromResult<ManagerRouteInventory?>(new(authority, 0, 0, null, null, 0, 0, 0, 0,
                ManagedOperationTimeoutMs: advertised));
        public ManagerOfferReply ReadDisposition(ManagerOffer offer) => ledger.ReconcileManager(offer);
        public ManagerOfferReply AcceptActivation(ManagerOffer offer)
        {
            Activation.TrySetResult(offer);
            return new(ManagerReplyKind.Refused);
        }

        public ManagerOfferReply Signal(ManagerSignal signal, bool authenticatedProof = false)
        {
            var now = DateTimeOffset.UtcNow;
            _ = ledger.SignalManager(signal, now);
            _ = ledger.SettleManagerUse(signal.Offer, new(VerifiedRetirement.Confirmed), now);
            return ledger.ReconcileManager(signal.Offer);
        }

        public async Task<ManagerOfferReply> DispatchAsync(ManagerOffer offer, ReadOnlyMemory<byte> body,
            Func<HttpResponseMessage, CancellationToken, Task> copyResponse, Func<CancellationToken, Task> endResponse,
            CancellationToken transportToken)
        {
            var now = DateTimeOffset.UtcNow;
            Assert.Equal(ManagerReplyKind.Accepted, ledger.OfferManager(offer, now).Outcome);
            Assert.True(ledger.TryBeginManagerEffect(offer, now));
            Uploaded.TrySetResult(offer);
            await ReleaseHeaders.Task.WaitAsync(transportToken);
            using var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{}") };
            await copyResponse(response, transportToken);
            Assert.True(ledger.MarkManagerResponseEnd(offer, DateTimeOffset.UtcNow));
            await endResponse(transportToken);
            return ledger.ReconcileManager(offer);
        }
    }

    private static X509Certificate2 ManagerCertificate(string name)
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        return new CertificateRequest("CN=" + name, key, HashAlgorithmName.SHA256)
            .CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddMinutes(10));
    }

    private static ServingBrokerLedger OpenManagerLedger(BrokerDiskFixture fixture, out ManagerAuthorityBinding authority,
        int timeout = ManagedOperationDeadline.DefaultMilliseconds)
    {
        var ledger = fixture.Ledger(timeout);
        Assert.NotNull(ledger.BeginInitialProof(fixture.Binding, observedOpen: false));
        OpenProbed(ledger, fixture.Binding);
        var route = fixture.Binding.Route;
        authority = new(Guid.NewGuid(), route.HostGroup, route.EnrollmentGeneration, Guid.NewGuid());
        Assert.True(ledger.BindManager(authority));
        return ledger;
    }

    private static ManagerOffer ManagerUse(ServingBrokerBinding binding, ManagerAuthorityBinding authority, long sequence, DateTimeOffset now)
    {
        var plan = binding.Applied.State.AppliedLaunch!.Plan;
        return new(authority, RemoteManagerProtocol.OperationFor(authority, sequence), sequence, "ticket", ManagerOfferKind.Dispatch,
            new(plan.Engine, plan.Model, plan.Tier!, plan.Digest(), new("http://127.0.0.1/v1")), binding.Route,
            CredentialEpoch: 1, BodyLength: 1, new string('D', 64), now.AddMinutes(1));
    }
}

internal static class ManagerDispatchWireFixture
{
    internal static async Task<ManagerOfferReply> OfferAsync(Uri endpoint, string pin, X509Certificate2 certificate,
        ManagerOffer offer, byte[] body, CancellationToken ct)
    {
        using var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseProxy = false,
            SslOptions = new()
            {
                ClientCertificates = [certificate],
                RemoteCertificateValidationCallback = (_, leaf, _, _) => leaf is not null &&
                    leaf.GetCertHashString(HashAlgorithmName.SHA256) == pin,
            },
        };
        using var http = new HttpClient(handler, disposeHandler: false) { BaseAddress = endpoint };
        using var packet = new MemoryStream();
        await BoundedJsonFrame.WriteAsync(packet, offer, RemoteManagerJson.Default.ManagerOffer, RemoteManagerProtocol.MaximumMetadata, ct);
        await packet.WriteAsync(body, ct);
        using var content = new ByteArrayContent(packet.ToArray());
        using var response = await http.PostAsync(ManagerTransportServer.Prefix + "/dispatch", content, ct);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("disposition", Assert.Single(response.Headers.GetValues(ManagerTransportServer.ResponseMarker)));
        using var returned = await response.Content.ReadAsStreamAsync(ct);
        return await BoundedJsonFrame.ReadAsync(returned, RemoteManagerJson.Default.ManagerOfferReply,
            RemoteManagerProtocol.MaximumMetadata, ct);
    }
}
