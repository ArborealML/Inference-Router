using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Serialization;
using Arboreal.InferenceRouter.Lifecycle;

namespace Arboreal.InferenceRouter;

/// <summary>A rollback-resistant compare-and-commit head for one owned policy group.</summary>
/// <remarks>Successful reads returning null confirm that this group has no journal. A group-specific
/// unknown result throws. Report a known loss of the common authority with
/// <see cref="OwnedPolicyAuthorityUnavailableException"/>. All heads belong to the deployment's
/// single-writer and restore boundary, including observers of a previous store version.</remarks>
public interface IOwnedPolicyGroupHeadAuthority
{
    ValueTask<OwnedPolicyHead?> ReadAsync(Guid store, string owner, string group, CancellationToken cancellationToken);
    ValueTask<bool> CompareAndCommitAsync(Guid store, string owner, string group, OwnedPolicyHead? previous,
        OwnedPolicyHead proposed, CancellationToken cancellationToken);
}

internal interface IOwnedPolicyGroupEvidenceAuthority : IOwnedPolicyGroupHeadAuthority
{
    ValueTask<bool> CompareAndCommitEvidenceAsync(Guid store, string owner, string group, OwnedPolicyHead? previous,
        OwnedPolicyHead proposed, byte[] evidence, CancellationToken ct);
}

internal sealed record OwnedConfirmedGroupPolicy(long Revision, bool Sensitive);

internal sealed record OwnedGroupCommitEvidence(OwnedConfirmedGroupPolicy Policy, string? RootIntent,
    OwnedPolicyStore.MutationRecord[] Operations);

public sealed class OwnedPolicyAuthorityUnavailableException() : IOException("The policy authority is unavailable.");

internal sealed record OwnedSensitivityOutcome(string Operation, long Revision, bool Sensitive, long CurrentRevision,
    bool CurrentSensitive, int PossibleExposures);

internal sealed record VerifiedHumanSensitivityApproval(Guid Store, string Owner, string Group, string Operation,
    long ExpectedRevision, bool Sensitive, Guid Grant = default);

internal sealed record OwnedEffectivePolicy(Guid PolicyStore, long Revision, bool Sensitive, string AdmissionState, int UnresolvedAttempts,
    int MaximumUnresolvedAttempts,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? RecoveryRequired);

public sealed partial class OwnedPolicyStore
{
    internal const int MaxGroupOperations = 128;
    internal const int MaxGroupIntents = 128;
    private readonly ConcurrentDictionary<PolicyGroupKey, GroupJournal> _journals = new();
    private readonly object _grantGate = new();
    private IOwnedPolicyGroupHeadAuthority? _groupAuthority;
    private WriterFence? _writerFence;

    internal bool UsesGroupJournals => _groupAuthority is not null;
    private bool AuthorityAvailable => Volatile.Read(ref _unavailable) == 0 && (Volatile.Read(ref _writerFence)?.IsCurrent() ?? true);
    internal bool Available => AuthorityAvailable && !Volatile.Read(ref _disposing);

    // A prepared queued request owns this lease until its final retirement, even if the
    // router or its external store owner stops before the retirement worker runs.
    internal IDisposable? RetainWriterForRetirement() => EnterOperation();

    // Checked inside both first-write gates. The externally enrolled session must
    // answer locally and may only transition toward closure for this store.
    internal void BindWriterFence(Func<bool> isCurrent, Func<Func<bool>, bool> tryConsume)
    {
        if (Interlocked.CompareExchange(ref _writerFence, new(isCurrent, tryConsume), null) is not null)
            throw new InvalidOperationException("The owned writer fence is already bound.");
    }

    private sealed record WriterFence(Func<bool> IsCurrent, Func<Func<bool>, bool> TryConsume);

    /// <summary>Opens an owned store with independently confirmed, mutable policy groups.</summary>
    public static Task<OwnedPolicyStore> OpenWithGroupAuthorityAsync(string path, IOwnedPolicyHeadAuthority rootAuthority,
        IOwnedPolicyGroupHeadAuthority groupAuthority, bool initialize = false, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(groupAuthority);
        return OpenCoreAsync(path, rootAuthority, groupAuthority, initialize, cancellationToken);
    }

