using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text.Json;
using Arboreal.InferenceRouter.Lifecycle;
using Microsoft.Win32.SafeHandles;

namespace Arboreal.InferenceRouter.Tests;

public sealed partial class ServingBrokerDirectSocketTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ReadOnlyBrokerObserverTracksAConfirmedAdvanceDuringItsRead(bool acrossSeveralCommits)
    {
        using var fixture = new BrokerDiskFixture();
        var ledger = fixture.Ledger();
        var prior = Assert.IsType<ServingBrokerSnapshot>(fixture.Store.Read());
        var authority = new ManagerAuthorityBinding(Guid.NewGuid(), fixture.Binding.Route.HostGroup,
            fixture.Binding.Route.EnrollmentGeneration, Guid.NewGuid());
        var head = new InterleavedReadAnchor(read =>
        {
            if (read == 2)
            {
                Assert.True(ledger.BindManager(authority));
                if (acrossSeveralCommits) Assert.NotNull(ledger.BeginInitialProof(fixture.Binding, observedOpen: false));
            }
            return fixture.Head.Read(fixture.Binding.Scope);
        });
        var observer = ServingBrokerFileStore.OpenSnapshotReader(fixture.Binding.Scope, head);
        var after = Assert.IsType<ServingBrokerSnapshot>(observer());
        Assert.Equal(prior.Record.Revision + (acrossSeveralCommits ? 2 : 1), after.Record.Revision);
        Assert.Equal(prior.Record.Binding, after.Record.Binding);
        Assert.Equal(authority, after.Record.ManagerOperations?.Authority);
        Assert.Equal(3, head.Reads);
    }

    [Theory]
    [InlineData("unavailable", 2)]
    [InlineData("same_revision_conflict", 2)]
    [InlineData("lower_revision", 2)]
    [InlineData("wrong_scope", 2)]
    [InlineData("missing_slot", 2)]
    [InlineData("bad_slot", 2)]
    [InlineData("final_conflict", 3)]
    [InlineData("second_advance", 3)]
    public void ReadOnlyBrokerObserverRequiresABoundedSameScopeConfirmedHead(string interleaving, int reads)
    {
        using var fixture = new BrokerDiskFixture();
        var ledger = fixture.Ledger();
        var authority = new ManagerAuthorityBinding(Guid.NewGuid(), fixture.Binding.Route.HostGroup,
            fixture.Binding.Route.EnrollmentGeneration, Guid.NewGuid());
        var original = Assert.IsType<ServingBrokerHead>(fixture.Head.Read(fixture.Binding.Scope));
        if (interleaving == "lower_revision") Assert.True(ledger.BindManager(authority));
        string[]? disk = null;
        var head = new InterleavedReadAnchor(read =>
        {
            if (read == 2 && interleaving is "second_advance" or "final_conflict" or "missing_slot" or "bad_slot")
                Assert.True(ledger.BindManager(authority));
            if (read == 3 && interleaving == "second_advance")
                Assert.NotNull(ledger.BeginInitialProof(fixture.Binding, observedOpen: false));

            var current = Assert.IsType<ServingBrokerHead>(fixture.Head.Read(fixture.Binding.Scope));
            if (read == 2 && interleaving == "missing_slot") File.Delete(fixture.Records + ".1");
            if (read == 2 && interleaving == "bad_slot") File.WriteAllBytes(fixture.Records + ".1", [0, 0, 0, 90, 1]);
            disk = ReadDisk();
            if (read == 3 && interleaving == "final_conflict") return current with { Digest = new string('B', 64) };
            if (read != 2) return current;
            return interleaving switch
            {
                "unavailable" => null,
                "same_revision_conflict" => current with { Digest = new string('A', 64) },
                "lower_revision" => original,
                "wrong_scope" => current with { Revision = current.Revision + 1, Scope = current.Scope with { Identity = Guid.NewGuid() } },
                _ => current,
            };
        });
        var observer = ServingBrokerFileStore.OpenSnapshotReader(fixture.Binding.Scope, head);
        Assert.Null(observer());
        Assert.Equal(reads, head.Reads);
        Assert.Equal(disk, ReadDisk());

        string[] ReadDisk() => Directory.GetFiles(fixture.Binding.Scope.AuthorityDirectory, Path.GetFileName(fixture.Records) + "*")
            .Order(StringComparer.Ordinal).Select(path => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)))).ToArray();
    }

    [Fact]
    public void RotatedCommissionCannotConsumeTheRetainedBrokerObserver()
    {
        using var previous = new BrokerDiskFixture(slots: 1);
        using var current = new BrokerDiskFixture(slots: 1, enrollmentGeneration: 2);
        var previousLedger = OpenManagerLedger(previous, out var previousAuthority);
        var currentLedger = OpenManagerLedger(current, out var currentAuthority);
        var previousScope = previous.Binding.Scope;
        var currentScope = current.Binding.Scope;
        var previousObserver = ServingBrokerFileStore.OpenSnapshotReader(previousScope, previous.Head);
        var currentObserver = ServingBrokerFileStore.OpenSnapshotReader(currentScope, current.Head);
        Assert.NotEqual(previousScope.Identity, currentScope.Identity);
        Assert.NotEqual(previous.Binding.Route.EnrollmentGeneration, current.Binding.Route.EnrollmentGeneration);
        Assert.NotEqual(previousAuthority, currentAuthority);
        Assert.Equal(previousAuthority, previousObserver()?.Record.ManagerOperations?.Authority);
        Assert.Equal(currentAuthority, currentObserver()?.Record.ManagerOperations?.Authority);
        Assert.Equal(1, previousLedger.ReadManagerInventory(previousAuthority, previous.Binding.Route)?.Slots);
        Assert.Equal(1, currentLedger.ReadManagerInventory(currentAuthority, current.Binding.Route)?.Slots);

        var crossedScope = new ServingBrokerLedger(currentScope, current.Epoch, new ReadOnlyObserverStore(previousObserver));
        Assert.Null(crossedScope.ReadManagerInventory(currentAuthority, current.Binding.Route));
        var crossedEpoch = new ServingBrokerLedger(currentScope, previous.Epoch, new ReadOnlyObserverStore(currentObserver));
        Assert.Null(crossedEpoch.ReadManagerInventory(currentAuthority, current.Binding.Route));
        Assert.Null(currentLedger.ReadManagerInventory(previousAuthority, previous.Binding.Route));
        Assert.Equal(0, currentLedger.ReadManagerInventory(currentAuthority, previous.Binding.Route)?.Slots);
        Assert.Null(ServingBrokerFileStore.OpenSnapshotReader(currentScope, previous.Head)());
        Assert.Equal(previousScope, previousObserver()?.Record.Scope);
    }

    private sealed class ReadOnlyObserverStore(Func<ServingBrokerSnapshot?> read) : IServingBrokerStore
    {
        public ServingBrokerSnapshot? Read() => read();
        public bool TryAdvance(ServingBrokerSnapshot predecessor, ServingBrokerRecord next) => throw new InvalidOperationException();
    }

    private sealed class InterleavedReadAnchor(Func<int, ServingBrokerHead?> read) : IServingBrokerAnchor
    {
        internal int Reads { get; private set; }
        public ServingBrokerHead? Read(HostReservationScope scope) => read(++Reads);
        public bool TryAdvance(ServingBrokerHead predecessor, ServingBrokerHead next) => throw new InvalidOperationException();
    }

    [Fact]
    public void BrokerReadsOnlyTheAnchoredSlotAfterRefusalAndLostReadback()
    {
        using var fixture = new BrokerDiskFixture();
        using (var tail = new FileStream(fixture.Records, FileMode.Append, FileAccess.Write))
            tail.Write("unanchored legacy suffix"u8);
        var original = Assert.IsType<ServingBrokerSnapshot>(fixture.Store.Read());
        var proposed = original.Record with { Revision = 1, Predecessor = original.Digest, ApplicationWriter = Guid.NewGuid() };
        fixture.Head.RefuseNext = true;
        Assert.False(fixture.Store.TryAdvance(original, proposed));
        var reopened = fixture.Open();
        Assert.Equal(original.Digest, reopened.Read()?.Digest);
        Assert.Equal(Guid.Empty, reopened.Read()?.Record.ApplicationWriter);

        fixture.Head.LoseNextReply = true;
        Assert.True(reopened.TryAdvance(original, proposed));
        var committed = Assert.IsType<ServingBrokerSnapshot>(fixture.Open().Read());
        Assert.Equal(proposed.ApplicationWriter, committed.Record.ApplicationWriter);

        var next = committed.Record with { Revision = 2, Predecessor = committed.Digest };
        fixture.Head.LoseNextReply = true;
        fixture.Head.LoseReadbackOnCommit = true;
        Assert.False(reopened.TryAdvance(committed, next));
        Assert.Null(fixture.Open().Read());
        fixture.Head.LoseReadback = false;
        Assert.Equal(next.Revision, fixture.Open().Read()?.Record.Revision);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RestartReprobesOnlyTheExactSettledInitialResident(bool openBeforeFailure)
    {
        using var fixture = new BrokerDiskFixture();
        var ledger = fixture.Ledger();
        var writer = Assert.IsType<Guid>(ledger.BeginInitialProof(fixture.Binding, observedOpen: false));
        var probe = Guid.NewGuid();
        CompleteProbe(ledger, fixture.Binding, probe, ServingBrokerUseKind.Models);
        CompleteProbe(ledger, fixture.Binding, probe, ServingBrokerUseKind.State);
        if (openBeforeFailure) Assert.True(ledger.TryDelegateOpen(fixture.Binding, probe));
        var installed = Assert.IsType<ServingBrokerSnapshot>(fixture.Store.Read());
        Assert.Equal(openBeforeFailure, installed.Record.Open);
        Assert.NotEqual(0, installed.Record.Revision);

        var reopened = fixture.Ledger();
        Assert.Null(reopened.BeginInitialProof(fixture.Binding, observedOpen: !openBeforeFailure));
        Assert.Null(reopened.BeginInitialProof(fixture.Binding with { PolicyDigest = new string('D', 64) }, openBeforeFailure));
        Assert.Null(new ServingBrokerLedger(fixture.Binding.Scope, Guid.NewGuid(), fixture.Open())
            .BeginInitialProof(fixture.Binding, openBeforeFailure));
        Assert.Equal(installed.Digest, fixture.Store.Read()?.Digest);
        Assert.NotEqual(writer, Assert.IsType<Guid>(reopened.BeginInitialProof(fixture.Binding, openBeforeFailure)));
        Assert.True(reopened.OwnsClosedInitial(fixture.Binding, fixture.Epoch));
        Assert.False(reopened.TryDelegateOpen(fixture.Binding, probe));

        var replacement = Guid.NewGuid();
        CompleteProbe(reopened, fixture.Binding, replacement, ServingBrokerUseKind.Models);
        CompleteProbe(reopened, fixture.Binding, replacement, ServingBrokerUseKind.State);
        Assert.True(reopened.TryDelegateOpen(fixture.Binding, replacement));
        Assert.True(reopened.CanAttachInitial(fixture.Binding));
    }

    [Fact]
    public void LongLivedBrokerKeepsBoundedDiskAndRejectsReplayAcrossRolloverAndRestart()
    {
        using var fixture = new BrokerDiskFixture();
        var ledger = fixture.Ledger();
        var writer = Assert.IsType<Guid>(ledger.BeginInitialProof(fixture.Binding, observedOpen: false));
        OpenProbed(ledger, fixture.Binding);
        var original = Invoke(fixture.Binding.Route, 1, writer);
        var held = StartUse(ledger, fixture.Binding, original);
        var latest = original;
        for (var i = 2; i <= 640; i++)
        {
            latest = Invoke(fixture.Binding.Route, i, writer);
            var used = StartUse(ledger, fixture.Binding, latest);
            Assert.True(ledger.Retire(used, Terminal(used.Accepted!)));
        }
        var high = Invoke(fixture.Binding.Route, 700_000, writer);
        var final = StartUse(ledger, fixture.Binding, high);
        Assert.True(ledger.Retire(final, Terminal(final.Accepted!)));
        Assert.False(ledger.Retire(final, Terminal(final.Accepted!)));

        var snapshot = Assert.IsType<ServingBrokerSnapshot>(fixture.Open().Read());
        Assert.Single(snapshot.Record.Uses, use => use.Kind == ServingBrokerUseKind.Application && use == held);
        Assert.InRange(new FileInfo(fixture.Records + ".0").Length, 1, 16_384);
        Assert.InRange(new FileInfo(fixture.Records + ".1").Length, 1, 16_384);
        Assert.Null(ledger.Reserve(fixture.Binding, ServingBrokerUseKind.Application, latest.Id, latest));
        Assert.Null(ledger.Reserve(fixture.Binding, ServingBrokerUseKind.Application, high.Id, high));
        Assert.Null(ledger.BeginInitialProof(fixture.Binding, observedOpen: true));
        Assert.True(ledger.Retire(held, Terminal(held.Accepted!)));

        // This fresh old-writer request was never reserved and lies within the numeric window.
        var latePrepared = Invoke(fixture.Binding.Route, high.Sequence + 1, writer);
        var reopened = fixture.Ledger();
        var replacementWriter = Assert.IsType<Guid>(reopened.BeginInitialProof(fixture.Binding, observedOpen: true));
        OpenProbed(reopened, fixture.Binding);
        Assert.Null(reopened.Reserve(fixture.Binding, ServingBrokerUseKind.Application, latePrepared.Id, latePrepared));
        var first = Invoke(fixture.Binding.Route, VerifiedInstanceInvocation.IssueSequence(), replacementWriter);
        Assert.True(first.Sequence > high.Sequence);
        var next = StartUse(reopened, fixture.Binding, first);
        Assert.True(reopened.Retire(next, Terminal(next.Accepted!)));
        Assert.Null(reopened.Reserve(fixture.Binding, ServingBrokerUseKind.Application, first.Id, first));

        var earlier = Invoke(fixture.Binding.Route, VerifiedInstanceInvocation.IssueSequence(), replacementWriter);
        var later = Invoke(fixture.Binding.Route, VerifiedInstanceInvocation.IssueSequence(), replacementWriter);
        foreach (var arrived in new[] { later, earlier })
        {
            var accepted = StartUse(reopened, fixture.Binding, arrived);
            Assert.True(reopened.Retire(accepted, Terminal(accepted.Accepted!)));
            Assert.Null(reopened.Reserve(fixture.Binding, ServingBrokerUseKind.Application, arrived.Id, arrived));
        }

        static VerifiedInstanceInvocation Invoke(VerifiedInstanceRoute route, long sequence, Guid applicationWriter) =>
            new(route, Guid.NewGuid(), new Uri("http://127.0.0.1/v1/chat/completions"), sequence, applicationWriter);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ProbeReconcilesAnExactReservedUseAfterIssueFailure(bool issueCommittedWithoutReceipt)
    {
        using var fixture = new BrokerDiskFixture();
        var ledger = fixture.Ledger();
        Assert.NotNull(ledger.BeginInitialProof(fixture.Binding, observedOpen: false));
        var refusing = new RefusedIssueStore(fixture.Store, issueCommittedWithoutReceipt);
        ledger = new ServingBrokerLedger(fixture.Binding.Scope, fixture.Epoch, refusing);
        var binding = fixture.Binding;
        var plan = binding.Applied.State.AppliedLaunch!.Plan;
        using var invalidHandle = new SafeFileHandle(-1, ownsHandle: false);
        var backend = new ServingBackendEndpoint(new("127.0.0.1", 1), invalidHandle, new(0, 0), new(0, 0), new(0, 0),
            new(plan.Model, plan.Tier!, 8192, binding.TotalSlots), new UnusedSocketEvidence());
        var probe = new ServingBrokerProbe(new Uri("http://127.0.0.1:1/models"), 8192);
        using var deadline = ReadinessDeadline.Start(TimeProvider.System, TimeSpan.FromSeconds(10), CancellationToken.None);
        var readiness = new ServingBrokerReadiness(ledger, new Lock(), TimeSpan.FromSeconds(1));
        var credential = VerifiedDispatchCredential.Capture(new EngineDefinition { Name = binding.Route.Engine,
            Endpoint = probe.Uri }, resolvedKey: null, epoch: 1);
        var result = await readiness.ReadAsync(binding, backend,
            new(binding.PolicyDigest, credential, probe, probe), deadline,
            static (_, _) => throw new InvalidOperationException("The connector must never be used."));
        Assert.Null(result.Observation);
        var uses = Assert.IsType<ServingBrokerSnapshot>(fixture.Open().Read()).Record.Uses;
        if (issueCommittedWithoutReceipt)
        {
            Assert.Equal(ServingBrokerUsePhase.Issued, Assert.Single(uses).Phase);
            Assert.Null(fixture.Ledger().BeginInitialProof(binding, observedOpen: false));
        }
        else
        {
            Assert.Empty(uses);
            Assert.NotNull(fixture.Ledger().BeginInitialProof(binding, observedOpen: false));
        }
    }

    private static void OpenProbed(ServingBrokerLedger ledger, ServingBrokerBinding binding)
    {
        var exchange = Guid.NewGuid();
        CompleteProbe(ledger, binding, exchange, ServingBrokerUseKind.Models);
        CompleteProbe(ledger, binding, exchange, ServingBrokerUseKind.State);
        Assert.True(ledger.TryDelegateOpen(binding, exchange));
    }

    private static void CompleteProbe(ServingBrokerLedger ledger, ServingBrokerBinding binding, Guid exchange, ServingBrokerUseKind kind)
    {
        var use = StartUse(ledger, binding, null, exchange, kind);
        Assert.True(ledger.CompleteProbe(use, Terminal(use.Accepted!)));
    }

    private static ServingBrokerUse StartUse(ServingBrokerLedger ledger, ServingBrokerBinding binding,
        VerifiedInstanceInvocation? invocation, Guid? exchange = null, ServingBrokerUseKind kind = ServingBrokerUseKind.Application)
    {
        var reserved = Assert.IsType<ServingBrokerUse>(ledger.Reserve(binding, kind, invocation?.Id ?? exchange!.Value, invocation));
        var issued = Assert.IsType<ServingBrokerUse>(ledger.Issue(reserved));
        var request = new ServingHostSocketRequest(ServingBrokerIssuer.ServingIdentity(binding), issued.Id, kind,
            invocation, new(1, 2), new(10, 12), new(11, 13), new("127.0.0.1", 1234), new("127.0.0.1", 5678));
        var ordinal = invocation is { } application ? checked((ulong)application.Sequence + 10UL) : (ulong)kind;
        return Assert.IsType<ServingBrokerUse>(ledger.BindAccepted(issued, new(request, ordinal, ordinal, new string('A', 64))));
    }

    private static ServingHostTerminalProof Terminal(ServingHostAcceptedSocket accepted) =>
        new(accepted, 1, new string('A', 64), ServingHostTerminalKind.WorkTerminal);

    private sealed class BrokerDiskFixture : IDisposable
    {
        private readonly DirectoryInfo _scratch = Directory.CreateTempSubdirectory("air-broker-disk-");

        internal BrokerDiskFixture(int slots = 2, long enrollmentGeneration = 1)
        {
            var original = FixtureBinding(Path.Combine(_scratch.FullName, "reservation"), enrollmentGeneration);
            // Keep two application slots so one use can remain unresolved throughout the test.
            Binding = original with { TotalSlots = slots };
            var directory = Directory.CreateDirectory(Binding.Scope.AuthorityDirectory);
            Records = Path.Combine(directory.FullName, ServingBrokerFileStore.RecordsName);
            var initial = new ServingBrokerRecord(ServingBrokerRecord.CurrentFormat, Binding.Scope, 0, null, Epoch,
                Binding, Open: false, Close: null, []);
            var payload = JsonSerializer.SerializeToUtf8Bytes(initial, ServingBrokerRecordJsonContext.Default.ServingBrokerRecord);
            var framed = new byte[sizeof(int) + payload.Length];
            BinaryPrimitives.WriteInt32BigEndian(framed, payload.Length);
            payload.CopyTo(framed, sizeof(int));
            File.WriteAllBytes(Records, framed);
            File.WriteAllBytes(Path.Combine(directory.FullName, ServingBrokerFileStore.FenceName), []);
            Head = new(new(Binding.Scope, 0, Convert.ToHexString(SHA256.HashData(payload))));
            Store = Open();
        }

        internal Guid Epoch { get; } = Guid.NewGuid();
        internal ServingBrokerBinding Binding { get; }
        internal string Records { get; }
        internal Anchor Head { get; }
        internal ServingBrokerFileStore Store { get; }
        internal ServingBrokerFileStore Open() => ServingBrokerFileStore.OpenWriter(Binding.Scope, Head);
        internal ServingBrokerLedger Ledger(int timeout = ManagedOperationDeadline.DefaultMilliseconds) =>
            new(Binding.Scope, Epoch, Open(), managedOperationTimeoutMs: timeout);
        public void Dispose() => _scratch.Delete(recursive: true);
    }

    private sealed class RefusedIssueStore(IServingBrokerStore inner, bool commit) : IServingBrokerStore
    {
        public ServingBrokerSnapshot? Read() => inner.Read();

        public bool TryAdvance(ServingBrokerSnapshot predecessor, ServingBrokerRecord next)
        {
            if (!next.Uses.Any(use => use.Phase == ServingBrokerUsePhase.Issued))
                return inner.TryAdvance(predecessor, next);
            if (commit) Assert.True(inner.TryAdvance(predecessor, next));
            return false;
        }
    }

    private sealed class UnusedSocketEvidence : IServingHostSocketEvidence
    {
        public bool IsGenerationCurrent => throw new InvalidOperationException();
        public bool CanConnect(CancellationToken ct) => throw new InvalidOperationException();
        public ServingHostAcceptedSocket? JoinAccepted(ServingHostSocketRequest request, CancellationToken ct) =>
            throw new InvalidOperationException();
        public bool IsLive(ServingHostAcceptedSocket accepted) => throw new InvalidOperationException();
        public ValueTask<ServingHostTerminalProof?> ConfirmTerminalAsync(ServingHostAcceptedSocket accepted, CancellationToken ct) =>
            throw new InvalidOperationException();
    }
}
