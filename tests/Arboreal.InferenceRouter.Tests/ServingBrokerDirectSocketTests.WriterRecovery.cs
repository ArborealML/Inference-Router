using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text.Json;
using Arboreal.InferenceRouter.Lifecycle;
using Arboreal.InferenceRouter.Server;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;

namespace Arboreal.InferenceRouter.Tests;

public sealed partial class ServingBrokerDirectSocketTests
{
    [Fact]
    public async Task WriterJournalCompletesLostAdoptionAfterManagerCompactionAndReopen()
    {
        using var storage = new WriterJournalDisk();
        using var broker = new BrokerDiskFixture();
        using var managerKey = ManagerCertificate("compaction-manager");
        using var writerKey = ManagerCertificate("compaction-writer");
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = deadline.Token;
        var ledger = broker.Ledger();
        var route = broker.Binding.Route;
        var authority = new ManagerAuthorityBinding(Guid.NewGuid(), route.HostGroup, route.EnrollmentGeneration, storage.Writer);
        Assert.True(ledger.BindManager(authority));
        var managerPin = managerKey.GetCertHashString(HashAlgorithmName.SHA256);
        var settings = new ManagerServingSettings(authority, "127.0.0.1", 0, writerKey.GetCertHashString(HashAlgorithmName.SHA256));
        await using var app = ManagerTransportServer.Build(settings, managerKey, new AdoptionManager(ledger), broker.Epoch);
        await app.StartAsync(ct);
        var addresses = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>();
        var endpoint = new Uri(Assert.Single(Assert.IsAssignableFrom<IServerAddressesFeature>(addresses).Addresses));
        using var client = new AuthenticatedRemoteHostClient(endpoint, managerPin, authority, writerKey);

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
        Assert.False(ManagerProofAuthentication.Verifies(proof, Guid.NewGuid(), managerKey));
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
        Assert.Equal(ManagerReplyKind.Fenced, (await client.ReconcileAsync(offer, ct))?.Outcome);
        Assert.Equal(ManagerReplyKind.Fenced, (await client.SignalAsync(new(offer, null, proof with { Seal = null }), ct))?.Outcome);
        var hole = ManagerUse(broker.Binding, authority, 2, now) with { RetainProofUntilAdopted = true };
        var forged = proof with { Offer = hole };
        Assert.Equal(ManagerReplyKind.Refused, (await client.SignalAsync(new(hole, null, forged), ct))?.Outcome);
        var aboveFloor = ManagerUse(broker.Binding, authority, RemoteManagerProtocol.RecordLimit + 4, now) with { RetainProofUntilAdopted = true };
        Assert.Equal(ManagerReplyKind.Unknown, (await client.SignalAsync(new(aboveFloor, null,
            proof with { Offer = aboveFloor, Seal = null }), ct))?.Outcome);
        var compacted = Assert.IsType<ManagerOfferReply>(await client.SignalAsync(new(offer, null, proof), ct));
        Assert.Equal(new(ManagerReplyKind.AdoptionCompacted, proof with { ProofAdopted = true }), compacted);
        Assert.Equal(compacted, new RecoveringManager(authority, broker.Ledger()).Signal(new(offer, null, proof), authenticatedProof: true));

        var replacement = storage.Open(2);
        var next = WriterJournalDisk.Ticket(replacement.TicketFloor + 1);
        Assert.False(replacement.Accept(next));
        Assert.False(replacement.ConfirmCompactedAdoption(offer, proof with
        {
            ProofAdopted = true, Seal = proof.Seal with { Signature = "different" },
        }));
        client.AttachWriterJournal(replacement);
        var changed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var reconcile = client.ReconcileWriterAsync(() => changed.TrySetResult());
        try { await changed.Task.WaitAsync(ct); }
        finally
        {
            client.Stop();
            await reconcile;
        }
        Assert.True(replacement.Read().Tickets[0].Dispatch is { Acknowledged: true });
        Assert.True(replacement.Accept(next));
        Assert.DoesNotContain(replacement.Read().Tickets, candidate => candidate.Id == first.Id);
    }

    private sealed class AdoptionManager(ServingBrokerLedger ledger) : IManagerOperationService
    {
        public ValueTask<ManagerRouteInventory?> ReadInventoryAsync(CancellationToken token) => ValueTask.FromResult<ManagerRouteInventory?>(null);
        public ManagerOfferReply ReadDisposition(ManagerOffer offer) => ledger.ReconcileManager(offer);
        public ManagerOfferReply Signal(ManagerSignal signal, bool authenticatedProof = false) =>
            ledger.SignalManager(signal, DateTimeOffset.UtcNow, authenticatedProof);
        public ManagerOfferReply AcceptActivation(ManagerOffer offer) => new(ManagerReplyKind.Refused);
        public Task<ManagerOfferReply> DispatchAsync(ManagerOffer offer, ReadOnlyMemory<byte> body,
            Func<HttpResponseMessage, CancellationToken, Task> copyResponse, Func<CancellationToken, Task> endResponse,
            CancellationToken transportToken) => Task.FromResult(new ManagerOfferReply(ManagerReplyKind.Refused));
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

        internal WriterRequestJournal Open(long epoch, Func<WriterJournalSnapshot, bool>? verify = null) =>
            WriterRequestJournal.Open(Scope, Writer, Head, epoch, Guid.NewGuid(), TimeProvider.System, maxSubscribers: 16, verify);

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
