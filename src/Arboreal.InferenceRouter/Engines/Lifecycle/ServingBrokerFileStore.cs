namespace Arboreal.InferenceRouter.Lifecycle;

internal sealed record ServingBrokerHead(HostReservationScope Scope, long Revision, string Digest);

// The serving record has its own CAS key in the commissioned authority. Its digest is not
// interchangeable with the installed digest of the successor operation journal.
internal interface IServingBrokerAnchor
{
    ServingBrokerHead? Read(HostReservationScope scope);
    bool TryAdvance(ServingBrokerHead predecessor, ServingBrokerHead next);
}

internal sealed class ServingBrokerFileStore(HostReservationScope scope, string recordsPath,
    IServingBrokerAnchor anchor, Func<IDisposable> enterBrokerFence, bool readOnly = false) : IServingBrokerStore
{
    internal const string RecordsName = "serving-broker.records";
    internal const string FenceName = "serving-broker.lock";
    private readonly AnchoredSnapshotFile<ServingBrokerRecord> _snapshots = new(scope, recordsPath, anchor,
        enterBrokerFence, ServingBrokerRecordJsonContext.Default.ServingBrokerRecord,
        (record, revision) => record.FormatVersion == ServingBrokerRecord.CurrentFormat && record.Scope == scope && record.Revision == revision,
        static record => record.Predecessor, readOnly);

    internal static ServingBrokerFileStore OpenWriter(HostReservationScope scope, IServingBrokerAnchor anchor) =>
        Open(scope, anchor, FileAccess.ReadWrite);

    internal static ServingBrokerFileStore OpenReader(HostReservationScope scope, IServingBrokerAnchor anchor) =>
        Open(scope, anchor, FileAccess.Read);

    internal bool InstallFirst(ServingBrokerBinding binding, Guid issuerEpoch, OperationHeadServingBrokerAnchor protectedAnchor,
        CatalogInitialGenesis genesis, SupervisedLaunchJournalHead initial)
    {
        if (!binding.IsValid() || binding.Scope != scope || binding.CatalogHead != genesis.Approval.Head ||
            issuerEpoch == Guid.Empty || binding.AppliedJournalDigest is not null ||
            binding.Applied.State.AppliedLaunch?.Operation != genesis.Operation ||
            binding.Applied.State.AppliedLaunch.Plan != genesis.Intent.Plan ||
            initial.Scope != scope || initial.Revision != SupervisedLaunchJournal.LastRevision) return false;

        var digest = genesis.Approval.Digest();
        var record = new ServingBrokerRecord(ServingBrokerRecord.CurrentFormat, scope, 0, null, issuerEpoch,
            binding, Open: false, Close: null, []);
        return _snapshots.InstallFirst(record, () => protectedAnchor.IsPristine(digest),
            candidate => protectedAnchor.TryInstall(digest, initial, candidate));
    }

    // The commissioned peer is read-only at the protected authority. This callable opens
    // the existing broker files with read access and cannot append or create an artifact.
    internal static Func<Guid, EnrolledSuccessorRetirement?> OpenRetirementReader(HostReservationScope scope,
        IServingBrokerAnchor anchor)
    {
        var reader = Open(scope, anchor, FileAccess.Read);
        return closeId => ServingBrokerLedger.ReadRetirement(scope, reader, closeId);
    }

    internal static Func<ServingBrokerSnapshot?> OpenSnapshotReader(HostReservationScope scope, IServingBrokerAnchor anchor)
    {
        var reader = Open(scope, anchor, FileAccess.Read);
        return reader.Read;
    }

    private static ServingBrokerFileStore Open(HostReservationScope scope, IServingBrokerAnchor anchor, FileAccess access)
    {
        if (!OperationHeadProtocol.IsScopeValid(scope))
            throw new ArgumentException("The broker store requires the commissioned reservation.", nameof(scope));

        var root = scope.AuthorityDirectory;
        var fencePath = Path.Combine(root, FenceName);
        return new(scope, Path.Combine(root, RecordsName), anchor,
            () => new FileStream(fencePath, FileMode.Open, access, FileShare.None), readOnly: access == FileAccess.Read);
    }

    public ServingBrokerSnapshot? Read() => _snapshots.Read() is { } snapshot
        ? new(snapshot.Record, snapshot.Head.Digest) : null;

    public bool TryAdvance(ServingBrokerSnapshot predecessor, ServingBrokerRecord next) =>
        _snapshots.Advance(new(scope, predecessor.Record.Revision, predecessor.Digest), next) is not null;
}
