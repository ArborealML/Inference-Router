using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using Arboreal.InferenceRouter.Lifecycle;
using Arboreal.InferenceRouter.Server;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;

namespace Arboreal.InferenceRouter.Tests;

public sealed partial class ServingBrokerDirectSocketTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WriterJournalCompletesLostAdoptionAfterManagerTlsKeyRotation(bool reopenWriter)
    {
        using var storage = new WriterJournalDisk();
        using var broker = new BrokerDiskFixture();
        using var managerKey = ManagerCertificate("compaction-manager");
        using var renewedManagerKey = ManagerCertificate("compaction-manager-rotated");
        using var adoptionKey = ManagerCertificate("compaction-adoption");
        using var writerKey = ManagerCertificate("compaction-writer");
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = deadline.Token;
        var ledger = broker.Ledger();
        var route = broker.Binding.Route;
        var authority = new ManagerAuthorityBinding(Guid.NewGuid(), route.HostGroup, route.EnrollmentGeneration, storage.Writer);
        var signerPin = ManagerProofAuthentication.KeyDigest(adoptionKey);
        var signer = ManagerProofAuthentication.Open(adoptionKey, broker.Epoch, signerPin);
        Assert.True(ledger.BindManager(authority, signerPin));
        var managerPin = managerKey.GetCertHashString(HashAlgorithmName.SHA256);
        var settings = new ManagerServingSettings(authority, "127.0.0.1", 0, writerKey.GetCertHashString(HashAlgorithmName.SHA256), signerPin);
        await using var app = ManagerTransportServer.Build(settings, managerKey, new AdoptionManager(ledger), signer);
        await app.StartAsync(ct);
        using var client = new AuthenticatedRemoteHostClient(ManagerAddress(app.Services), managerPin, authority, writerKey);

        var live = storage.Open(1);
        var first = Accept(live, 1);
        var now = DateTimeOffset.UtcNow;
        var expected = ManagerUse(broker.Binding, authority, 1, now) with { Ticket = first.Id, RetainProofUntilAdopted = true };
        Assert.True(live.Select(first.Id, expected.Recipe.Engine, now));
        var offer = Assert.IsType<ManagerOffer>(live.PrepareManagerUse(first.Id, authority, 0, ManagerOfferKind.Dispatch, _ => expected));
        var proved = Assert.IsType<ManagerOfferReply>(await client.SignalAsync(new(offer, null), ct));
        Assert.Equal(ManagerReplyKind.Known, proved.Outcome);
        var proof = Assert.IsType<ManagerDisposition>(proved.Disposition);
        Assert.NotNull(proof.Seal);
        Assert.False(ManagerProofAuthentication.Open(adoptionKey, Guid.NewGuid(), signerPin).Verifies(proof));
        Assert.False(live.ConfirmCompactedAdoption(offer, proof with { ProofAdopted = true }));
        Assert.True(live.Adopt(offer, proof));
        Assert.True(live.Finish(first.Id, TicketState.Failed, "cancelled", now));
        for (var sequence = 2; sequence <= WriterRequestJournal.RecordLimit; sequence++)
        {
            var original = Accept(live, sequence);
            Assert.True(live.Select(original.Id, "raw", now));
            Assert.True(live.PrepareDirectUse(original.Id, new("raw", new("http://127.0.0.1:1234/v1/completions"), 2, new string('D', 64))));
            Assert.True(live.Finish(original.Id, TicketState.Failed, "cancelled", now));
        }
        Assert.False(live.Accept(WriterJournalDisk.Ticket(WriterRequestJournal.RecordLimit + 1)));

        // The manager commits and transmits the ACK, but the writer is interrupted
        // before committing it. Its on-disk exact settlement still has the first seal.
        var oldAck = await client.SignalAsync(new(offer, null, proof), ct);
        Assert.True(oldAck is { Outcome: ManagerReplyKind.Known, Disposition.ProofAdopted: true });
        Assert.True(live.Read().Tickets[0].Dispatch is { Acknowledged: false });
        var later = now + RemoteManagerProtocol.Retention + TimeSpan.FromSeconds(1);
        for (var sequence = 3; sequence <= RemoteManagerProtocol.RecordLimit + 3; sequence++)
            Assert.Equal(ManagerReplyKind.Known, ledger.SignalManager(new(ManagerUse(broker.Binding, authority, sequence, later), null), later).Outcome);
        await app.StopAsync(ct);
        var reopenedLedger = broker.Ledger();
        var renewedManagerPin = renewedManagerKey.GetCertHashString(HashAlgorithmName.SHA256);
        Assert.NotEqual(managerPin, renewedManagerPin);
        Assert.True(reopenedLedger.BindManager(authority, signerPin));
        Assert.False(reopenedLedger.BindManager(authority));
        Assert.False(reopenedLedger.BindManager(authority, ManagerProofAuthentication.KeyDigest(renewedManagerKey)));
        Assert.True(reopenedLedger.MatchesManagerSigner(authority, signerPin));
        await using var rotated = ManagerTransportServer.Build(settings, renewedManagerKey, new AdoptionManager(reopenedLedger), signer);
        await rotated.StartAsync(ct);
        var rotatedEndpoint = ManagerAddress(rotated.Services);
        using var oldTls = new AuthenticatedRemoteHostClient(rotatedEndpoint, managerPin, authority, writerKey);
        Assert.Null(await oldTls.ReconcileAsync(offer, ct));
        using var current = new AuthenticatedRemoteHostClient(rotatedEndpoint, renewedManagerPin, authority, writerKey, signerPin);
        Assert.Equal(ManagerReplyKind.Fenced, (await current.ReconcileAsync(offer, ct))?.Outcome);
        Assert.Equal(ManagerReplyKind.Fenced, (await current.SignalAsync(new(offer, null, proof with { Seal = null }), ct))?.Outcome);
        var hole = ManagerUse(broker.Binding, authority, 2, now) with { RetainProofUntilAdopted = true };
        var forged = proof with { Offer = hole };
        Assert.Equal(ManagerReplyKind.Refused, (await current.SignalAsync(new(hole, null, forged), ct))?.Outcome);
        var aboveFloor = ManagerUse(broker.Binding, authority, RemoteManagerProtocol.RecordLimit + 4, now) with { RetainProofUntilAdopted = true };
        Assert.Equal(ManagerReplyKind.Unknown, (await current.SignalAsync(new(aboveFloor, null,
            proof with { Offer = aboveFloor, Seal = null }), ct))?.Outcome);
        var compacted = Assert.IsType<ManagerOfferReply>(await current.SignalAsync(new(offer, null, proof), ct));
        Assert.Equal(new(ManagerReplyKind.AdoptionCompacted, proof with { ProofAdopted = true }), compacted);
        Assert.Equal(compacted, new RecoveringManager(authority, broker.Ledger()).Signal(new(offer, null, proof), authenticatedProof: true));

        var replacement = reopenWriter ? storage.Open(2) : live;
        var next = WriterJournalDisk.Ticket(replacement.TicketFloor + WriterRequestJournal.RecordLimit + 1);
        Assert.False(replacement.Accept(next));
        Assert.False(replacement.ConfirmCompactedAdoption(offer, proof with
        {
            ProofAdopted = true, Seal = proof.Seal with { Signature = "different" },
        }));
        current.AttachWriterJournal(replacement);
        var changed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var reconcile = current.ReconcileWriterAsync(() => changed.TrySetResult());
        try { await changed.Task.WaitAsync(ct); }
        finally
        {
            current.Stop();
            await reconcile;
        }
        Assert.True(replacement.Read().Tickets[0].Dispatch is { Acknowledged: true });
        Assert.True(replacement.Accept(next));
        Assert.DoesNotContain(replacement.Read().Tickets, candidate => candidate.Id == first.Id);
    }

    private static Uri ManagerAddress(IServiceProvider services)
    {
        var addresses = services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>();
        return new(Assert.Single(Assert.IsAssignableFrom<IServerAddressesFeature>(addresses).Addresses));
    }

    [Fact]
    public async Task ManagerOperationDelegationFencesAnOldOfferAtTheFinalAuthorization()
    {
        using var broker = new BrokerDiskFixture();
        using var delegationKey = ManagerCertificate("managed-delegation");
        using var ct = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var authority = new ManagerAuthorityBinding(Guid.NewGuid(), broker.Binding.Route.HostGroup,
            broker.Binding.Route.EnrollmentGeneration, Guid.NewGuid());
        var commercial = Guid.NewGuid();
        var delegation = new ManagerDelegationAuthority(commercial, ManagerProofAuthentication.KeyDigest(delegationKey));
        var settings = new ManagerServingSettings(authority, "127.0.0.1", 1, new string('A', 64), new string('B', 64), delegation);
        var now = DateTimeOffset.UtcNow;
        var ledger = broker.Ledger();
        var gate = new ManagerWriterGate(settings, delegationKey, ledger);
        Assert.True(ledger.BindManager(authority, settings.AdoptionSignerSha256, delegation));
        Assert.False(ledger.BindManager(authority, settings.AdoptionSignerSha256));
        var old = Signed(1);
        var next = Signed(2);
        Assert.Null(gate.Install(old with { Signature = new string('A', 88) }));
        Assert.Equal(old.Grant, gate.Install(old));
        var offer = ManagerUse(broker.Binding, authority, 1, now) with
        {
            Kind = ManagerOfferKind.Activate, Route = null, RetainProofUntilAdopted = true,
            Authorization = new(old.Grant.Incarnation, Guid.NewGuid(), "owner", Guid.NewGuid().ToString("N"), 1, new string('C', 64)),
        };
        Assert.Equal(ManagerReplyKind.Accepted, ledger.OfferManager(offer, now).Outcome);
        Assert.True(ledger.TryBeginManagerEffect(offer, now));
        var checkedOut = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finishCheckout = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var claimed = new object();
        var oldAttempt = CompleteFirstEffectAsync();
        await checkedOut.Task.WaitAsync(ct.Token);
        broker.Head.LoseNextReply = true;
        broker.Head.LoseReadbackOnCommit = true;
        Assert.Null(gate.Install(next));
        Assert.Null(gate.Current);
        finishCheckout.SetResult();
        Assert.Null(await oldAttempt.WaitAsync(ct.Token));
        Assert.False(ct.IsCancellationRequested);
        broker.Head.LoseReadback = false;
        Assert.Equal(next.Grant, gate.Install(next));
        Assert.Null(gate.Install(old));
        Assert.Equal(next.Grant.Incarnation, new ManagerWriterGate(settings, delegationKey, broker.Ledger()).Current);
        Assert.Null(gate.TryAuthorize(offer, () => claimed));
        var freshId = RemoteManagerProtocol.OperationFor(authority, 9);
        var fresh = offer with { Operation = freshId, Sequence = 9 };
        Assert.Equal(ManagerReplyKind.Fenced, ledger.OfferManager(fresh, now).Outcome);
        Assert.Equal(ManagerReplyKind.Fenced, ledger.SignalManager(new(fresh, null, CurrentWriter: old.Grant.Incarnation), now).Outcome);
        Assert.Equal(ManagerReplyKind.Known, ledger.ReconcileManager(offer).Outcome);
        var positive = fresh with { Authorization = fresh.Authorization with { Writer = next.Grant.Incarnation } };
        Assert.Same(claimed, gate.TryAuthorize(positive, () => claimed));
        var settled = ledger.SignalManager(new(fresh, null, CurrentWriter: next.Grant.Incarnation), now);
        Assert.Equal(ManagerReplyKind.Known, settled.Outcome);
        Assert.Equal(ManagerRetirement.NoUse, settled.Disposition?.Retirement);
        Assert.Equal(fresh, settled.Disposition?.Offer);

        async Task<object?> CompleteFirstEffectAsync()
        {
            Assert.True(gate.Allows(offer));
            checkedOut.SetResult();
            await finishCheckout.Task.WaitAsync(ct.Token);
            return gate.TryAuthorize(offer, () => claimed);
        }

        SignedManagerWriterGrant Signed(long epoch)
        {
            using var key = delegationKey.GetECDsaPrivateKey()!;
            var grant = new ManagerWriterGrant(authority, new(epoch, ManagerWriterIncarnation.IngressFor(authority.Writer, epoch),
                commercial, Guid.NewGuid(), new string('D', 64)), settings.RouterLeafSha256, now.AddSeconds(-1), now.AddMinutes(1));
            return new(grant, Convert.ToBase64String(key.SignHash(ManagerWriterGate.Digest(grant))));
        }
    }

    [Theory]
    [InlineData(false, null)]
    [InlineData(true, null)]
    [InlineData(false, "bound-variant")]
    [InlineData(true, "bound-variant")]
    public void WriterJournalRecoversCommercialPointerAgainstTheExactAccount(bool mayHaveArmed, string? variant)
    {
        using var storage = new WriterJournalDisk();
        var domain = Guid.NewGuid();
        var journal = storage.Open(1, commercialDomain: domain, commercialRecovery: _ => WriterCommercialDisposition.Pending);
        var ticket = Accept(journal, 1);
        var attempt = new WriterCommercialUse(domain, Guid.NewGuid(), Guid.NewGuid(), ticket.Id, "account", "provider",
            new string('a', 64), 1, 10, new string('b', 64), ModelVariant: variant);
        Assert.True(journal.PrepareCommercialUse(attempt));
        Assert.False(journal.ConfirmsCommercialUse(attempt));
        Assert.False(journal.AllowsChoice(ticket.Id, "private", commercial: false));
        Assert.False(journal.AllowsChoice(ticket.Id, "another", commercial: true));
        Assert.True(journal.AllowsChoice(ticket.Id, "provider", commercial: true, modelVariant: variant));
        Assert.False(journal.AllowsChoice(ticket.Id, "provider", commercial: true, modelVariant: "different-variant"));
        Assert.False(journal.Select(ticket.Id, "provider", DateTimeOffset.UtcNow, commercial: true, modelVariant: "different-variant"));
        if (mayHaveArmed)
        {
            Assert.True(journal.Select(ticket.Id, "provider", DateTimeOffset.UtcNow, commercial: true, modelVariant: variant));
            Assert.True(journal.ConfirmsCommercialUse(attempt));
            Assert.False(journal.ConfirmsCommercialUse(attempt with { ProjectionSha256 = new string('c', 64) }));
        }
        Assert.Throws<IOException>(() => storage.Open(2));
        Assert.Throws<IOException>(() => storage.Open(2, commercialDomain: domain, commercialRecovery: _ => WriterCommercialDisposition.Pending));
        var replacement = storage.Open(2, commercialDomain: domain, commercialRecovery: supplied =>
        {
            Assert.Equal(attempt, supplied);
            return mayHaveArmed ? WriterCommercialDisposition.AccountOwns : WriterCommercialDisposition.NoUse;
        });
        var original = Assert.Single(replacement.Read().Tickets);
        Assert.Equal(mayHaveArmed ? TicketState.Failed : TicketState.Cancelled, original.Terminal?.State);
        Assert.Equal(mayHaveArmed ? variant : null, original.ModelVariant);
        Assert.Equal(mayHaveArmed ? WriterCommercialDisposition.AccountOwns : null, original.Commercial?.Disposition);
        Assert.True(original.CanForget);
        Assert.False(replacement.ConfirmsCommercialUse(attempt));
    }

    [Fact]
    public async Task WriterJournalReportsTheBoundDestinationAfterNoUseAndRestart()
    {
        using var storage = new WriterJournalDisk();
        var domain = Guid.NewGuid();
        var journal = storage.Open(1, commercialDomain: domain, commercialRecovery: _ => WriterCommercialDisposition.Pending);
        var unselected = Accept(journal, 1);
        var privateTicket = Accept(journal, 2);
        var paid = Accept(journal, 3);
        var now = DateTimeOffset.UtcNow;
        var attempt = new WriterCommercialUse(domain, Guid.NewGuid(), Guid.NewGuid(), paid.Id, "account", "provider",
            new string('a', 64), 1, 10, new string('b', 64));
        Assert.True(journal.Select(privateTicket.Id, "private-engine", now));
        Assert.False(Assert.Single(journal.Read().Tickets, row => row.Id == privateTicket.Id).SelectedCommercial);
        Assert.True(journal.PrepareCommercialUse(attempt));
        Assert.False(journal.Select(paid.Id, "provider", now));
        Assert.False(journal.Select(paid.Id, "private-engine", now, commercial: true));
        Assert.True(journal.Select(paid.Id, "provider", now, commercial: true));
        Assert.True(journal.Finish(paid.Id, TicketState.Failed, "cancelled", now));
        journal.ResolveCommercialUse(attempt, WriterCommercialDisposition.NoUse);
        Assert.Null(Assert.Single(journal.Read().Tickets, row => row.Id == paid.Id).Commercial);

        await using var router = new RouterCore(new RouterConfig(), scheduler: null, events: null, TimeProvider.System,
            openWriterJournal: () => storage.Open(2, commercialDomain: domain, commercialRecovery: _ => WriterCommercialDisposition.Pending));
        Assert.Null(Read(unselected).DestinationTrust);
        Assert.Equal("private", Read(privateTicket).DestinationTrust);
        Assert.Equal("commercial", Read(paid).DestinationTrust);

        TicketSnapshot Read(RouterTicket ticket) => Assert.IsType<TicketSnapshot>(router.TryGetTicket(ticket.Id, ticket.OwnedPolicy!.Key));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WriterJournalReadsLiteralLegacyTrustUsingOnlyTheConfirmedRecord(bool mixed)
    {
        using var storage = new WriterJournalDisk();
        var domain = Guid.NewGuid();
        const string ownerGroup = "bef833caf4914a1fa0fb506fd3f3a2dd";
        var commercial = $$""","Commercial":{"Domain":"{{domain:D}}","Session":"12345678-0000-0000-0000-000000000001","Attempt":"12345678-0000-0000-0000-000000000002","Ticket":"t00000001-0000","Account":"account","Provider":"provider","ProjectionSha256":"{{new string('a', 64)}}","CredentialEpoch":1,"MaximumMicroUsd":10,"BindingStamp":"{{new string('b', 64)}}"}""";
        var direct = $$"""{"Engine":"legacy-private","Endpoint":"http://127.0.0.1:1234/v1/completions","BodyLength":2,"BodyDigest":"{{new string('C', 64)}}","Ended":true}""";
        var rows = mixed ? Row(1, "provider", "null", commercial) + ',' + Row(2, "provider", "null") + ',' + Row(3, "legacy-private", direct)
            : Row(1, "legacy-private", "null");
        var predecessor = storage.Head.Read(storage.Scope)!.Digest;
        var domainField = mixed ? $",\"CommercialDomain\":\"{domain:D}\"" : "";
        var payload = Encoding.UTF8.GetBytes($$"""{"Writer":"{{storage.Writer:D}}","Revision":1,"Predecessor":"{{predecessor}}","Epoch":1,"Ingress":"12345678-0000-0000-0000-000000000003","TicketCeiling":1000,"EventHead":{{(mixed ? 6 : 2)}},"Managers":[],"Tickets":[{{rows}}]{{domainField}}}""");
        var installed = storage.InstallLegacy(payload);
        var original = Assert.IsType<WriterJournalSnapshot>(JsonSerializer.Deserialize(payload, WriterJournalJson.Default.WriterJournalSnapshot));
        Assert.Equal(payload, JsonSerializer.SerializeToUtf8Bytes(original, WriterJournalJson.Default.WriterJournalSnapshot));
        Assert.Equal(installed.Digest, Convert.ToHexString(SHA256.HashData(payload)));
        Assert.True(original.IsValid(storage.Writer, installed.Revision));
        if (mixed) Assert.False((original.Tickets[0] with { SelectedCommercial = false }).IsValid(original));
        var reopened = storage.Open(2, commercialDomain: domain, commercialRecovery: use =>
        {
            Assert.Equal("t00000001-0000", use.Ticket);
            return WriterCommercialDisposition.NoUse;
        });
        Assert.Equal(installed.Digest, reopened.Read().Predecessor);
        await using var router = new RouterCore(new RouterConfig(), scheduler: null, events: null, TimeProvider.System, openWriterJournal: () => reopened);
        Check(1, mixed ? "commercial" : "private");
        if (mixed)
        {
            Check(2, null);
            Check(3, "private");
        }

        void Check(int number, string? trust)
        {
            var id = FormattableString.Invariant($"t0000000{number}-0000");
            Assert.Equal(trust, Assert.IsType<TicketSnapshot>(router.TryGetTicket(id, new("owner", ownerGroup))).DestinationTrust);
        }

        static string Row(int number, string engine, string direct, string suffix = "") => FormattableString.Invariant(
            $$"""{"Id":"t0000000{{number}}-0000","Group":{"Owner":"owner","Group":"{{ownerGroup}}"},"Thread":"thread","Model":"model","Created":"2026-01-01T00:00:00+00:00","Deadline":"2026-01-01T00:00:02+00:00","AcceptedEvent":{{(2 * number - 1)}},"SelectedEvent":{{(2 * number)}},"SelectedAt":"2026-01-01T00:00:01+00:00","Engine":"{{engine}}","Terminal":null,"Activation":null,"Dispatch":null,"Direct":{{direct}}{{suffix}}}""");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WriterJournalHidesUnconfirmedSelectionFromTheScopedTicket(bool refuse)
    {
        using var storage = new WriterJournalDisk();
        using var cutoff = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        var ct = cutoff.Token;
        var capture = new OwnedPrivatePolicyTests.Capture();
        await using var upstream = capture.Build();
        await upstream.StartAsync(ct);
        var endpoint = new Uri(upstream.Urls.Single() + "/v1");
        using var policy = await OwnedPolicyStore.OpenAsync(Path.Combine(storage.Scope.AuthorityDirectory, "fixture-policy"),
            new OwnedPrivatePolicyTests.Authority(), initialize: true, ct);
        const string model = "fixture-model";
        var config = new RouterConfig
        {
            OwnedPrivatePolicy = true, AutoSwitch = false, DefaultModel = model,
            Engines = new Dictionary<string, EngineDefinition>(StringComparer.Ordinal)
            {
                ["private"] = new() { Name = "private", Endpoint = endpoint, ModelsEndpoint = "/models",
                    Catalog = new Dictionary<string, EngineModelDefinition>(StringComparer.Ordinal) { [model] = new() { Name = model } } },
            },
        };
        var owned = new OwnedPrivatePolicy(policy, [new("private", endpoint, "/models", "/props", PrivateDestinationCapability.Chat)]);
        var rootScope = new VerifiedInferenceScope("owner", OwnedInferencePermission.Inference, newRootIntent: "root");
        var group = Assert.IsType<OwnedPolicyGroup>(await policy.ResolveAsync(rootScope, null, true, ct));
        var scope = new VerifiedInferenceScope("owner", OwnedInferencePermission.Inference, existingGroup: group.Group);
        var journal = storage.Open(1);
        var selectionRevision = journal.Read().Revision + 2;
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var allow = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        storage.Head.BeforeAdvance = next =>
        {
            if (next.Revision != selectionRevision) return;
            entered.SetResult();
            allow.Task.Wait(ct);
            storage.Head.RefuseNext = refuse;
        };
        await using var router = new RouterCore(config, scheduler: null, events: null, TimeProvider.System,
            ownedPolicy: owned, openWriterJournal: () => journal);
        router.Start();
        var ticket = await router.EnqueueOwnedHttpAsync(null, new() { Model = model,
            Body = """{"model":"fixture-model","messages":[{"role":"user","content":"fixture"}]}"""u8.ToArray(), Options = new() },
            new(group, scope, PrivateDestinationCapability.Chat), ct, new(false) { Deadline = DateTimeOffset.UtcNow.AddSeconds(10) });
        try
        {
            await entered.Task.WaitAsync(ct);
            Assert.Null(router.TryGetTicket(ticket.Id, new("other", group.Group)));
            var before = Read();
            Assert.Equal("Queued", before.State);
            Assert.Null(before.DestinationTrust);
            Assert.Null(before.Engine);
            Assert.Empty(capture.Inferences);
            Assert.DoesNotContain(journal.Events.Replay(0), evt => evt.Kind == "request.selected");
        }
        finally { allow.TrySetResult(); }
        if (refuse)
        {
            var failure = await Assert.ThrowsAsync<RouterRequestException>(() => ticket.CompletionTask.WaitAsync(ct));
            Assert.Equal(RouterCore.WriterAuthorityUnavailable, failure.Code);
            Assert.Null(Read().DestinationTrust);
            Assert.Null(Read().Engine);
            Assert.Empty(capture.Inferences);
            Assert.DoesNotContain(journal.Events.Replay(0), evt => evt.Kind == "request.selected");
            return;
        }
        await ticket.CompletionTask.WaitAsync(ct);
        Assert.Equal("private", Read().DestinationTrust);
        Assert.Equal("private", Read().Engine);
        Assert.Single(capture.Inferences);

        TicketSnapshot Read() => Assert.IsType<TicketSnapshot>(router.TryGetTicket(ticket.Id, group.Key));
    }

    [Theory]
    [InlineData("absent")]
    [InlineData("expired")]
    [InlineData("another-key")]
    public async Task WriterJournalLeavesNoUseForUnavailableManagerSigner(string unavailable)
    {
        using var storage = new WriterJournalDisk();
        using var broker = new BrokerDiskFixture();
        using var managerKey = ManagerCertificate("manager-inventory");
        using var writerKey = ManagerCertificate("writer-inventory");
        using var ec = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var enrollment = new CertificateRequest("CN=inventory-adoption", ec, HashAlgorithmName.SHA256);
        var now = DateTimeOffset.UtcNow;
        using var signerKey = enrollment.CreateSelfSigned(now.AddHours(-2), unavailable == "expired" ? now.AddHours(-1) : now.AddHours(1));
        var signerPin = ManagerProofAuthentication.KeyDigest(signerKey);
        var signer = unavailable == "absent" ? null : ManagerProofAuthentication.Open(signerKey, broker.Epoch, signerPin);
        var route = broker.Binding.Route;
        var authority = new ManagerAuthorityBinding(Guid.NewGuid(), route.HostGroup, route.EnrollmentGeneration, storage.Writer);
        var ledger = broker.Ledger();
        Assert.True(ledger.BindManager(authority, signer?.KeySha256));
        var recipe = ManagerUse(broker.Binding, authority, 1, now).Recipe;
        var service = new AdoptionManager(ledger, new(authority, 0, 0, route, recipe, 1, 1, 4096, 1));
        var settings = new ManagerServingSettings(authority, "127.0.0.1", 0, writerKey.GetCertHashString(HashAlgorithmName.SHA256),
            signer?.KeySha256);
        using var cutoff = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ct = cutoff.Token;
        await using var app = ManagerTransportServer.Build(settings, managerKey, service, signer);
        await app.StartAsync(ct);
        var endpoint = ManagerAddress(app.Services);
        var leafPin = managerKey.GetCertHashString(HashAlgorithmName.SHA256);
        using var protectedClient = new AuthenticatedRemoteHostClient(endpoint, leafPin, authority, writerKey,
            unavailable == "another-key" ? new string('A', 64) : signerPin);
        var journal = storage.Open(1);
        protectedClient.AttachWriterJournal(journal);
        var body = System.Text.Encoding.UTF8.GetBytes($$"""{"model":"{{recipe.Model}}","messages":[]}""");
        var credential = VerifiedDispatchCredential.Capture(new EngineDefinition { Name = recipe.Engine, Endpoint = recipe.Endpoint }, null, 1);
        var envelope = VerifiedDispatchEnvelope.Freeze(recipe, route, Guid.NewGuid(), recipe.Endpoint, recipe.Model, body, credential);
        for (var number = 1; number <= WriterRequestJournal.RecordLimit + 1; number++)
        {
            var ticket = Accept(journal, number);
            Assert.Null(await protectedClient.ActivateAsync(recipe with { Tier = "another-tier" }, ticket, request: null, ct));
            Assert.True(journal.Select(ticket.Id, recipe.Engine, now));
            var operation = protectedClient.Dispatch(recipe, envelope, ticket, ct);
            await Assert.ThrowsAsync<HttpRequestException>(() => operation.Primary.WaitAsync(ct));
            Assert.Equal(VerifiedRetirement.NoUse, (await operation.Terminal.WaitAsync(ct)).Retirement);
            Assert.True(journal.Finish(ticket.Id, TicketState.Failed, "manager_unavailable", now));
            Assert.Contains(journal.Read().Tickets, row => row.Id == ticket.Id && row.Activation is null && row.Dispatch is null);
        }
        Assert.Empty(journal.Read().Managers);
        Assert.Equal(0, service.Effects);
        var managerRecord = Assert.IsType<ManagerOperationWindow>(broker.Open().Read()?.Record.ManagerOperations);
        Assert.Empty(managerRecord.Records);
        using var legacy = new AuthenticatedRemoteHostClient(endpoint, leafPin, authority, writerKey);
        var inventory = Assert.IsType<ManagerRouteInventory>(await legacy.ActivateAsync(recipe, ticket: null, request: null, ct));
        Assert.Equal(route, inventory.Route);
        Assert.True(inventory.AcceptingOperations);
        Assert.Null(inventory.AvailableAdoptionSignerSha256);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WriterJournalAdoptsExactNoUseWhenSignerExpiresAfterCapabilityCheck(bool dispatch)
    {
        using var storage = new WriterJournalDisk();
        using var broker = new BrokerDiskFixture();
        using var managerKey = ManagerCertificate("manager-expiry-cut");
        using var writerKey = ManagerCertificate("writer-expiry-cut");
        using var ec = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var enrollment = new CertificateRequest("CN=adoption-expiry-cut", ec, HashAlgorithmName.SHA256);
        var now = DateTimeOffset.UtcNow;
        using var signerKey = enrollment.CreateSelfSigned(now.AddHours(-1), now.AddHours(1));
        var signerPin = ManagerProofAuthentication.KeyDigest(signerKey);
        var signer = ManagerProofAuthentication.Open(signerKey, broker.Epoch, signerPin);
        var route = broker.Binding.Route;
        var authority = new ManagerAuthorityBinding(Guid.NewGuid(), route.HostGroup, route.EnrollmentGeneration, storage.Writer);
        var ledger = broker.Ledger();
        Assert.True(ledger.BindManager(authority, signerPin));
        var recipe = ManagerUse(broker.Binding, authority, 1, now).Recipe;
        var cancellationRequested = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseCancellation = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var service = new AdoptionManager(ledger, new(authority, 0, 0, route, recipe, 1, 1, 4096, 1),
            cancellationRequested, releaseCancellation.Task);
        var settings = new ManagerServingSettings(authority, "127.0.0.1", 0, writerKey.GetCertHashString(HashAlgorithmName.SHA256), signerPin);
        using var cutoff = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var ct = cutoff.Token;
        await using var app = ManagerTransportServer.Build(settings, managerKey, service, signer, new ExpireAfterInventoryClock(now));
        await app.StartAsync(ct);
        using var client = new AuthenticatedRemoteHostClient(ManagerAddress(app.Services), managerKey.GetCertHashString(HashAlgorithmName.SHA256),
            authority, writerKey, signerPin);
        var journal = storage.Open(1);
        client.AttachWriterJournal(journal);
        var ticket = Accept(journal, 1);
        VerifiedTransportOperation? operation = null;
        if (dispatch)
        {
            Assert.True(journal.Select(ticket.Id, recipe.Engine, now));
            var credential = VerifiedDispatchCredential.Capture(new EngineDefinition { Name = recipe.Engine, Endpoint = recipe.Endpoint }, null, 1);
            var body = System.Text.Encoding.UTF8.GetBytes($$"""{"model":"{{recipe.Model}}","messages":[]}""");
            var envelope = VerifiedDispatchEnvelope.Freeze(recipe, route, Guid.NewGuid(), recipe.Endpoint, recipe.Model, body, credential);
            operation = client.Dispatch(recipe, envelope, ticket, ct);
            await Assert.ThrowsAsync<HttpRequestException>(() => operation.Primary.WaitAsync(ct));
        }
        else
            Assert.Null(await client.ActivateAsync(recipe with { Tier = "another-tier" }, ticket, request: null, ct));
        await cancellationRequested.Task.WaitAsync(ct);
        Assert.Equal(0, service.Effects);
        var row = Assert.Single(journal.Read().Tickets);
        var use = Assert.IsType<WriterManagerUse>(dispatch ? row.Dispatch : row.Activation);
        Assert.Null(use.Proof);
        Assert.False(use.Acknowledged);
        if (operation is not null) Assert.False(operation.Terminal.IsCompleted);
        Assert.Equal(ManagerReplyKind.Unknown, broker.Ledger().ReconcileManager(use.Offer).Outcome);
        Assert.Null(await client.ReadInventoryAsync(ct));

        releaseCancellation.SetResult();
        var wake = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var reconcile = client.ReconcileWriterAsync(() =>
        {
            var latest = Assert.Single(journal.Read().Tickets);
            if ((dispatch ? latest.Dispatch : latest.Activation)?.Acknowledged == true) wake.TrySetResult();
        });
        try
        {
            if (operation is not null) Assert.Equal(VerifiedRetirement.NoUse, (await operation.Terminal.WaitAsync(ct)).Retirement);
            await wake.Task.WaitAsync(ct);
        }
        finally
        {
            client.Stop();
            await reconcile;
        }
        row = Assert.Single(journal.Read().Tickets);
        var adopted = Assert.IsType<WriterManagerUse>(dispatch ? row.Dispatch : row.Activation);
        Assert.True(adopted.Acknowledged);
        var proof = Assert.IsType<ManagerDisposition>(adopted.Proof);
        Assert.Equal(ManagerRetirement.NoUse, proof.Retirement);
        Assert.Equal(ManagerEffect.NoEffect, proof.Effect);
        Assert.Equal(use.Offer, proof.Offer);
        Assert.True(signer.Verifies(proof));
        Assert.True(proof.ProofAdopted);
        Assert.Equal(proof with { Seal = null }, broker.Ledger().ReconcileManager(use.Offer).Disposition);
    }

    private sealed class ExpireAfterInventoryClock(DateTimeOffset now) : TimeProvider
    {
        private int _read;

        public override DateTimeOffset GetUtcNow() => Interlocked.Increment(ref _read) == 1 ? now : now.AddHours(2);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ManagerOperationRejectsProtectedEffectsWithoutAValidSignerAndPreservesLegacy(bool expiredSigner)
    {
        using var broker = new BrokerDiskFixture();
        using var managerKey = ManagerCertificate("unsupported-manager-effect");
        using var writerKey = ManagerCertificate("unsupported-writer-effect");
        using var ec = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest("CN=expired-adoption", ec, HashAlgorithmName.SHA256);
        var now = DateTimeOffset.UtcNow;
        using var expired = request.CreateSelfSigned(now.AddHours(-2), now.AddHours(-1));
        var signer = expiredSigner ? ManagerProofAuthentication.Open(expired, broker.Epoch, ManagerProofAuthentication.KeyDigest(expired)) : null;
        var route = broker.Binding.Route;
        var authority = new ManagerAuthorityBinding(Guid.NewGuid(), route.HostGroup, route.EnrollmentGeneration, Guid.NewGuid());
        var service = new AdoptionManager(broker.Ledger());
        var settings = new ManagerServingSettings(authority, "127.0.0.1", 0, writerKey.GetCertHashString(HashAlgorithmName.SHA256),
            signer?.KeySha256);
        using var time = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await using var app = ManagerTransportServer.Build(settings, managerKey, service, signer);
        await app.StartAsync(time.Token);
        var endpoint = ManagerAddress(app.Services);
        var pin = managerKey.GetCertHashString(HashAlgorithmName.SHA256);
        using var client = new AuthenticatedRemoteHostClient(endpoint, pin, authority, writerKey);
        var body = "fixture-body"u8.ToArray();
        var dispatch = ManagerUse(broker.Binding, authority, 1, now) with
        {
            BodyLength = body.Length, BodyDigest = Convert.ToHexString(SHA256.HashData(body)), RetainProofUntilAdopted = true,
        };
        var activation = dispatch with { Route = null, Kind = ManagerOfferKind.Activate };
        Assert.Equal(ManagerReplyKind.Refused, (await client.OfferActivationAsync(activation, time.Token))?.Outcome);
        Assert.Equal(ManagerReplyKind.Refused, (await ManagerDispatchWireFixture.OfferAsync(endpoint, pin, writerKey, dispatch, body, time.Token)).Outcome);
        Assert.Equal(0, service.Effects);
        Assert.Equal(ManagerReplyKind.Refused, (await client.OfferActivationAsync(activation with { RetainProofUntilAdopted = false }, time.Token))?.Outcome);
        Assert.Equal(ManagerReplyKind.Refused, (await ManagerDispatchWireFixture.OfferAsync(endpoint, pin, writerKey,
            dispatch with { RetainProofUntilAdopted = false }, body, time.Token)).Outcome);
        Assert.Equal(2, service.Effects);
    }

    [Fact]
    public void ManagerOperationAdoptionSignerProvesRsaPssAndRejectsUnsuitableKeys()
    {
        var now = DateTimeOffset.UtcNow;
        var epoch = Guid.NewGuid();
        using var rsa = RSA.Create(2048);
        var request = new CertificateRequest("CN=adoption-rsa", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        using var rsaCertificate = request.CreateSelfSigned(now.AddHours(-1), now.AddHours(1));
        var rsaPin = ManagerProofAuthentication.KeyDigest(rsaCertificate);
        var signer = ManagerProofAuthentication.Open(rsaCertificate, epoch, rsaPin);
        Assert.True(signer.AllowsNewEffect(now));
        Assert.False(signer.AllowsNewEffect(now.AddHours(2)));
        using var broker = new BrokerDiskFixture();
        var route = broker.Binding.Route;
        var authority = new ManagerAuthorityBinding(Guid.NewGuid(), route.HostGroup, route.EnrollmentGeneration, Guid.NewGuid());
        var offer = ManagerUse(broker.Binding, authority, 1, now) with { RetainProofUntilAdopted = true };
        var proof = signer.Seal(new(offer, ManagerEffect.NoEffect, ManagerDelivery.Departed, ManagerRetirement.NoUse, true, null, now));
        Assert.True(signer.Verifies(proof));
        var seal = Assert.IsType<ManagerProofSeal>(proof.Seal);
        Assert.Equal(256, Convert.FromBase64String(seal.Signature).Length);
        Assert.False(signer.Verifies(proof with { Seal = seal with { Signature = new string('A', 1369) } }));
        using var small = RSA.Create(1024);
        var weakRequest = new CertificateRequest("CN=adoption-undersize", small, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        using var weak = weakRequest.CreateSelfSigned(now.AddHours(-1), now.AddHours(1));
        Assert.Throws<InvalidOperationException>(() => ManagerProofAuthentication.Open(weak, epoch, ManagerProofAuthentication.KeyDigest(weak)));
        using var publicOnly = X509CertificateLoader.LoadCertificate(rsaCertificate.RawData);
        Assert.Throws<InvalidOperationException>(() => ManagerProofAuthentication.Open(publicOnly, epoch, rsaPin));
        Assert.Throws<InvalidOperationException>(() => ManagerProofAuthentication.Open(rsaCertificate, epoch, new string('A', 64)));
    }

    private sealed class AdoptionManager(ServingBrokerLedger ledger, ManagerRouteInventory? inventory = null,
        TaskCompletionSource? cancellationRequested = null, Task? releaseCancellation = null,
        Func<ManagerTuningRequest, ReadOnlyMemory<byte>, ManagerTuningReply>? tune = null) : IManagerOperationService, IManagerTuningService
    {
        private int _effects;
        internal int Effects => Volatile.Read(ref _effects);

        public ValueTask<ManagerRouteInventory?> ReadInventoryAsync(CancellationToken token) => ValueTask.FromResult(inventory);
        public ManagerOfferReply ReadDisposition(ManagerOffer offer) => ledger.ReconcileManager(offer);
        public Task<ManagerTuningReply> TuneAsync(ManagerTuningRequest request, ReadOnlyMemory<byte> body, CancellationToken cancellationToken) =>
            Task.FromResult(tune?.Invoke(request, body) ?? new(TuningBrokerOutcome.Refused));

        public ManagerOfferReply Signal(ManagerSignal signal, bool authenticatedProof = false)
        {
            if (signal is { Delivery: null, AdoptedProof: null } && releaseCancellation?.IsCompleted == false)
            {
                cancellationRequested?.TrySetResult();
                return new(ManagerReplyKind.Unknown);
            }
            return ledger.SignalManager(signal, DateTimeOffset.UtcNow, authenticatedProof);
        }
        public ManagerOfferReply AcceptActivation(ManagerOffer offer)
        {
            Interlocked.Increment(ref _effects);
            return new(ManagerReplyKind.Refused);
        }
        public Task<ManagerOfferReply> DispatchAsync(ManagerOffer offer, ReadOnlyMemory<byte> body,
            Func<HttpResponseMessage, CancellationToken, Task> copyResponse, Func<CancellationToken, Task> endResponse,
            CancellationToken transportToken)
        {
            Interlocked.Increment(ref _effects);
            return Task.FromResult(new ManagerOfferReply(ManagerReplyKind.Refused));
        }
    }

    [Fact]
    public void WriterJournalEpochRejectsOldForwardingAndUnapprovedRecovery()
    {
        using var storage = new WriterJournalDisk();
        Assert.Throws<IOException>(() => storage.Open(1, verify: static _ => false));
        Assert.Equal(1, storage.Open(1).Read().Epoch);
        var ingress = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;
        var original = ProtectedWriterRecovery.IdentityFor(storage.Writer, 1);
        var current = ProtectedWriterRecovery.IdentityFor(storage.Writer, 3);
        Assert.NotEqual(original, current);
        var stale = ProtectedIngressProtocol.Stamp(original, ingress, now.AddSeconds(10));
        Assert.Null(ProtectedIngressProtocol.Remaining(stale, current, ingress, now, TimeSpan.Zero));
        var renewed = ProtectedIngressProtocol.Stamp(current, ingress, now.AddSeconds(10));
        Assert.NotNull(ProtectedIngressProtocol.Remaining(renewed, current, ingress, now, TimeSpan.Zero));
    }

    [Fact]
    public void WriterJournalReopensOneOutcomeWhileHoldingExactUnretiredUse()
    {
        using var storage = new WriterJournalDisk();
        var live = storage.Open(1);
        var held = Accept(live, 1);
        var queued = Accept(live, 2);
        var completed = Accept(live, 3);
        var now = DateTimeOffset.UtcNow;
        var endpoint = new Uri("http://127.0.0.1:1234/v1");
        var independentEndpoint = new Uri("http://127.0.0.1:1235/v1");
        var binding = FixtureBinding(storage.Scope.Slot);
        var manager = new ManagerAuthorityBinding(Guid.NewGuid(), binding.Route.HostGroup, binding.Route.EnrollmentGeneration, storage.Writer);
        var independent = manager with { Manager = Guid.NewGuid(), Domain = "independent" };
        var exact = ManagerUse(binding, manager, 1, now) with { RetainProofUntilAdopted = true, Ticket = held.Id };
        var activation = live.PrepareManagerUse(held.Id, manager, 0, ManagerOfferKind.Activate,
            sequence => exact with { Sequence = sequence, Route = null, Kind = ManagerOfferKind.Activate });
        Assert.NotNull(activation);
        Assert.True(live.Select(held.Id, exact.Recipe.Engine, now));
        var dispatch = live.PrepareManagerUse(held.Id, manager, 1, ManagerOfferKind.Dispatch,
            sequence => exact with { Sequence = sequence, Operation = RemoteManagerProtocol.OperationFor(manager, sequence) });
        Assert.NotNull(dispatch);
        Assert.True(live.Finish(completed.Id, TicketState.Completed, null, now));
        var committed = Assert.Single(live.Events.Replay(0), row => row.TicketId == completed.Id && row.Kind == "request.completed");

        var next = storage.Open(2);
        Assert.Throws<IOException>(() => storage.Open(1));
        Assert.True(next.Read().Tickets.Single(row => row.Id == queued.Id).Terminal is { State: TicketState.Cancelled });
        Assert.True(next.Read().Tickets.Single(row => row.Id == held.Id).Terminal is { Code: "writer_outcome_indeterminate" });
        Assert.Equal(committed, Assert.Single(next.Events.Replay(0), row => row.TicketId == completed.Id && row.Kind == "request.completed"));
        Assert.False(next.AllowsRoute(manager, endpoint));
        Assert.True(next.AllowsRoute(independent, independentEndpoint));
        Assert.False(next.Finish(held.Id, TicketState.Completed, null, now));
        Assert.Null(next.PrepareManagerUse(held.Id, manager, 2, ManagerOfferKind.Dispatch, _ => dispatch));

        for (var sequence = 1; sequence <= WriterRequestJournal.RecordLimit + 5; sequence++)
        {
            var additional = Accept(next, next.TicketFloor + sequence);
            Assert.True(next.Finish(additional.Id, TicketState.Completed, null, now));
        }
        var retained = Assert.Single(next.Read().Tickets, row => row.Id == held.Id);
        Assert.Equal(activation, retained.Activation?.Offer);
        Assert.Equal(dispatch, retained.Dispatch?.Offer);
        Assert.False(next.AllowsRoute(manager, endpoint));
        Assert.All(next.Events.Replay(committed.Seq), row => Assert.True(row.Seq > committed.Seq));

        var receipt = new ManagerDisposition(dispatch, ManagerEffect.Ended, ManagerDelivery.Departed, ManagerRetirement.Retired,
            true, null, now);
        Assert.False(next.Adopt(dispatch, receipt with { ProofAdopted = true }, acknowledged: true));
        Assert.False(next.Adopt(dispatch, receipt with { Offer = dispatch with { BodyDigest = new string('A', 64) } }));
        Assert.True(next.Adopt(dispatch, receipt));
        Assert.False(next.AllowsRoute(manager, endpoint)); // Activation retains its own exact proof.
        var noUse = new ManagerDisposition(activation, ManagerEffect.NoEffect, ManagerDelivery.Departed, ManagerRetirement.NoUse,
            true, null, now);
        Assert.True(next.Adopt(activation, noUse));
        Assert.True(next.AllowsRoute(manager, endpoint));
        var third = storage.Open(3);
        Assert.True(third.AllowsRoute(manager, endpoint));
        Assert.True(third.Adopt(dispatch, receipt with { ProofAdopted = true }, acknowledged: true));
        Assert.True(third.Adopt(activation, noUse with { ProofAdopted = true }, acknowledged: true));
        Assert.True(third.Read().Tickets.Single(row => row.Id == held.Id).CanForget);
        Assert.Equal("writer_outcome_indeterminate", Assert.Single(third.Events.Replay(0),
            row => row.TicketId == held.Id && row.Kind == "request.failed").Reason);
        var fresh = Accept(third, third.TicketFloor + 1);
        Assert.True(third.Select(fresh.Id, exact.Recipe.Engine, now));
        var nextOffer = third.PrepareManagerUse(fresh.Id, manager, 0, ManagerOfferKind.Dispatch,
            sequence => exact with { Ticket = fresh.Id, Sequence = sequence, Operation = RemoteManagerProtocol.OperationFor(manager, sequence) });
        Assert.Equal(3, nextOffer?.Sequence);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void WriterJournalReconcilesOnlyAnAnchoredAdmissionCut(bool committed)
    {
        using var storage = new WriterJournalDisk();
        var live = storage.Open(1);
        var ticket = WriterJournalDisk.Ticket(1);
        storage.Head.RefuseNext = !committed;
        storage.Head.LoseReadbackOnCommit = committed;
        Assert.False(live.Accept(ticket));
        Assert.False(live.Available);
        Assert.Empty(live.Events.Replay(0));
        storage.Head.LoseReadback = false;
        var replacement = storage.Open(2);
        if (!committed)
        {
            Assert.Empty(replacement.Read().Tickets);
            Assert.Empty(replacement.Events.Replay(0));
            return;
        }
        var read = Assert.Single(replacement.Read().Tickets);
        Assert.Equal(ticket.Id, read.Id);
        Assert.True(read.Terminal is { State: TicketState.Cancelled });
        Assert.Equal(["request.enqueued", "request.cancelled"], replacement.Events.Replay(0).Select(row => row.Kind));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void WriterJournalPreservesTerminalCommitSeparatelyFromRawQuarantine(bool committed)
    {
        using var storage = new WriterJournalDisk();
        var live = storage.Open(1);
        var ticket = Accept(live, 1);
        var now = DateTimeOffset.UtcNow;
        var firstEndpoint = new Uri("http://127.0.0.1:1234/v1/chat/completions");
        var sameEngine = new Uri("http://127.0.0.1:1234/another/base");
        var independent = new Uri("http://127.0.0.1:1235/v1");
        Assert.True(live.Select(ticket.Id, "engine", now));
        var use = new WriterDirectUse("engine", firstEndpoint, 2, new string('D', 64));
        Assert.True(live.PrepareDirectUse(ticket.Id, use));
        storage.Head.RefuseNext = !committed;
        storage.Head.LoseReadbackOnCommit = committed;
        Assert.False(live.Finish(ticket.Id, TicketState.Completed, null, now));
        Assert.Equal(2, live.Events.Replay(0).Count);

        storage.Head.LoseReadback = false;
        var replacement = storage.Open(2);
        var recovered = Assert.Single(replacement.Read().Tickets);
        Assert.Equal(use, recovered.Direct);
        Assert.False(recovered.CanForget);
        Assert.False(replacement.AllowsRoute(null, sameEngine));
        Assert.True(replacement.AllowsRoute(null, independent));
        var terminal = Assert.Single(replacement.Events.Replay(2));
        Assert.Equal(committed ? "request.completed" : "request.failed", terminal.Kind);
        Assert.Equal(3, terminal.Seq);
        Assert.False(replacement.PrepareDirectUse(ticket.Id, use));
        Assert.Equal(terminal, Assert.Single(storage.Open(3).Events.Replay(2)));
    }

    private static RouterTicket Accept(WriterRequestJournal journal, long sequence)
    {
        var ticket = WriterJournalDisk.Ticket(sequence);
        Assert.True(journal.Accept(ticket));
        return ticket;
    }

    private sealed class WriterJournalDisk : IDisposable
    {
        private readonly DirectoryInfo _scratch = Directory.CreateTempSubdirectory();
        internal Guid Writer { get; } = Guid.NewGuid();
        internal HostReservationScope Scope { get; }
        internal Anchor Head { get; }

        internal WriterJournalDisk()
        {
            Scope = new(Path.Combine(_scratch.FullName, "authority"), Guid.NewGuid(), new("writer", 1));
            Directory.CreateDirectory(Scope.AuthorityDirectory);
            var bytes = JsonSerializer.SerializeToUtf8Bytes(WriterJournalSnapshot.Genesis(Writer), WriterJournalJson.Default.WriterJournalSnapshot);
            Head = new(new(Scope, 0, Convert.ToHexString(SHA256.HashData(bytes))));
            using var frame = File.Create(Path.Combine(Scope.AuthorityDirectory, WriterRequestJournal.RecordsName));
            Span<byte> header = stackalloc byte[sizeof(int)];
            BinaryPrimitives.WriteInt32BigEndian(header, bytes.Length);
            frame.Write(header);
            frame.Write(bytes);
            File.WriteAllBytes(Path.Combine(Scope.AuthorityDirectory, WriterRequestJournal.FenceName), []);
        }

        internal WriterRequestJournal Open(long epoch, Func<WriterJournalSnapshot, bool>? verify = null,
            Guid commercialDomain = default, Func<WriterCommercialUse, WriterCommercialDisposition>? commercialRecovery = null) =>
            WriterRequestJournal.Open(Scope, Writer, Head, epoch, Guid.NewGuid(), TimeProvider.System, maxSubscribers: 16, verify,
                commercialDomain, commercialRecovery);

        internal ServingBrokerHead InstallLegacy(byte[] bytes)
        {
            var prior = Head.Read(Scope)!;
            var next = new ServingBrokerHead(Scope, 1, Convert.ToHexString(SHA256.HashData(bytes)));
            using var frame = File.Create(Path.Combine(Scope.AuthorityDirectory, WriterRequestJournal.RecordsName + ".1"));
            Span<byte> header = stackalloc byte[sizeof(int)];
            BinaryPrimitives.WriteInt32BigEndian(header, bytes.Length);
            frame.Write(header);
            frame.Write(bytes);
            Assert.True(Head.TryAdvance(prior, next));
            return next;
        }

        internal static RouterTicket Ticket(long sequence) => new(FormattableString.Invariant($"t{sequence:x8}-0000"), "thread", "model",
            DateTimeOffset.UtcNow)
        {
            OwnedPolicy = new(new("owner", "bef833caf4914a1fa0fb506fd3f3a2dd", "root", false, 1, null, []),
                new("owner", OwnedInferencePermission.Inference, newRootIntent: "root"), PrivateDestinationCapability.Chat),
            WriterDeadline = DateTimeOffset.UtcNow.AddMinutes(5),
        };

        public void Dispose() => _scratch.Delete(recursive: true);
    }
}
