using System.Collections.Concurrent;
using System.Collections.Frozen;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using Arboreal.InferenceRouter.Lifecycle;

namespace Arboreal.InferenceRouter.Server;

internal enum WorkstationConversationKind { Fresh = 1, Legacy = 2 }

internal sealed record WorkstationProofs(string Bootstrap, string Read, string Escalation, string Inference,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Lowering = null)
{
    internal string[] Digests() => Lowering is null ? [Bootstrap, Read, Escalation, Inference] : [Bootstrap, Read, Escalation, Inference, Lowering];

    internal bool IsValid()
    {
        var digests = Digests();
        return digests.All(OperationHeadProtocol.IsCanonicalDigest) && digests.Distinct(StringComparer.Ordinal).Count() == digests.Length;
    }
}

internal sealed record WorkstationCaller(Guid Session, string Owner, WorkstationProofs Proofs, WorkstationConversationKind Kind,
    string? Group = null, long? RootProofRevision = null)
{
    internal bool IsValid() => Session != Guid.Empty && OwnedPrivatePolicy.IsIdentifier(Owner) &&
        Proofs is not null && Proofs.IsValid() && Kind is WorkstationConversationKind.Fresh or WorkstationConversationKind.Legacy &&
        (Group is null ? RootProofRevision is null :
            RootProofRevision is > 0 && Guid.TryParseExact(Group, "N", out var parsed) && parsed.ToString("N") == Group);

    internal VerifiedInferenceScope? Scope(string digest, string privateEngine)
    {
        if (digest == Proofs.Bootstrap)
            return new(Owner, OwnedInferencePermission.CreateRoot | OwnedInferencePermission.Read,
                newRootIntent: Session.ToString("N"), allow: [privateEngine], newRootSensitive: Kind == WorkstationConversationKind.Legacy);
        if (Group is null || !Proofs.Digests().Contains(digest, StringComparer.Ordinal)) return null;
        var permission = digest == Proofs.Inference
            ? OwnedInferencePermission.Inference
            : digest == Proofs.Read ? OwnedInferencePermission.Read : digest == Proofs.Lowering
                ? OwnedInferencePermission.LowerSensitivity : OwnedInferencePermission.EscalateSensitivity;
        return new(Owner, permission, existingGroup: Group, allow: [privateEngine]);
    }
}

internal sealed record WorkstationRootState(Guid Domain, OwnedPolicyHead? Head);
internal sealed record WorkstationCallerState(Guid Domain, WorkstationCaller[] Callers);
internal sealed record WorkstationGroupState(Guid Domain, Guid Store, string Owner, string Group, OwnedPolicyHead? Head,
    WorkstationLowering[] Lowerings, OwnedConfirmedGroupPolicy? Effective = null, Guid InitialSession = default,
    long InitialPolicyRevision = 0,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] WorkstationPolicyHistory? History = null);
internal sealed record WorkstationLowering(CommercialSensitivityIntent Intent, bool Approved,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] long? AppliedRevision = null);

[JsonSourceGenerationOptions(UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow, AllowDuplicateProperties = false,
    RespectNullableAnnotations = true, RespectRequiredConstructorParameters = true)]
[JsonSerializable(typeof(WorkstationRootState))]
[JsonSerializable(typeof(WorkstationCallerState))]
[JsonSerializable(typeof(WorkstationGroupState))]
internal sealed partial class WorkstationPolicyStateJson : JsonSerializerContext;