    private async ValueTask<OwnedPolicyGroup?> ResolveJournalAsync(OwnedPolicyGroup root, CancellationToken cancellationToken)
    {
        if (_groupAuthority is null) return root;
        var journal = _journals.GetOrAdd(root.Key, static _ => new());
        if (Volatile.Read(ref journal.View) is { } existing) return existing.Policy;
        await journal.Writer.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!Available) return null;
            if (journal.View is { } loaded) return loaded.Policy;
            if (journal.Uncertain) return null;
            try
            {
                var store = Volatile.Read(ref _current).Head.Store;
                var head = await _groupAuthority.ReadAsync(store, root.Owner, root.Group, cancellationToken).ConfigureAwait(false);
                var snapshot = new GroupSnapshot(1, store, 0, root, [], []);
                var confirmedPath = GroupPath(root.Key, proposed: false);
                if (head is not null)
                {
                    if (head.Store != store) throw new IOException("The policy group authority returned a different store.");
                    var confirmed = await RecoverSnapshotAsync(confirmedPath, GroupPath(root.Key, proposed: true), head,
                        cancellationToken).ConfigureAwait(false);
                    snapshot = JsonSerializer.Deserialize(confirmed, OwnedPolicyJsonContext.Default.GroupSnapshot)
                        ?? throw new IOException("The policy group journal is invalid.");
                    if (!ValidGroupSnapshot(root, head, snapshot)) throw new IOException("The policy group journal is invalid.");
                }
                else if (File.Exists(confirmedPath)) throw new IOException("The policy group authority has lost its confirmed head.");
                lock (journal.Gate)
                {
                    journal.Head = head;
                    Volatile.Write(ref journal.View, snapshot);
                }
                return Available ? snapshot.Policy : null;
            }
            catch (Exception error) when (OwnedPrivatePolicy.IsRecoverableAuthorityFailure(error))
            {
                FailJournal(journal, error);
                return null;
            }
        }
        finally { journal.Writer.Release(); }
    }

    internal OwnedEffectivePolicy? ReadEffectivePolicy(PolicyGroupKey key)
    {
        if (!_journals.TryGetValue(key, out var journal) || Volatile.Read(ref journal.View) is not { } snapshot) return null;
        var full = snapshot.Intents.Length >= MaxGroupIntents;
        var state = !Available || journal.Uncertain ? "uncertain" : journal.Fenced ? "pending" : full ? "quarantined" : "confirmed";
        return new(snapshot.Store, snapshot.Policy.Revision, snapshot.Policy.Sensitive, state, snapshot.Intents.Length, MaxGroupIntents,
            full ? "external_attempt_reconciliation" : null);
    }

    private bool IsCurrentInJournal(OwnedPolicyGroup group) => _journals.TryGetValue(group.Key, out var journal) &&
        !journal.Fenced && !journal.Uncertain && ReferenceEquals(Volatile.Read(ref journal.View)?.Policy, group);

    internal async ValueTask InitializeConfirmedGroupAsync(OwnedPolicyGroup group, CancellationToken ct)
    {
        using var operation = EnterOperation() ?? throw GroupUnavailable();
        if (!_journals.TryGetValue(group.Key, out var journal)) throw GroupUnavailable();
        await journal.Writer.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            GroupSnapshot current;
            lock (journal.Gate)
            {
                if (!Available || journal.Uncertain || journal.View is not { } snapshot) throw GroupUnavailable();
                if (journal.Head is not null) return;
                if (journal.Fenced) throw GroupUnavailable();
                current = snapshot;
            }
            await CommitGroupAsync(journal, null, current with { Sequence = 1 }, retiring: false, ct).ConfigureAwait(false);
        }
        finally { journal.Writer.Release(); }
    }

    internal static OwnedGroupCommitEvidence? ReadConfirmedGroupEvidence(byte[] evidence, OwnedPolicyHead head, string owner, string group)
    {
        if (evidence.Length is <= 0 or > MaxBytes || Digest(evidence) != head.Sha256) return null;
        try
        {
            var snapshot = JsonSerializer.Deserialize(evidence, OwnedPolicyJsonContext.Default.GroupSnapshot);
            return snapshot is { Version: 1, Policy: { Revision: > 0 } policy, Operations.Length: <= MaxGroupOperations } &&
                snapshot.Store == head.Store && snapshot.Sequence == head.Revision && policy.Owner == owner && policy.Group == group &&
                snapshot.Operations.Length < snapshot.Sequence && ValidOperationHistory(snapshot.Operations) &&
                snapshot.Intents is { Length: <= MaxGroupIntents } &&
                snapshot.Intents.All(static record => record is not null && Guid.TryParseExact(record.Attempt, "N", out _))
                ? new(new(policy.Revision, policy.Sensitive), policy.RootIntent, snapshot.Operations) : null;
        }
        catch (JsonException) { return null; }
    }

    private static bool ValidOperationHistory(MutationRecord[] operations)
    {
        if (operations.Length == 0) return true;
        var names = new HashSet<string>(StringComparer.Ordinal);
        return operations.All(record => record is not null && OwnedPrivatePolicy.IsIdentifier(record.Operation) &&
            names.Add(record.Operation));
    }

    internal bool IsNewLoweringIntent(OwnedPolicyGroup group, string operation, long expectedRevision)
    {
        if (!_journals.TryGetValue(group.Key, out var journal)) throw GroupUnavailable();
        lock (journal.Gate)
        {
            var current = journal.View ?? throw GroupUnavailable();
            if (!Available || journal.Uncertain) throw GroupUnavailable();
            if (Array.Find(current.Operations, record => record.Operation == operation) is { } stored)
            {
                _ = ReadOutcome(stored, current.Policy, expectedRevision, sensitive: false);
                return false;
            }
            RequireNewSensitivityOperation(journal, current, expectedRevision, sensitive: false);
            return true;
        }
    }

    internal ValueTask<OwnedSensitivityOutcome> EscalateAsync(OwnedPolicyGroup group, string operation,
        long expectedRevision, CancellationToken cancellationToken) =>
        ChangeSensitivityAsync(group, operation, expectedRevision, sensitive: true, cancellationToken);

    internal ValueTask<OwnedSensitivityOutcome> LowerAsync(OwnedPolicyGroup group, VerifiedHumanSensitivityApproval approval,
        CancellationToken cancellationToken)
    {
        if (approval.Store != Identity || approval.Owner != group.Owner || approval.Group != group.Group || approval.Sensitive ||
            approval.ExpectedRevision <= 0 || !OwnedPrivatePolicy.IsIdentifier(approval.Operation))
            throw RouterCore.ScopeRequired();
        return ChangeSensitivityAsync(group, approval.Operation, approval.ExpectedRevision, sensitive: false, cancellationToken, approval.Grant);
    }

    private async ValueTask<OwnedSensitivityOutcome> ChangeSensitivityAsync(OwnedPolicyGroup group, string operation,
        long expectedRevision, bool sensitive, CancellationToken cancellationToken, Guid grant = default)
    {
        if (_groupAuthority is null) throw new RouterRequestException("policy_capability_unavailable", "sensitivity changes are unavailable");
        using var storeOperation = EnterOperation() ?? throw GroupUnavailable();
        if (!_journals.TryGetValue(group.Key, out var journal)) throw GroupUnavailable();
        GroupSnapshot current;
        OwnedPolicyHead? prior;
        OwnedPolicyAttempt[] consumed;
        int exposures;
        lock (journal.Gate)
        {
            current = journal.View ?? throw GroupUnavailable();
            if (!Available || journal.Uncertain) throw GroupUnavailable();
            if (Array.Find(current.Operations, record => record.Operation == operation) is { } stored)
                return ReadOutcome(stored, current.Policy, expectedRevision, sensitive, grant);
            RequireNewSensitivityOperation(journal, current, expectedRevision, sensitive);
            journal.Fenced = true;
            var escalating = sensitive && !current.Policy.Sensitive;
            consumed = !escalating ? [] :
                [.. journal.Active.Values.Where(static attempt => attempt.Consumed && !attempt.TerminalObserved)];
            // A persisted intent without a live witness may have been used by the prior process.
            exposures = !escalating ? 0 : current.Intents.Count(intent =>
                !journal.Active.TryGetValue(intent.Attempt, out var active) || active.Consumed && !active.TerminalObserved);
        }

        try
        {
            foreach (var attempt in consumed) attempt.RequestCancellation();
            await journal.Writer.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                lock (journal.Gate)
                {
                    current = journal.View ?? throw GroupUnavailable();
                    prior = journal.Head;
                    if (!Available || journal.Uncertain) throw GroupUnavailable();
                }
                var effective = current.Policy.Sensitive == sensitive ? current.Policy : current.Policy with
                {
                    Revision = checked(current.Policy.Revision + 1), Sensitive = sensitive,
                };
                var record = new MutationRecord(operation, expectedRevision, effective.Revision, exposures, Lowered: !sensitive, grant);
                var proposed = current with { Sequence = checked(current.Sequence + 1), Policy = effective,
                    Operations = [.. current.Operations, record] };
                await CommitGroupAsync(journal, prior, proposed, retiring: false, cancellationToken).ConfigureAwait(false);
                return ReadOutcome(record, effective, expectedRevision, sensitive, grant);
            }
            finally { journal.Writer.Release(); }
        }
        finally
        {
            lock (journal.Gate) journal.Fenced = false;
        }
    }

    internal async ValueTask RecordIntentAsync(OwnedPolicyAttempt attempt, CancellationToken cancellationToken)
    {
        using var operation = EnterOperation() ?? throw GroupUnavailable();
        if (!_journals.TryGetValue(attempt.Key, out var journal)) throw GroupUnavailable();
        await journal.Writer.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            GroupSnapshot current;
            OwnedPolicyHead? prior;
            lock (journal.Gate)
            {
                if (!IsCurrent(attempt.Policy.Group)) throw GroupUnavailable();
                current = journal.View!;
                prior = journal.Head;
                if (current.Intents.Length >= MaxGroupIntents)
                    throw new RouterRequestException("policy_journal_quarantined", "the owned attempt journal requires external reconciliation");
                journal.Active[attempt.Record.Attempt] = attempt;
            }
            var proposed = current with { Sequence = checked(current.Sequence + 1), Intents = [.. current.Intents, attempt.Record] };
            await CommitGroupAsync(journal, prior, proposed, retiring: false, cancellationToken).ConfigureAwait(false);
        }
        finally { journal.Writer.Release(); }
    }

    // The caller already holds a durable, independently
    // scoped reservation. The callback is a local one-use decision with no I/O.
    internal bool TryConsumeCommercialAuthorization(OwnedPolicyGroup group, Func<bool> consume)
    {
        if (group.Sensitive || !_journals.TryGetValue(group.Key, out var journal)) return false;
        lock (_grantGate)
        lock (journal.Gate)
            return Available && IsCurrentInJournal(group) && consume();
    }

    internal void ClaimIntent(OwnedPrivateAttempt attempt, CancellationToken cancellationToken)
    {
        if (TryClaimIntent(attempt, static () => true, cancellationToken)) return;
        cancellationToken.ThrowIfCancellationRequested();
        throw GroupUnavailable();
    }

    internal bool TryClaimIntent(OwnedPolicyAttempt attempt, Func<bool> use, CancellationToken cancellationToken)
    {
        if (!_journals.TryGetValue(attempt.Key, out var journal)) return false;
        lock (_grantGate)
        lock (journal.Gate)
        {
            if (!IsCurrent(attempt.Policy.Group) || !ReferenceEquals(journal.Active.GetValueOrDefault(attempt.Record.Attempt), attempt) ||
                journal.View?.Intents.Any(intent => intent.Attempt == attempt.Record.Attempt) != true || attempt.Consumed)
                return false;
            return Volatile.Read(ref _writerFence)?.TryConsume(Consume) ?? Consume();
        }

        bool Consume()
        {
            if (cancellationToken.IsCancellationRequested || !use()) return false;
            attempt.Consume();
            return true;
        }
    }

    internal async Task FinishIntentAsync(OwnedPolicyAttempt attempt)
    {
        if (!_journals.TryGetValue(attempt.Key, out var journal)) return;
        await journal.Writer.WaitAsync().ConfigureAwait(false);
        try
        {
            GroupSnapshot current;
            OwnedPolicyHead? prior;
            lock (journal.Gate)
            {
                if (!journal.Active.Remove(attempt.Record.Attempt) || !AuthorityAvailable || journal.Uncertain ||
                    journal.View is not { } view || attempt.Consumed && !attempt.TerminalObserved) return;
                current = view;
                prior = journal.Head;
            }
            if (!current.Intents.Any(intent => intent.Attempt == attempt.Record.Attempt)) return;
            var proposed = current with { Sequence = checked(current.Sequence + 1),
                Intents = Array.FindAll(current.Intents, intent => intent.Attempt != attempt.Record.Attempt) };
            try { await CommitGroupAsync(journal, prior, proposed, retiring: true, CancellationToken.None).ConfigureAwait(false); }
            catch (RouterRequestException) { /* Journal is fenced. Preserve the unresolved intent on disk. */ }
        }
        finally { journal.Writer.Release(); }
    }

    internal async ValueTask<bool> FinishManagerIntentAsync(ManagerOffer offer, string frameSha256, CancellationToken ct)
    {
        if (offer.Authorization is not { } authorization || authorization.PolicyStore != Identity ||
            !_journals.TryGetValue(new(authorization.Owner, authorization.Group), out var journal)) return false;
        using var operation = EnterOperation();
        if (operation is null) return false;
        var record = new AttemptRecord(offer.Operation.ToString("N"), offer.Ticket, offer.Recipe.Engine,
            authorization.PolicyRevision, frameSha256);
        await journal.Writer.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            GroupSnapshot current;
            OwnedPolicyHead? prior;
            lock (journal.Gate)
            {
                if (!AuthorityAvailable || journal.Uncertain || journal.View is not { } view) return false;
                current = view;
                prior = journal.Head;
            }
            var saved = Array.Find(current.Intents, item => item.Attempt == record.Attempt);
            if (saved is null) return true;
            if (saved != record) return false;
            var proposed = current with { Sequence = checked(current.Sequence + 1),
                Intents = Array.FindAll(current.Intents, item => item.Attempt != record.Attempt) };
            await CommitGroupAsync(journal, prior, proposed, retiring: true, ct).ConfigureAwait(false);
            return true;
        }
        catch (RouterRequestException) { return false; }
        finally { journal.Writer.Release(); }
    }

    private async Task CommitGroupAsync(GroupJournal journal, OwnedPolicyHead? previous, GroupSnapshot proposed,
        bool retiring, CancellationToken cancellationToken)
    {
        try
        {
            var bytes = JsonSerializer.SerializeToUtf8Bytes(proposed, OwnedPolicyJsonContext.Default.GroupSnapshot);
            if (bytes.Length > MaxBytes) throw new IOException("The policy group journal is full.");
            var key = proposed.Policy.Key;
            var pending = GroupPath(key, proposed: true);
            var confirmed = GroupPath(key, proposed: false);
            var head = new OwnedPolicyHead(proposed.Store, proposed.Sequence, Digest(bytes));
            await WriteSnapshotAsync(pending, bytes, overwrite: true, cancellationToken).ConfigureAwait(false);
            var accepted = _groupAuthority is IOwnedPolicyGroupEvidenceAuthority withEvidence
                ? await withEvidence.CompareAndCommitEvidenceAsync(proposed.Store, key.Owner, key.Group, previous, head,
                    bytes, cancellationToken).ConfigureAwait(false)
                : await _groupAuthority!.CompareAndCommitAsync(proposed.Store, key.Owner, key.Group, previous, head,
                    cancellationToken).ConfigureAwait(false);
            if (!accepted)
                throw new IOException("The policy group authority rejected its predecessor.");
            if (!AuthorityAvailable || !retiring && !Available) throw GroupUnavailable();
            Promote(pending, confirmed);
            lock (journal.Gate)
            {
                if (!AuthorityAvailable || !retiring && !Available) throw GroupUnavailable();
                journal.Head = head;
                Volatile.Write(ref journal.View, proposed);
            }
        }
        catch (Exception error) when (OwnedPrivatePolicy.IsRecoverableAuthorityFailure(error))
        {
            FailJournal(journal, error);
            throw GroupUnavailable();
        }
    }

    private void FailJournal(GroupJournal journal, Exception error)
    {
        if (error is OwnedPolicyAuthorityUnavailableException) CloseGrantsGlobally();
        lock (journal.Gate) journal.Uncertain = true;
    }

    private void CloseGrantsGlobally()
    {
        lock (_grantGate) Volatile.Write(ref _unavailable, 1);
    }

    private string GroupPath(PolicyGroupKey key, bool proposed) => _path + "." + key.Group + (proposed ? ".proposed" : ".confirmed");

    private static async Task<byte[]?> ReadHeadBytesAsync(string path, OwnedPolicyHead head, CancellationToken cancellationToken)
    {
        if (!File.Exists(path)) return null;
        var bytes = await ReadAsync(path, cancellationToken).ConfigureAwait(false);
        return Digest(bytes) == head.Sha256 ? bytes : null;
    }

    private static bool ValidGroupSnapshot(OwnedPolicyGroup root, OwnedPolicyHead head, GroupSnapshot snapshot) =>
        snapshot.Version == 1 && snapshot.Sequence > 0 && snapshot.Sequence == head.Revision && snapshot.Store == head.Store &&
        snapshot.Policy is { } policy && policy.Key == root.Key && policy.RootIntent == root.RootIntent &&
        policy.Revision >= root.Revision && policy.Deny is not null && policy.Deny.SequenceEqual(root.Deny) &&
        (root.Allow is null ? policy.Allow is null : policy.Allow?.SequenceEqual(root.Allow) == true) &&
        snapshot.Operations is { Length: <= MaxGroupOperations } && snapshot.Intents is { Length: <= MaxGroupIntents } &&
        snapshot.Intents.All(static record => record is not null && Guid.TryParseExact(record.Attempt, "N", out _)) &&
        snapshot.Operations.All(static record => record is not null && OwnedPrivatePolicy.IsIdentifier(record.Operation));

    private static OwnedSensitivityOutcome ReadOutcome(MutationRecord record, OwnedPolicyGroup current, long expectedRevision,
        bool sensitive, Guid? grant = null)
    {
        var storedSensitive = !record.Lowered;
        if (record.ExpectedRevision != expectedRevision || storedSensitive != sensitive ||
            grant is { } requiredGrant && record.Grant != requiredGrant) throw OperationConflict();
        return new(record.Operation, record.Revision, storedSensitive, current.Revision, current.Sensitive, record.PossibleExposures);
    }

    private static RouterRequestException OperationConflict() =>
        new("policy_revision_conflict", "the expected revision or operation does not match");

    private static void RequireNewSensitivityOperation(GroupJournal journal, GroupSnapshot current, long expectedRevision, bool sensitive)
    {
        if (journal.Fenced) throw new RouterRequestException("policy_transition_pending", "a policy transition is pending");
        if (current.Policy.Revision != expectedRevision) throw OperationConflict();
        if (!sensitive && !current.Policy.Sensitive)
            throw new RouterRequestException("policy_revision_conflict", "the current policy is already insensitive");
        if (current.Operations.Length >= MaxGroupOperations)
            throw new RouterRequestException("policy_journal_full", "the policy operation journal is full");
    }

    private static RouterRequestException GroupUnavailable() =>
        new("policy_group_unavailable", "the authorized policy group is unavailable");

    private sealed class GroupJournal : IDisposable
    {
        internal readonly object Gate = new();
        internal readonly SemaphoreSlim Writer = new(1);
        internal readonly Dictionary<string, OwnedPolicyAttempt> Active = new(StringComparer.Ordinal);
        internal GroupSnapshot? View;
        internal OwnedPolicyHead? Head;
        internal volatile bool Fenced;
        internal volatile bool Uncertain;
        public void Dispose() => Writer.Dispose();
    }

    internal sealed record GroupSnapshot([property: JsonRequired] int Version, [property: JsonRequired] Guid Store,
        [property: JsonRequired] long Sequence, [property: JsonRequired] OwnedPolicyGroup Policy,
        [property: JsonRequired] MutationRecord[] Operations, [property: JsonRequired] AttemptRecord[] Intents);

    internal sealed record MutationRecord([property: JsonRequired] string Operation, [property: JsonRequired] long ExpectedRevision,
        [property: JsonRequired] long Revision, [property: JsonRequired] int PossibleExposures,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool Lowered = false,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] Guid Grant = default);

    internal sealed record AttemptRecord([property: JsonRequired] string Attempt, [property: JsonRequired] string Ticket,
        [property: JsonRequired] string Engine, [property: JsonRequired] long PolicyRevision, [property: JsonRequired] string Fingerprint);
}
