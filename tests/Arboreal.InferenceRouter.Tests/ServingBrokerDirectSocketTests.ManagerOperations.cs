using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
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
        Assert.Equal(1, records.SequenceFloor);
        Assert.Equal(RemoteManagerProtocol.RecordLimit, records.Records.Length);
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
    public async Task ManagerOperationRecoveryWireAuthenticatesBeforeReadingTheOriginalDisposition()
    {
        using var fixture = new BrokerDiskFixture();
        var ledger = OpenManagerLedger(fixture, out var authority);
        using var time = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        var now = DateTimeOffset.UtcNow;
        var offer = ManagerUse(fixture.Binding, authority, 1, now);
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
        Assert.Null(await client.ActivateAsync(offer.Recipe, ticket: null, request: null, time.Token));
        Assert.Equal(anchored.Digest, fixture.Store.Read()?.Digest);

        using var foreign = new AuthenticatedRemoteHostClient(endpoint, pin, authority, foreignCertificate);
        Assert.Null(await foreign.ReconcileAsync(offer, time.Token));
        using var wrongPin = new AuthenticatedRemoteHostClient(endpoint, new string('A', 64), authority, routerCertificate);
        Assert.Null(await wrongPin.ReadInventoryAsync(time.Token));
    }

    private static X509Certificate2 ManagerCertificate(string name)
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        return new CertificateRequest("CN=" + name, key, HashAlgorithmName.SHA256)
            .CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddMinutes(10));
    }

    private static ServingBrokerLedger OpenManagerLedger(BrokerDiskFixture fixture, out ManagerAuthorityBinding authority)
    {
        var ledger = fixture.Ledger();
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