// All state in this directory belongs to the independent authority, outside the router's restore domain.
// Keep the singleton lock for the process lifetime. Per-group persistence never takes the caller/root locks.
internal sealed class WorkstationPolicyState : IOwnedPolicyHeadAuthority, IOwnedPolicyGroupEvidenceAuthority, IDisposable
{
    private const int MaxCallers = 4096;
    internal const int MaxGroups = 4096;
    private const int MaxLowerings = 8;
    private const int MaxFileBytes = 2 * 1024 * 1024;
    private const string GroupPrefix = "group-";
    private const string GroupSuffix = ".json";
    private static WorkstationPolicyStateJson Json => WorkstationPolicyStateJson.Default;
    private readonly string _directory;
    private readonly FileStream _ownership;
    private readonly Cell<WorkstationRootState> _root;
    private readonly Cell<WorkstationCallerState> _callers;
    private readonly Guid _loweringGrant;
    private readonly ConcurrentDictionary<PolicyGroupKey, Cell<WorkstationGroupState>> _groups;
    private readonly object _groupEnrollment = new();
    private FrozenDictionary<string, WorkstationCaller> _proofs;
    internal Func<Task>? BeforeCallerBindingCommitForTests;

    private WorkstationPolicyState(string directory, FileStream ownership, Guid loweringGrant, WorkstationRootState root,
        WorkstationCallerState callers, Dictionary<PolicyGroupKey, Cell<WorkstationGroupState>> groups)
    {
        _directory = directory;
        _ownership = ownership;
        _loweringGrant = loweringGrant;
        _root = new(Path.Combine(directory, "policy-root.json"), root);
        _callers = new(Path.Combine(directory, "policy-callers.json"), callers);
        _proofs = Proofs(callers);
        _groups = new(groups);
    }

    internal Guid Domain => _root.Read().Domain;

    [System.Diagnostics.CodeAnalysis.SuppressMessage("Microsoft.Reliability", "CA2000:Dispose objects before losing scope",
        Justification = "The authority retains the exclusive lock and disposes it when it stops.")]
    [System.Diagnostics.CodeAnalysis.SuppressMessage("IDisposableAnalyzers.Correctness", "IDISP001:Dispose created",
        Justification = "The authority retains the exclusive lock and disposes it when it stops.")]
    internal static async Task<WorkstationPolicyState> OpenAsync(string directory, Guid domain, Guid loweringGrant,
        bool initialize, CancellationToken ct, Func<string, bool, byte[]?>? readLegacy = null)
    {
        if (!OperatingSystem.IsLinux() || domain == Guid.Empty || loweringGrant == Guid.Empty || !ProtectedIngressStartup.IsCanonicalPath(directory) ||
            File.GetUnixFileMode(directory) != (UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute))
            throw Unavailable();
        var ownership = new FileStream(Path.Combine(directory, "policy-writer.lock"), FileMode.OpenOrCreate,
            FileAccess.ReadWrite, FileShare.None);
        try
        {
            var rootPath = Path.Combine(directory, "policy-root.json");
            var callersPath = Path.Combine(directory, "policy-callers.json");
            var groupFiles = Directory.GetFiles(directory, GroupPrefix + "*" + GroupSuffix);
            if (groupFiles.Length > MaxGroups) throw Unavailable();
            if (initialize)
            {
                if (readLegacy is not null || File.Exists(rootPath) || File.Exists(callersPath) || groupFiles.Length != 0) throw Unavailable();
                await PublishAsync(callersPath, new(domain, []), Json.WorkstationCallerState, false, ct).ConfigureAwait(false);
                await PublishAsync(rootPath, new(domain, null), Json.WorkstationRootState, false, ct).ConfigureAwait(false);
            }
            var root = await ReadAsync(rootPath, Json.WorkstationRootState, ct).ConfigureAwait(false);
            var callers = await ReadAsync(callersPath, Json.WorkstationCallerState, ct).ConfigureAwait(false);
            if (root.Domain != domain || root.Head is { } rootHead && !ValidHead(rootHead) ||
                callers.Domain != domain || callers.Callers is not { Length: <= MaxCallers } ||
                callers.Callers.Any(caller => caller is null || !caller.IsValid()) ||
                callers.Callers.Any(caller => caller.RootProofRevision is { } revision && (root.Head is null || revision > root.Head.Revision)) ||
                callers.Callers.Where(static caller => caller.Group is not null).GroupBy(static caller => caller.Group, StringComparer.Ordinal)
                    .Any(static records => records.Count() != 1) ||
                callers.Callers.Select(caller => caller.Session).Distinct().Count() != callers.Callers.Length ||
                callers.Callers.SelectMany(caller => caller.Proofs.Digests()).Distinct(StringComparer.Ordinal).Count() != callers.Callers.Sum(static caller => caller.Proofs.Digests().Length))
                throw Unavailable();
            var groups = new Dictionary<PolicyGroupKey, Cell<WorkstationGroupState>>();
            foreach (var path in groupFiles)
            {
                var group = await ReadAsync(path, Json.WorkstationGroupState, ct).ConfigureAwait(false);
                var key = new PolicyGroupKey(group.Owner, group.Group);
                if (group.Domain != domain || root.Head is not { } head || head.Store != group.Store || !ValidGroup(key) ||
                    GroupPath(directory, key) != path || group.Head is not { } groupHead || !ValidHead(groupHead) ||
                    groupHead.Store != group.Store || group.Effective is not { Revision: > 0 } || group.Lowerings is not { Length: <= MaxLowerings } ||
                    group.InitialSession == Guid.Empty || group.InitialPolicyRevision <= 0 ||
                    group.InitialPolicyRevision > group.Effective.Revision || group.InitialPolicyRevision > head.Revision ||
                    Array.Find(callers.Callers, caller => caller.Session == group.InitialSession && caller.Owner == group.Owner) is not { } initial ||
                    group.Lowerings.Any(item => item is null || item.Intent is not { } intent || !ValidIntent(intent, group, loweringGrant) ||
                        item.AppliedRevision is { } applied &&
                        (!item.Approved || item.Intent.ExpectedRevision == long.MaxValue || applied != item.Intent.ExpectedRevision + 1 ||
                            applied > group.Effective.Revision)))
                    throw Unavailable();
                if (group.History is null)
                {
                    if (readLegacy is null) throw Unavailable();
                    var history = ReadLegacyHistory(group, groupHead, initial, loweringGrant, readLegacy) ?? throw Unavailable();
                    group = group with { History = history };
                    await PublishAsync(path, group, Json.WorkstationGroupState, overwrite: true, ct).ConfigureAwait(false);
                }
                if (!group.History.IsValid(groupHead.Revision) || !groups.TryAdd(key, new(path, group))) throw Unavailable();
            }
            if (callers.Callers.Any(caller => caller.Group is { } group &&
                (!groups.TryGetValue(new(caller.Owner, group), out var cell) || cell.Read().InitialSession != caller.Session)))
                throw Unavailable();
            return new(directory, ownership, loweringGrant, root, callers, groups);
        }
        catch
        {
            await ownership.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    private static WorkstationPolicyHistory? ReadLegacyHistory(WorkstationGroupState group, OwnedPolicyHead head,
        WorkstationCaller initial, Guid loweringGrant, Func<string, bool, byte[]?> read)
    {
        var evidence = ReadSnapshot(proposed: false) ?? ReadSnapshot(proposed: true);
        if (evidence is null || evidence.RootIntent != initial.Session.ToString("N") || evidence.Policy != group.Effective) return null;
        var effective = new OwnedConfirmedGroupPolicy(group.InitialPolicyRevision, initial.Kind == WorkstationConversationKind.Legacy);
        foreach (var operation in evidence.Operations)
        {
            if (WorkstationPolicyHistory.Apply(effective, operation, loweringGrant) is not { } next) return null;
            effective = next;
        }
        if (effective != group.Effective || group.Lowerings.Any(row => row.AppliedRevision is { } revision &&
            !evidence.Operations.Any(record => record.Lowered && record.Operation == row.Intent.Operation &&
                record.ExpectedRevision == row.Intent.ExpectedRevision && record.Revision == revision && record.Grant == row.Intent.Grant)))
            return null;
        return WorkstationPolicyHistory.Capture(evidence.Operations);

        OwnedGroupCommitEvidence? ReadSnapshot(bool proposed) => read(group.Group, proposed) is { } bytes
            ? OwnedPolicyStore.ReadConfirmedGroupEvidence(bytes, head, group.Owner, group.Group)
            : null;
    }

    internal WorkstationCaller? FindCaller(string proofSha256)
    {
        _ = _callers.Read();
        return Volatile.Read(ref _proofs).GetValueOrDefault(proofSha256);
    }

    internal async ValueTask<bool> BindCallerAsync(WorkstationCaller caller, CancellationToken ct)
    {
        if (!caller.IsValid() || caller.Group is not null) return false;
        await _callers.Writer.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var current = _callers.Read();
            if (Array.Find(current.Callers, row => row.Session == caller.Session) is { } prior)
                return prior with { Group = null, RootProofRevision = null } == caller;
            if (current.Callers.Length == MaxCallers || caller.Proofs.Digests().Any(proof => FindCaller(proof) is not null)) return false;
            var next = current with { Callers = [.. current.Callers, caller] };
            var proofs = Proofs(next);
            await _callers.CommitAsync(next, Json.WorkstationCallerState, ct).ConfigureAwait(false);
            Volatile.Write(ref _proofs, proofs);
            return true;
        }
        finally { _callers.Writer.Release(); }
    }

    internal async ValueTask<bool> ConfirmCallerAsync(Guid session, Guid store, string owner, string group, string privateEngine,
        byte[] rootEvidence, CancellationToken ct)
    {
        var key = new PolicyGroupKey(owner, group);
        ValidateGroupScope(store, key);
        await _root.Writer.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_root.Read().Head is not { } root || root.Store != store) return false;
            await _callers.Writer.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                var current = _callers.Read();
                var caller = Array.Find(current.Callers, row => row.Session == session && row.Owner == owner);
                if (caller is null || current.Callers.Any(row => row.Group == group && row.Session != session)) return false;
                if (_groups.GetValueOrDefault(key)?.Read() is not
                    { InitialSession: var initial, InitialPolicyRevision: var initialRevision, Effective: { } policy } || initial != session)
                    return false;
                var initialPolicy = new OwnedConfirmedGroupPolicy(initialRevision, caller.Kind == WorkstationConversationKind.Legacy);
                if (!OwnedPolicyStore.ProvesRoot(rootEvidence, root, owner, session.ToString("N"), group, privateEngine, initialPolicy))
                    return false;
                if (caller.Group is not null) return caller.Group == group;
                if (policy != initialPolicy) return false;
                var next = current with
                {
                    Callers = [.. current.Callers.Select(row => row == caller ? row with { Group = group, RootProofRevision = root.Revision } : row)],
                };
                var proofs = Proofs(next);
                if (BeforeCallerBindingCommitForTests is { } before) await before().ConfigureAwait(false);
                await _callers.CommitAsync(next, Json.WorkstationCallerState, ct).ConfigureAwait(false);
                Volatile.Write(ref _proofs, proofs);
                return true;
            }
            finally { _callers.Writer.Release(); }
        }
        finally { _root.Writer.Release(); }
    }

    public ValueTask<OwnedPolicyHead?> ReadAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        return ValueTask.FromResult(_root.Read().Head);
    }

    public async ValueTask<bool> CompareAndCommitAsync(OwnedPolicyHead? previous, OwnedPolicyHead proposed, CancellationToken ct)
    {
        await _root.Writer.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var current = _root.Read();
            if (current.Head != previous || !Advances(previous, proposed)) return false;
            await _root.CommitAsync(current with { Head = proposed }, Json.WorkstationRootState, ct).ConfigureAwait(false);
            return true;
        }
        finally { _root.Writer.Release(); }
    }

    public ValueTask<OwnedPolicyHead?> ReadAsync(Guid store, string owner, string group, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var key = new PolicyGroupKey(owner, group);
        ValidateGroupScope(store, key);
        return ValueTask.FromResult(_groups.GetValueOrDefault(key)?.Read().Head);
    }

    ValueTask<bool> IOwnedPolicyGroupHeadAuthority.CompareAndCommitAsync(Guid store, string owner, string group, OwnedPolicyHead? previous,
        OwnedPolicyHead proposed, CancellationToken ct) => ValueTask.FromResult(false);

    public async ValueTask<bool> CompareAndCommitEvidenceAsync(Guid store, string owner, string group, OwnedPolicyHead? previous,
        OwnedPolicyHead proposed, byte[] evidence, CancellationToken ct)
    {
        var key = new PolicyGroupKey(owner, group);
        ValidateGroupScope(store, key);
        if (proposed.Store != store || !Advances(previous, proposed) ||
            OwnedPolicyStore.ReadConfirmedGroupEvidence(evidence, proposed, owner, group) is not { } commit ||
            !Guid.TryParseExact(commit.RootIntent, "N", out var session) || session.ToString("N") != commit.RootIntent) return false;
        var cell = GetGroup(store, key);
        await cell.Writer.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var current = cell.Read();
            if (current.Head != previous || current.Effective is not null && current.InitialSession != session) return false;
            var effective = commit.Policy;
            var lowerings = current.Lowerings;
            var initialRevision = current.InitialPolicyRevision;
            var operations = commit.Operations;
            var history = current.History;
            if (current.Effective is not { } prior)
            {
                if (Array.Find(_callers.Read().Callers, row => row.Session == session && row.Owner == owner) is not { } caller ||
                    caller.Group is not null || _root.Read().Head is not { } root || effective.Revision > root.Revision ||
                    effective.Sensitive != (caller.Kind == WorkstationConversationKind.Legacy) || operations.Length != 0)
                    return false;
                initialRevision = effective.Revision;
                history = WorkstationPolicyHistory.Capture(operations);
            }
            else
            {
                if (history is null || operations.Length < history.Count || operations.Length > history.Count + 1 ||
                    WorkstationPolicyHistory.Capture(operations.AsSpan(0, history.Count)) != history) return false;
                if (operations.Length == history.Count)
                {
                    if (effective != prior) return false;
                }
                else
                {
                    var mutation = operations[^1];
                    if (WorkstationPolicyHistory.Apply(prior, mutation, _loweringGrant) != effective ||
                        !_callers.Read().Callers.Any(row => row.Group == group && row.Owner == owner)) return false;
                    if (mutation.Lowered)
                    {
                        var intent = new CommercialSensitivityIntent(store, mutation.Grant, owner, group,
                            mutation.Operation, mutation.ExpectedRevision, Sensitive: false);
                        if (Array.Find(lowerings, row => row.Approved && row.AppliedRevision is null && row.Intent == intent) is not { } approval)
                            return false;
                        lowerings = [.. lowerings.Select(row => row == approval ? row with { AppliedRevision = effective.Revision } : row)];
                    }
                    history = WorkstationPolicyHistory.Capture(operations);
                }
            }
            await cell.CommitAsync(current with { Head = proposed, Effective = effective, Lowerings = lowerings,
                InitialSession = session, InitialPolicyRevision = initialRevision, History = history }, Json.WorkstationGroupState, ct)
                .ConfigureAwait(false);
            return true;
        }
        finally { cell.Writer.Release(); }
    }

    internal async ValueTask<bool> RecordLoweringAsync(CommercialSensitivityIntent intent, CancellationToken ct) =>
        await ChangeLoweringAsync(intent, WorkstationLoweringAction.Request, ct).ConfigureAwait(false);

    internal async ValueTask<bool> ApproveLoweringAsync(CommercialSensitivityIntent intent, CancellationToken ct) =>
        await ChangeLoweringAsync(intent, WorkstationLoweringAction.Approve, ct).ConfigureAwait(false);

    internal async ValueTask<bool> AcknowledgeLoweringAsync(CommercialSensitivityIntent intent, CancellationToken ct) =>
        await ChangeLoweringAsync(intent, WorkstationLoweringAction.Acknowledge, ct).ConfigureAwait(false);

    internal IEnumerable<WorkstationLowering> ReadLowerings() =>
        _groups.Values.SelectMany(cell => cell.Confirmed() is { } group
            ? group.Lowerings.Where(row => IsDeliveryEligible(group, row))
            : []);

    internal IEnumerable<(PolicyGroupKey Group, CommercialSensitivityIntent? Intent)> ReadApprovedForDelivery(
        Func<PolicyGroupKey, CommercialSensitivityIntent?> selected)
    {
        foreach (var (key, cell) in _groups)
        {
            CommercialSensitivityIntent? next = null;
            if (cell.Confirmed() is { } group)
            {
                var preferred = selected(key);
                foreach (var row in group.Lowerings)
                {
                    if (!row.Approved || !IsDeliveryEligible(group, row)) continue;
                    next ??= row.Intent;
                    if (row.Intent != preferred) continue;
                    next = row.Intent;
                    break;
                }
            }
            yield return (key, next);
        }
    }

    private static bool IsDeliveryEligible(WorkstationGroupState group, WorkstationLowering row) =>
        row.AppliedRevision is not null || group.Effective is { Sensitive: true } current &&
        current.Revision == row.Intent.ExpectedRevision;

    private enum WorkstationLoweringAction { Request, Approve, Acknowledge }

    private async ValueTask<bool> ChangeLoweringAsync(CommercialSensitivityIntent intent, WorkstationLoweringAction action, CancellationToken ct)
    {
        var key = new PolicyGroupKey(intent.Owner, intent.Group);
        ValidateGroupScope(intent.PolicyStore, key);
        if (!_groups.TryGetValue(key, out var cell)) return false;
        await cell.Writer.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var current = cell.Read();
            if (current.Head is null || !ValidIntent(intent, current, _loweringGrant) ||
                !_callers.Read().Callers.Any(row => row.Group == key.Group && row.Owner == key.Owner)) return false;
            if (action != WorkstationLoweringAction.Acknowledge &&
                (current.Effective is not { Sensitive: true } effective || effective.Revision != intent.ExpectedRevision)) return false;
            var prior = Array.Find(current.Lowerings, row => row.Intent.Operation == intent.Operation);
            if (prior is not null && prior.Intent != intent) return false;
            WorkstationLowering[] next;
            switch (action)
            {
                case WorkstationLoweringAction.Request:
                    if (prior is not null) return true;
                    var valid = current.Lowerings.Where(row => row.AppliedRevision is not null ||
                        row.Intent.ExpectedRevision >= intent.ExpectedRevision).ToArray();
                    if (valid.Length >= MaxLowerings || valid.Any(row => row.Intent.ExpectedRevision > intent.ExpectedRevision)) return false;
                    next = [.. valid, new(intent, Approved: false)];
                    break;
                case WorkstationLoweringAction.Approve:
                    if (prior is null) return false;
                    if (prior.Approved) return true;
                    next = [.. current.Lowerings.Select(row => row == prior ? row with { Approved = true } : row)];
                    break;
                case WorkstationLoweringAction.Acknowledge:
                    if (prior is not { Approved: true, AppliedRevision: not null }) return false;
                    next = [.. current.Lowerings.Where(row => row != prior)];
                    break;
                default:
                    throw new InvalidOperationException();
            }
            await cell.CommitAsync(current with { Lowerings = next }, Json.WorkstationGroupState, ct).ConfigureAwait(false);
            return true;
        }
        finally { cell.Writer.Release(); }
    }

    private Cell<WorkstationGroupState> GetGroup(Guid store, PolicyGroupKey key)
    {
        lock (_groupEnrollment)
        {
            if (_groups.TryGetValue(key, out var existing)) return existing;
            if (_groups.Count >= MaxGroups) throw Unavailable();
            return _groups.GetOrAdd(key, new Cell<WorkstationGroupState>(GroupPath(_directory, key),
                new(Domain, store, key.Owner, key.Group, null, [])));
        }
    }

    private void ValidateGroupScope(Guid store, PolicyGroupKey key)
    {
        if (!ValidGroup(key) || _root.Read().Head?.Store != store) throw Unavailable();
    }

    private static bool ValidGroup(PolicyGroupKey key) => OwnedPrivatePolicy.IsIdentifier(key.Owner) &&
        Guid.TryParseExact(key.Group, "N", out var parsed) && parsed.ToString("N") == key.Group;

    private static bool ValidIntent(CommercialSensitivityIntent intent, WorkstationGroupState group, Guid loweringGrant) =>
        intent.PolicyStore == group.Store && intent.Owner == group.Owner && intent.Group == group.Group &&
        intent.Grant == loweringGrant && intent.ExpectedRevision > 0 && !intent.Sensitive && OwnedPrivatePolicy.IsIdentifier(intent.Operation);

    private static bool ValidHead(OwnedPolicyHead head) => head.Store != Guid.Empty && head.Revision > 0 &&
        head.Sha256 is { Length: 64 } && head.Sha256.All(static ch => ch is >= 'a' and <= 'f' or >= '0' and <= '9');

    private static bool Advances(OwnedPolicyHead? prior, OwnedPolicyHead proposed) => ValidHead(proposed) &&
        (prior is null ? proposed.Revision == 1 : proposed.Store == prior.Store && prior.Revision < long.MaxValue &&
            proposed.Revision == prior.Revision + 1);

    private static string GroupPath(string directory, PolicyGroupKey key) =>
        Path.Combine(directory, GroupPrefix + Convert.ToHexStringLower(SHA256.HashData(Encoding.ASCII.GetBytes(
            string.Create(CultureInfo.InvariantCulture, $"{key.Owner}/{key.Group}")))) + GroupSuffix);

    private static FrozenDictionary<string, WorkstationCaller> Proofs(WorkstationCallerState state) => state.Callers
        .SelectMany(caller => caller.Proofs.Digests().Select(digest => (Digest: digest, Caller: caller)))
        .ToFrozenDictionary(row => row.Digest, row => row.Caller, StringComparer.Ordinal);

    private static async ValueTask<T> ReadAsync<T>(string path, JsonTypeInfo<T> type, CancellationToken ct) where T : class
    {
        await using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 4096, FileOptions.Asynchronous);
        if (file.Length is <= 0 or > MaxFileBytes) throw Unavailable();
        var data = new byte[checked((int)file.Length)];
        await file.ReadExactlyAsync(data, ct).ConfigureAwait(false);
        if (file.ReadByte() != -1) throw Unavailable();
        return JsonSerializer.Deserialize(data, type) ?? throw Unavailable();
    }

    private static Task PublishAsync<T>(string path, T value, JsonTypeInfo<T> type, bool overwrite, CancellationToken ct) =>
        AnchoredSnapshotFile.WriteAsync(path, JsonSerializer.SerializeToUtf8Bytes(value, type), overwrite, ct);

    private static OwnedPolicyAuthorityUnavailableException Unavailable() => new();

    public void Dispose()
    {
        foreach (var cell in _groups.Values) cell.Dispose();
        _callers.Dispose();
        _root.Dispose();
        _ownership.Dispose();
    }

    private sealed class Cell<T>(string path, T value) : IDisposable where T : class
    {
        private T _value = value;
        private int _uncertain;
        internal SemaphoreSlim Writer { get; } = new(1);

        internal T? Confirmed() => Volatile.Read(ref _uncertain) == 0 ? Volatile.Read(ref _value) : null;

        internal T Read() => Confirmed() ?? throw Unavailable();

        internal async Task CommitAsync(T next, JsonTypeInfo<T> type, CancellationToken ct)
        {
            try
            {
                await PublishAsync(path, next, type, overwrite: true, ct).ConfigureAwait(false);
                Volatile.Write(ref _value, next);
            }
            catch (Exception error) when (OwnedPrivatePolicy.IsRecoverableAuthorityFailure(error))
            {
                Volatile.Write(ref _uncertain, 1);
                throw;
            }
        }

        public void Dispose() => Writer.Dispose();
    }
}
