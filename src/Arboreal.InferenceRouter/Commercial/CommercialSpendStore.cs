using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Arboreal.InferenceRouter;

internal sealed record CommercialSpendHead(Guid Domain, long Sequence, string Sha256);

// An external authority owns exclusivity and the current enrollment outside the
// journal's restore domain. Opening returns null until the old writer is fenced.
internal interface ICommercialSpendAuthority
{
    ValueTask<ICommercialSpendWriter?> OpenExclusiveAsync(Guid domain, CancellationToken cancellationToken);
}

internal interface ICommercialSpendWriter : IAsyncDisposable
{
    Guid Domain { get; }
    Guid Epoch { get; }
    string EnrollmentStamp { get; }
    // These two checks read locally published fencing evidence. They must not do I/O.
    bool IsCurrent { get; }
    bool AllowsCredential(string account, string provider, long epoch);
    // Invokes the nonblocking consume callback only while the writer and credential
    // epoch remain current, in the same order as locally published revocations.
    bool TryConsumeForCredential(string account, string provider, long epoch, Func<bool> consume);
    ValueTask<CommercialSpendHead?> ReadAsync(string account, CancellationToken cancellationToken);
    ValueTask<bool> AdvanceAsync(string account, CommercialSpendHead? previous, CommercialSpendHead next,
        CancellationToken cancellationToken);
    ValueTask<bool> VerifyReceiptAsync(CommercialSpendReceipt receipt, CancellationToken cancellationToken);
    // The authority retains externally effective, unacknowledged rate updates across
    // writer changes. During recovery this must supply the complete pending set.
    ValueTask<IReadOnlyList<CommercialRateIngress>> ReadPendingRatesAsync(CancellationToken cancellationToken);
    ValueTask<bool> AcknowledgeRateAsync(CommercialRateIngress ingress, CommercialSpendHead confirmed, CancellationToken cancellationToken);
}

internal enum CommercialSpendPhase { Armed, NeverSent, Settled, Quarantined }

internal sealed record CommercialBillingComponents(long InputMicroUsd, long OutputMicroUsd, long CacheMicroUsd, long FeesMicroUsd)
{
    internal bool Valid => InputMicroUsd >= 0 && OutputMicroUsd >= 0 && CacheMicroUsd >= 0 && FeesMicroUsd >= 0;
    internal UInt128 Total => (UInt128)(ulong)InputMicroUsd + (ulong)OutputMicroUsd + (ulong)CacheMicroUsd + (ulong)FeesMicroUsd;
}

// A rate hold requires separate authority evidence for this attempt's enrolled scope.
// Null supplies no conclusion. Zero explicitly confirms no outstanding delay.
internal sealed record CommercialSpendReceipt(Guid Attempt, string Account, string BindingStamp, string EvidenceId,
    bool Final, bool NeverSent, bool UpstreamRetired, CommercialBillingComponents Billing, string? Corrects = null,
    long? RateHoldTicks = null);

internal sealed record CommercialRateIngress(Guid Attempt, string Account, string BindingStamp, string ReceiptStamp);

internal sealed record CommercialSpendRecord([property: JsonRequired] Guid Attempt, [property: JsonRequired] Guid Writer,
    [property: JsonRequired] string CapacityStamp, [property: JsonRequired] string BindingStamp,
    [property: JsonRequired] long PolicyRevision, [property: JsonRequired] long MaximumMicroUsd,
    [property: JsonRequired] string[] Budgets, [property: JsonRequired] CommercialSpendPhase Phase,
    bool UpstreamRetired = false, long? SettledMicroUsd = null, string? ReceiptStamp = null, CommercialBillingComponents? Billing = null,
    CommercialBillingComponents? SupersededBilling = null, string? SupersededReceiptStamp = null,
    string? RetirementReceiptStamp = null, CommercialScopeKind? RateScope = null, bool RateKnown = false,
    long RateHoldTicks = 0, string? RateReceiptStamp = null, string[]? PriorRateReceiptStamps = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] SubscriptionAttemptRecord? Subscription = null);

internal sealed record CommercialSpendSnapshot([property: JsonRequired] Guid Domain, [property: JsonRequired] string Enrollment,
    [property: JsonRequired] string Account, [property: JsonRequired] long Sequence, [property: JsonRequired] CommercialSpendRecord[] Attempts,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] SubscriptionAccountState? Subscription = null);

public sealed record CommercialLiabilityStatus(long LimitMicroUsd, long ProvisionalMicroUsd, long UnresolvedMicroUsd,
    long SettledMicroUsd, int HeldAttempts, int UncertainAccounts, bool WriterCurrent, int QuarantinedAttempts);

public sealed record CommercialAttemptLiability(Guid Attempt, long MaximumMicroUsd, string Disposition, long? SettledMicroUsd = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? PredictedSubscription = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? ObservedSubscription = null);

[JsonSourceGenerationOptions(GenerationMode = JsonSourceGenerationMode.Metadata,
    UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow, AllowDuplicateProperties = false)]
[JsonSerializable(typeof(CommercialSpendSnapshot))]
[JsonSerializable(typeof(SubscriptionUpdate))]
[JsonSerializable(typeof(SubscriptionPlan))]
internal sealed partial class CommercialSpendJson : JsonSerializerContext;

internal sealed partial class CommercialSpendStore : IAsyncDisposable
{
    private const int MaxBytes = 4 * 1024 * 1024;
    private const int MaxAccountRecords = 1024;
    private const int MaxRecords = 4096;
    private readonly CommercialSpendEnrollment _enrollment;
    private readonly ICommercialSpendWriter _writer;
    private readonly FileStream _fence;
    private readonly Dictionary<string, AccountJournal> _accounts;
    private readonly Dictionary<string, BudgetState> _budgets;
    private readonly Dictionary<Guid, CommercialSpendRecord> _confirmed = [];
    private readonly Dictionary<Guid, Reservation> _active = [];
    private readonly Dictionary<Guid, CommercialRateIngress> _pendingRates = [];
    private readonly HashSet<SubscriptionIngress> _pendingSubscriptions = [];
    private readonly TimeProvider _subscriptionClock;
    private readonly object _gate = new();
    private readonly TaskCompletionSource _disposed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _operations;
    private bool _closed;
    private bool _releasing;
    private bool _attached;
    private Action? _wake;

    private CommercialSpendStore(CommercialSpendEnrollment enrollment, ICommercialSpendWriter writer, FileStream fence,
        Dictionary<string, AccountJournal> accounts, IReadOnlyList<CommercialRateIngress> pendingRates,
        IReadOnlyList<SubscriptionIngress> pendingSubscriptions, TimeProvider subscriptionClock)
    {
        _enrollment = enrollment;
        _writer = writer;
        _fence = fence;
        _accounts = accounts;
        _subscriptionClock = subscriptionClock;
        _budgets = enrollment.Budgets.ToDictionary(static limit => limit.Name, static limit => new BudgetState(limit.LimitMicroUsd),
            StringComparer.Ordinal);
        foreach (var account in accounts.Values)
        foreach (var row in account.Snapshot.Attempts)
        {
            if (_confirmed.Count >= MaxRecords || !_confirmed.TryAdd(row.Attempt, row)) throw InvalidJournal();
            Apply(row, add: true);
        }
        foreach (var budget in _budgets.Values)
            if (budget.Total > (UInt128)budget.Limit) throw InvalidJournal();
        if (pendingRates.Count > MaxRecords) throw InvalidJournal();
        foreach (var ingress in pendingRates)
            if (ingress is null || !HexDigest(ingress.ReceiptStamp) || !_confirmed.TryGetValue(ingress.Attempt, out var row) ||
                row.Phase == CommercialSpendPhase.NeverSent || row.BindingStamp != ingress.BindingStamp ||
                _enrollment.ResolveCapacity(row.CapacityStamp)?.Account != ingress.Account || !_pendingRates.TryAdd(ingress.Attempt, ingress))
                throw InvalidJournal();
        if (pendingSubscriptions.Count > MaxRecords) throw InvalidJournal();
        foreach (var ingress in pendingSubscriptions)
            if (!ValidSubscriptionIngress(ingress) || !_pendingSubscriptions.Add(ingress)) throw InvalidJournal();
    }

    [System.Diagnostics.CodeAnalysis.SuppressMessage("IDisposableAnalyzers.Correctness", "IDISP001:Dispose created",
        Justification = "Open transfers the exclusive local fence to the store or disposes it on every failure path.")]
    internal static Task<CommercialSpendStore> OpenAsync(string directory, Guid domain, CommercialSpendEnrollment enrollment,
        ICommercialSpendAuthority authority, bool initialize, CancellationToken cancellationToken) =>
        OpenAsync(directory, domain, enrollment, authority, initialize, TimeProvider.System, cancellationToken);

    [System.Diagnostics.CodeAnalysis.SuppressMessage("IDisposableAnalyzers.Correctness", "IDISP001:Dispose created",
        Justification = "Open transfers the exclusive local fence to the store or disposes it on every failure path.")]
    internal static async Task<CommercialSpendStore> OpenAsync(string directory, Guid domain, CommercialSpendEnrollment enrollment,
        ICommercialSpendAuthority authority, bool initialize, TimeProvider subscriptionClock, CancellationToken cancellationToken)
    {
        if (!OperatingSystem.IsLinux()) throw new PlatformNotSupportedException("Commercial spend uses Linux durable publication.");
        if (domain == Guid.Empty) throw InvalidJournal();
        var writer = await authority.OpenExclusiveAsync(domain, cancellationToken).ConfigureAwait(false) ?? throw InvalidJournal();
        FileStream? fence = null;
        var accounts = new Dictionary<string, AccountJournal>(StringComparer.Ordinal);
        try
        {
            if (!writer.IsCurrent || writer.Domain != domain || writer.Epoch == Guid.Empty || writer.EnrollmentStamp != enrollment.Stamp)
                throw InvalidJournal();
            var path = Path.GetFullPath(directory);
            fence = new FileStream(Path.Combine(path, "commercial-writer.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            foreach (var name in enrollment.Accounts)
            {
                var file = Path.Combine(path, Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(name))));
                var head = await writer.ReadAsync(name, cancellationToken).ConfigureAwait(false);
                CommercialSpendSnapshot snapshot;
                if (initialize)
                {
                    if (head is not null || File.Exists(file) || File.Exists(file + ".proposed")) throw InvalidJournal();
                    snapshot = new(domain, enrollment.Stamp, name, 1, []);
                    head = await PublishAsync(file, writer, null, snapshot, cancellationToken).ConfigureAwait(false);
                }
                else
                {
                    if (head is null || head.Domain != domain || head.Sequence <= 0 || !HexDigest(head.Sha256)) throw InvalidJournal();
                    snapshot = await ReadSnapshotAsync(file, head, cancellationToken).ConfigureAwait(false);
                    if (!IsValid(snapshot, name, enrollment, head)) throw InvalidJournal();
                }
                accounts.Add(name, new(file, snapshot, head));
            }
            var pendingRates = await writer.ReadPendingRatesAsync(cancellationToken).ConfigureAwait(false);
            var pendingSubscriptions = enrollment.HasSubscriptions
                ? await ((writer as ICommercialSubscriptionWriter) ?? throw InvalidJournal()).ReadPendingSubscriptionsAsync(cancellationToken)
                    .ConfigureAwait(false)
                : [];
            if (!writer.IsCurrent) throw InvalidJournal();
            return new(enrollment, writer, fence, accounts, pendingRates, pendingSubscriptions, subscriptionClock);
        }
        catch
        {
            foreach (var account in accounts.Values) account.Serial.Dispose();
            if (fence is not null) await fence.DisposeAsync().ConfigureAwait(false);
            await writer.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    internal Guid Writer => _writer.Epoch;
    internal Guid Domain => _writer.Domain;

    internal WriterCommercialUse DescribeWriterUse(Reservation hold, DirectChatBinding binding, string? modelVariant = null) => new(Domain, binding.Writer,
        binding.Invocation, binding.Ticket, binding.Provider.Account, binding.Provider.Name, binding.BodySha256, binding.CredentialEpoch,
        hold.Maximum, _enrollment.Bind(binding, hold.Maximum, hold.Budgets), ModelVariant: modelVariant);

    internal WriterCommercialDisposition ResolveWriterUse(WriterCommercialUse use)
    {
        lock (_gate)
        {
            if (!_writer.IsCurrent || use.Domain != Domain || !_accounts.TryGetValue(use.Account, out var account) || account.Uncertain ||
                _active.ContainsKey(use.Attempt)) return WriterCommercialDisposition.Pending;
            if (!_confirmed.TryGetValue(use.Attempt, out var record)) return WriterCommercialDisposition.NoUse;
            if (record.Writer != use.Session || record.BindingStamp != use.BindingStamp || record.MaximumMicroUsd != use.MaximumMicroUsd ||
                _enrollment.ResolveCapacity(record.CapacityStamp) is not { } scope || scope.Account != use.Account || scope.Provider != use.Provider)
                return WriterCommercialDisposition.Pending;
            if (record.Phase == CommercialSpendPhase.NeverSent) return WriterCommercialDisposition.NoUse;
            return record.UpstreamRetired ? WriterCommercialDisposition.AccountRetired : WriterCommercialDisposition.AccountOwns;
        }
    }
    internal bool Covers(IReadOnlyDictionary<string, DirectChatProvider> declarations) => _enrollment.Covers(declarations);
    internal bool UsesPolicy(OwnedPolicyStore policy) => ReferenceEquals(_enrollment.Policy, policy);
    internal bool OwnsGroup(PolicyGroupKey key) => _enrollment.Group.Key == key;
    internal bool AllowsOwnedGroup(OwnedPolicyGroup group) =>
        ReferenceEquals(_enrollment.Group, group) && !group.Sensitive && _enrollment.Policy.IsCurrent(group);

    internal CommercialRecovery PrepareRecovery()
    {
        lock (_gate)
        {
            if (_attached || _closed || !_writer.IsCurrent) throw InvalidJournal();
            var submitted = _confirmed.Values.Where(static row => row.Phase != CommercialSpendPhase.NeverSent).ToArray();
            var observed = submitted.SelectMany(row => _enrollment.ResolveRateScopes(row.CapacityStamp, row.RateScope)
                .Select(scope => (Row: row, Scope: scope))).ToArray();
            var restrictions = observed.Where(static item => item.Row.RateHoldTicks > 0).GroupBy(static item => item.Scope)
                .Select(static group => new RecoveredCommercialRestriction(group.Key,
                    TimeSpan.FromTicks(group.Max(static item => item.Row.RateHoldTicks)))).ToArray();
            // A process can disappear before recording even a received refusal. Its armed row
            // cannot place a time limit on an unseen provider restriction.
            var fences = observed.Where(item => !item.Row.RateKnown || _pendingRates.ContainsKey(item.Row.Attempt))
                .GroupBy(static item => item.Row.Attempt)
                .Select(static group => new RecoveredCommercialRateFence(group.Key, [.. group.Select(static item => item.Scope)])).ToArray();
            return new(Writer, [.. submitted.Where(static row => !row.UpstreamRetired)
                .Select(row => new RecoveredCommercialAttempt(row.Attempt, _enrollment.ResolveCapacity(row.CapacityStamp)!))],
                restrictions, [.. submitted.Select(row => new RecoveredCommercialAttempt(row.Attempt, _enrollment.ResolveCapacity(row.CapacityStamp)!))],
                fences);
        }
    }

    internal void Attach(CommercialRecovery recovery, Action wake)
    {
        lock (_gate)
        {
            if (_attached || _closed || !_writer.IsCurrent || recovery.Writer != Writer) throw InvalidJournal();
            CommercialCapacity.ClaimRecovery(recovery);
            _attached = true;
            _wake = wake;
        }
    }

    internal long? Quote(DirectChatProvider provider, InferenceRequest request) => _enrollment.Tariff(provider)?.Quote(request);

    internal void AppendDispatchEvidence(DispatchDigest digest, CommercialScopeIdentity scope)
    {
        lock (_gate)
        {
            digest.Add(_closed);
            digest.Add(_writer.IsCurrent);
            digest.Add(_confirmed.Count + _active.Count >= MaxRecords &&
                _confirmed.Count + _active.Values.Count(static entry => entry.Record is null) >= MaxRecords);
            foreach (var name in _enrollment.Vector(scope))
            {
                var budget = _budgets[name];
                digest.Add(budget.Fenced);
                digest.Add(budget.Total);
            }
            if (!_accounts.TryGetValue(scope.Account, out var account)) return;
            digest.Add(account.Uncertain);
            digest.Add(account.Snapshot.Sequence);
            digest.Add(account.SubscriptionIngressRevision);
            if (account.Snapshot.Subscription is not { } subscription) return;
            digest.Add(_writer is ICommercialSubscriptionWriter authority && authority.IsSubscriptionCurrent(scope.Account));
            var now = _subscriptionClock.GetUtcNow();
            foreach (var window in subscription.Windows)
                digest.Add(window.Observation.Window.Current(now));
        }
    }

    internal string? Probe(CommercialScopeIdentity scope, long maximum, SubscriptionQuote? subscription = null, bool overflow = false)
    {
        lock (_gate) return Blocker(scope, maximum, _enrollment.Vector(scope)) ??
            CheckSubscription(_accounts[scope.Account], subscription, overflow).Refusal;
    }

    private string? Blocker(CommercialScopeIdentity scope, long maximum, string[] budgets)
    {
        if (_closed || !_writer.IsCurrent || !_enrollment.Policy.IsCurrent(_enrollment.Group) || _enrollment.Group.Sensitive)
            return "commercial_spend_authority_unavailable";
        if (!_accounts.TryGetValue(scope.Account, out var account) || account.Uncertain || account.Snapshot.Attempts.Length >= MaxAccountRecords ||
            _confirmed.Count + _active.Values.Count(static entry => entry.Record is null) >= MaxRecords)
            return "commercial_spend_reconciliation_required";
        foreach (var name in budgets)
        {
            var budget = _budgets[name];
            if (budget.Fenced) return "commercial_spend_reconciliation_required";
            if (budget.Total + (ulong)maximum > (ulong)budget.Limit) return "commercial_budget_exhausted";
        }
        return null;
    }

    internal Reservation? TryReserve(CommercialCapacity.Attempt attempt, long maximum, RouterTicket ticket,
        SubscriptionQuote? subscription = null, bool overflow = false)
    {
        lock (_gate)
        {
            var scope = attempt.Identity;
            var budgets = _enrollment.Vector(scope);
            if (Blocker(scope, maximum, budgets) is not null) return null;
            var account = _accounts[scope.Account];
            var decision = CheckSubscription(account, subscription, overflow);
            if (decision.Refusal is not null) return null;
            var reservation = new Reservation(attempt, ticket, maximum, budgets, account, decision.Reservation);
            _active.Add(attempt.Id, reservation);
            foreach (var name in budgets) _budgets[name].Provisional += (ulong)maximum;
            _operations++;
            reservation.Report("provisional");
            return reservation;
        }
    }

    internal async Task ArmAsync(Reservation hold, DirectChatBinding binding, byte[] projection, CancellationToken cancellationToken,
        string? concreteModel = null)
    {
        if (_enrollment.Tariff(binding.Provider)?.QuoteProjected(projection) != hold.Maximum)
            throw new RouterRequestException("commercial_charge_unbounded", "the projected chat exceeded its enrolled charge bound");
        if (hold.Subscription is { Quote: var quote } && (quote.BodySha256 != binding.BodySha256 ||
            !Equals(quote, _enrollment.QuoteSubscription(binding.Provider, concreteModel ?? hold.Ticket.Model, projection))))
            throw new RouterRequestException("commercial_charge_unbounded", "the projected chat changed its subscription bound");
        var account = hold.Account;
        await account.Serial.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            CommercialSpendRecord record;
            lock (_gate)
            {
                if (!MayArm(hold, binding, cancellationToken)) throw Unavailable();
                if (PreparedSubscriptionBlocker(hold) is { } unavailable) throw SubscriptionUnavailable(unavailable);
                hold.PublicationStarted = true;
                record = new(binding.Invocation, binding.Writer, _enrollment.CapacityStamp(hold.Attempt.Identity),
                    _enrollment.Bind(binding, hold.Maximum, hold.Budgets), _enrollment.Group.Revision, hold.Maximum,
                    hold.Budgets, CommercialSpendPhase.Armed, RateScope: binding.Provider.Limits.RateScope, Subscription: hold.Subscription);
            }
            await WriteAsync(account, record, replace: false, cancellationToken).ConfigureAwait(false);
            lock (_gate)
            {
                hold.Record = record;
                hold.Binding = binding;
                foreach (var name in hold.Budgets) _budgets[name].Provisional -= (ulong)hold.Maximum;
                Apply(record, add: true);
                _confirmed.Add(record.Attempt, record);
                hold.Report("armed");
            }
        }
        finally { account.Serial.Release(); }
    }

    private bool MayArm(Reservation hold, DirectChatBinding binding, CancellationToken cancellationToken) =>
        !_closed && _writer.IsCurrent && !cancellationToken.IsCancellationRequested && !hold.Account.Uncertain &&
        hold.Account.Snapshot.Attempts.Length < MaxAccountRecords && !hold.PublicationStarted &&
        _active.GetValueOrDefault(hold.Attempt.Id) == hold && binding.Invocation == hold.Attempt.Id && binding.Writer == Writer &&
        binding.Ticket == hold.Ticket.Id && !hold.Budgets.Any(name => _budgets[name].Fenced) &&
        _enrollment.Policy.IsCurrent(_enrollment.Group) && !_enrollment.Group.Sensitive &&
        _writer.AllowsCredential(binding.Provider.Account, binding.Provider.Name, binding.CredentialEpoch);

    internal string? ProbePrepared(Reservation hold)
    {
        lock (_gate)
        {
            if (_closed || !_writer.IsCurrent || !_enrollment.Policy.IsCurrent(_enrollment.Group) || _enrollment.Group.Sensitive ||
                hold.Binding is not { } binding || !_writer.AllowsCredential(binding.Provider.Account, binding.Provider.Name, binding.CredentialEpoch))
                return "commercial_spend_authority_unavailable";
            return hold.Account.Uncertain || hold.Budgets.Any(name => _budgets[name].Fenced)
                ? "commercial_spend_reconciliation_required" : PreparedSubscriptionBlocker(hold);
        }
    }

    internal bool TryConsume(Reservation hold, DirectChatBinding binding, Func<bool> consume)
    {
        lock (_gate)
        {
            if (_closed || !_writer.IsCurrent || hold.Account.Uncertain || hold.Consumed || hold.Record is null ||
                _active.GetValueOrDefault(binding.Invocation) != hold || binding != hold.Binding ||
                hold.Budgets.Any(name => _budgets[name].Fenced) || PreparedSubscriptionBlocker(hold) is not null) return false;
            return _enrollment.Policy.TryConsumeCommercialAuthorization(_enrollment.Group, () =>
                _writer.TryConsumeForCredential(binding.Provider.Account, binding.Provider.Name, binding.CredentialEpoch, () =>
                {
                    if (!consume()) return false;
                    hold.Consumed = true;
                    hold.Report("possibly_sent");
                    return true;
                }));
        }
    }

    internal async Task FinishAsync(Reservation hold)
    {
        var account = hold.Account;
        try
        {
            var disposition = hold.Attempt.State;
            var rate = hold.Attempt.RateEvidence;
            if (hold.Record is { } record && (disposition == CommercialAttemptState.NeverSent || rate.Known || rate.HoldTicks > 0))
            {
                await account.Serial.WaitAsync().ConfigureAwait(false);
                try
                {
                    if (!account.Uncertain && _writer.IsCurrent)
                    {
                        lock (_gate) record = _confirmed[record.Attempt];
                        if (disposition == CommercialAttemptState.NeverSent && record.Subscription is
                            { ProviderStartObserved: true } or { Settlement: not null }) throw InvalidReceipt();
                        var next = disposition == CommercialAttemptState.NeverSent
                            ? record with { Phase = CommercialSpendPhase.NeverSent, UpstreamRetired = true, RateKnown = true }
                            : record with { UpstreamRetired = disposition == CommercialAttemptState.UpstreamRetired,
                                RateKnown = rate.Known, RateHoldTicks = rate.HoldTicks };
                        await WriteAsync(account, next, replace: true, CancellationToken.None).ConfigureAwait(false);
                        lock (_gate) Update(record, next);
                    }
                }
                finally { account.Serial.Release(); }
            }
        }
        catch (Exception error) when (OwnedPrivatePolicy.IsRecoverableAuthorityFailure(error))
        {
            // Publication is already fenced by WriteAsync. A missing retirement commit
            // retains the previous charge or restores the anchored proposal on reopen.
        }
        finally
        {
            lock (_gate)
            {
                _active.Remove(hold.Attempt.Id);
                if (_confirmed.TryGetValue(hold.Attempt.Id, out var final)) hold.Report(Disposition(final), final.SettledMicroUsd);
                else if (!hold.PublicationStarted)
                {
                    foreach (var name in hold.Budgets) _budgets[name].Provisional -= (ulong)hold.Maximum;
                    hold.Report("never_sent");
                }
                else hold.Report("publication_uncertain");
            }
            _wake?.Invoke();
            LeaveOperation();
        }
    }

    internal async Task<(CommercialSpendRecord Record, bool Changed)> ReconcileAsync(CommercialSpendReceipt receipt,
        CommercialCapacity capacity, CancellationToken cancellationToken)
    {
        if (!receipt.Final || receipt.Attempt == Guid.Empty || !HexDigest(receipt.BindingStamp) || !OwnedPrivatePolicy.IsIdentifier(receipt.EvidenceId) ||
            receipt.Billing is not { Valid: true } || receipt.Corrects is not null && !HexDigest(receipt.Corrects) ||
            receipt.RateHoldTicks < 0 || !_accounts.TryGetValue(receipt.Account, out var account)) throw InvalidReceipt();
        var total = receipt.Billing.Total;
        if (receipt.NeverSent && (total != 0 || !receipt.UpstreamRetired || receipt.RateHoldTicks > 0)) throw InvalidReceipt();
        EnterOperation();
        try
        {
            var ingress = DescribeRateIngress(receipt);
            var proof = ingress.ReceiptStamp;
            await account.Serial.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                CommercialSpendRecord before;
                CommercialRateIngress? pending;
                lock (_gate)
                {
                    if (_closed || !_writer.IsCurrent || account.Uncertain || _active.ContainsKey(receipt.Attempt) ||
                        !_confirmed.TryGetValue(receipt.Attempt, out before!) || before.BindingStamp != receipt.BindingStamp ||
                        _enrollment.ResolveCapacity(before.CapacityStamp)?.Account != receipt.Account ||
                        before.Subscription?.Settlement?.FeesMicroUsd is { } fees && fees != receipt.Billing.FeesMicroUsd)
                        throw InvalidReceipt();
                    pending = _pendingRates.GetValueOrDefault(receipt.Attempt);
                }
                var replay = KnowsReceipt(before, proof);
                var row = replay ? before : Reconcile(before, receipt, proof, total);
                var advancesRate = !replay && row.RateReceiptStamp == proof;
                if (advancesRate && before.RateKnown && pending is null)
                {
                    // This durable external announcement authorizes a scoped pending marker
                    // before AIR verifies the complete receipt or waits for the account CAS.
                    // Reopen reads the same registry even if AIR never received the update.
                    var registered = await _writer.ReadPendingRatesAsync(cancellationToken).ConfigureAwait(false);
                    if (registered.Count > MaxRecords || !registered.Contains(ingress)) throw InvalidReceipt();
                    capacity.StageRateIngress(Writer, receipt.Attempt, _enrollment.ResolveRateScopes(row.CapacityStamp, row.RateScope));
                    lock (_gate) _pendingRates.Add(receipt.Attempt, ingress);
                    pending = ingress;
                }
                if (pending is not null && (advancesRate && pending != ingress || receipt.NeverSent) ||
                    !await _writer.VerifyReceiptAsync(receipt, cancellationToken).ConfigureAwait(false)) throw InvalidReceipt();
                if (!replay)
                {
                    if (advancesRate && row.RateHoldTicks > 0)
                        capacity.ObserveVerifiedRate(Writer, _enrollment.ResolveRateScopes(row.CapacityStamp, row.RateScope),
                            TimeSpan.FromTicks(row.RateHoldTicks));
                    await PublishReconciliationAsync(account, before, row, cancellationToken).ConfigureAwait(false);
                }
                if (pending == ingress)
                {
                    if (!await _writer.AcknowledgeRateAsync(ingress, account.Head, cancellationToken).ConfigureAwait(false)) throw Unavailable();
                    lock (_gate) _pendingRates.Remove(receipt.Attempt);
                    pending = null;
                }
                // Apply occupancy and rate release under the account serial fence so a
                // second receipt cannot install a newer pending update between them.
                capacity.ConfirmReconciled(Writer, row.Attempt, row.UpstreamRetired,
                    confirmRate: pending is null && (row.RateKnown || row.Phase == CommercialSpendPhase.NeverSent));
                return (row, !replay);
            }
            finally { account.Serial.Release(); }
        }
        finally { LeaveOperation(); }
    }

    internal static CommercialRateIngress DescribeRateIngress(CommercialSpendReceipt receipt)
    {
        var evidence = FormattableString.Invariant(
            $"{receipt.EvidenceId}\n{receipt.Attempt:N}\n{receipt.BindingStamp}\n{receipt.NeverSent}\n{receipt.UpstreamRetired}\n{receipt.Billing.InputMicroUsd}\n{receipt.Billing.OutputMicroUsd}\n{receipt.Billing.CacheMicroUsd}\n{receipt.Billing.FeesMicroUsd}\n{receipt.Corrects}");
        if (receipt.RateHoldTicks is { } hold) evidence += FormattableString.Invariant($"\n{hold}");
        return new(receipt.Attempt, receipt.Account, receipt.BindingStamp, Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(evidence))));
    }

    private static bool KnowsReceipt(CommercialSpendRecord row, string proof) => row.ReceiptStamp == proof ||
        row.SupersededReceiptStamp == proof || row.RetirementReceiptStamp == proof || row.RateReceiptStamp == proof ||
        row.PriorRateReceiptStamps?.Contains(proof, StringComparer.Ordinal) == true;

    private async Task PublishReconciliationAsync(AccountJournal account, CommercialSpendRecord before, CommercialSpendRecord row,
        CancellationToken cancellationToken)
    {
        var quarantining = before.Phase != CommercialSpendPhase.Quarantined && row.Phase == CommercialSpendPhase.Quarantined;
        if (quarantining)
        {
            lock (_gate)
                foreach (var name in before.Budgets) _budgets[name].PendingQuarantines++;
            _wake?.Invoke();
        }
        await WriteAsync(account, row, replace: true, cancellationToken).ConfigureAwait(false);
        lock (_gate)
        {
            Update(before, row);
            if (quarantining)
                foreach (var name in before.Budgets) _budgets[name].PendingQuarantines--;
        }
        _wake?.Invoke();
    }

    private static CommercialSpendRecord Reconcile(CommercialSpendRecord before, CommercialSpendReceipt receipt, string proof, UInt128 total)
    {
        var retiring = !before.UpstreamRetired && receipt.UpstreamRetired;
        var confirmsRate = receipt.RateHoldTicks is { } delay && (!before.RateKnown || delay > before.RateHoldTicks);
        var row = before with { UpstreamRetired = before.UpstreamRetired || receipt.UpstreamRetired,
            RateKnown = before.RateKnown || confirmsRate || receipt.NeverSent,
            RateHoldTicks = confirmsRate ? Math.Max(before.RateHoldTicks, receipt.RateHoldTicks!.Value) : before.RateHoldTicks,
            RateReceiptStamp = confirmsRate ? proof : before.RateReceiptStamp,
            PriorRateReceiptStamps = confirmsRate && before.RateReceiptStamp is { } prior ?
                [.. before.PriorRateReceiptStamps ?? [], prior] : before.PriorRateReceiptStamps };
        if (before.Phase == CommercialSpendPhase.Settled || before.Phase == CommercialSpendPhase.Quarantined && receipt.Corrects is null)
        {
            if (receipt.NeverSent || receipt.Corrects is not null || receipt.Billing != before.Billing || !(retiring || confirmsRate))
                throw InvalidReceipt();
            return row with { RetirementReceiptStamp = retiring ? proof : before.RetirementReceiptStamp };
        }
        if (before.Phase == CommercialSpendPhase.Quarantined)
        {
            if (receipt.Corrects != before.ReceiptStamp || receipt.NeverSent || total > (ulong)before.MaximumMicroUsd)
                throw InvalidReceipt();
        }
        else if (before.Phase != CommercialSpendPhase.Armed || receipt.Corrects is not null) throw InvalidReceipt();
        if (receipt.NeverSent && (before.UpstreamRetired || before.RateKnown || before.RateHoldTicks > 0 ||
            before.Subscription is { ProviderStartObserved: true } or { Settlement: not null })) throw InvalidReceipt();
        var phase = receipt.NeverSent ? CommercialSpendPhase.NeverSent : total <= (ulong)before.MaximumMicroUsd
            ? CommercialSpendPhase.Settled : CommercialSpendPhase.Quarantined;
        return row with { Phase = phase, SettledMicroUsd = phase == CommercialSpendPhase.Settled ? (long)total : null,
            ReceiptStamp = proof, Billing = receipt.Billing, SupersededBilling = receipt.Corrects is null ? null : before.Billing,
            SupersededReceiptStamp = receipt.Corrects };
    }

    private async Task WriteAsync(AccountJournal account, CommercialSpendRecord row, bool replace, CancellationToken cancellationToken)
    {
        var prior = account.Snapshot;
        var rows = replace ? Array.ConvertAll(prior.Attempts, entry => entry.Attempt == row.Attempt ? row : entry) : [.. prior.Attempts, row];
        await WriteSnapshotAsync(account, prior with { Attempts = rows }, cancellationToken).ConfigureAwait(false);
    }

    private async Task WriteSnapshotAsync(AccountJournal account, CommercialSpendSnapshot proposed, CancellationToken cancellationToken)
    {
        try
        {
            var next = proposed with { Sequence = checked(account.Snapshot.Sequence + 1) };
            var head = await PublishAsync(account.Path, _writer, account.Head, next, cancellationToken).ConfigureAwait(false);
            lock (_gate)
            {
                account.Snapshot = next;
                account.Head = head;
            }
        }
        catch (Exception error) when (OwnedPrivatePolicy.IsRecoverableAuthorityFailure(error))
        {
            lock (_gate) account.Uncertain = true;
            _wake?.Invoke();
            throw Unavailable();
        }
    }

    private static async Task<CommercialSpendHead> PublishAsync(string path, ICommercialSpendWriter writer, CommercialSpendHead? prior,
        CommercialSpendSnapshot next, CancellationToken cancellationToken)
    {
        if (!writer.IsCurrent) throw InvalidJournal();
        var bytes = JsonSerializer.SerializeToUtf8Bytes(next, CommercialSpendJson.Default.CommercialSpendSnapshot);
        if (bytes.Length > MaxBytes) throw InvalidJournal();
        var proposed = path + ".proposed";
        var head = new CommercialSpendHead(next.Domain, next.Sequence, Convert.ToHexStringLower(SHA256.HashData(bytes)));
        await AnchoredSnapshotFile.WriteAsync(proposed, bytes, overwrite: true, cancellationToken).ConfigureAwait(false);
        if (!writer.IsCurrent || !await writer.AdvanceAsync(next.Account, prior, head, cancellationToken).ConfigureAwait(false) || !writer.IsCurrent)
            throw InvalidJournal();
        AnchoredSnapshotFile.Promote(proposed, path);
        return head;
    }

    private static async Task<CommercialSpendSnapshot> ReadSnapshotAsync(string path, CommercialSpendHead head, CancellationToken cancellationToken)
    {
        var bytes = await ReadHeadAsync(path, head, cancellationToken).ConfigureAwait(false);
        if (bytes is null)
        {
            var proposed = path + ".proposed";
            bytes = await ReadHeadAsync(proposed, head, cancellationToken).ConfigureAwait(false) ?? throw InvalidJournal();
            AnchoredSnapshotFile.Promote(proposed, path);
        }
        return JsonSerializer.Deserialize(bytes, CommercialSpendJson.Default.CommercialSpendSnapshot) ?? throw InvalidJournal();
    }

    private static async Task<byte[]?> ReadHeadAsync(string path, CommercialSpendHead head, CancellationToken cancellationToken)
    {
        if (!File.Exists(path)) return null;
        await using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 4096, FileOptions.Asynchronous);
        if (file.Length is <= 0 or > MaxBytes) return null;
        var bytes = new byte[checked((int)file.Length)];
        await file.ReadExactlyAsync(bytes, cancellationToken).ConfigureAwait(false);
        return file.ReadByte() == -1 && Convert.ToHexStringLower(SHA256.HashData(bytes)) == head.Sha256 ? bytes : null;
    }

    private static bool IsValid(CommercialSpendSnapshot snapshot, string account, CommercialSpendEnrollment enrollment, CommercialSpendHead head) =>
        snapshot.Domain == head.Domain && snapshot.Sequence == head.Sequence && snapshot.Account == account && snapshot.Enrollment == enrollment.Stamp &&
        snapshot.Attempts is { Length: <= MaxAccountRecords } && snapshot.Attempts.All(row => row is not null && row.Attempt != Guid.Empty &&
            row.Writer != Guid.Empty && HexDigest(row.CapacityStamp) && enrollment.ResolveCapacity(row.CapacityStamp) is { } scope && scope.Account == account &&
            HexDigest(row.BindingStamp) && row.PolicyRevision > 0 && row.MaximumMicroUsd >= 0 && row.Budgets is not null &&
            row.Budgets.SequenceEqual(enrollment.Vector(scope), StringComparer.Ordinal) &&
            enrollment.ResolveRateScopes(row.CapacityStamp, row.RateScope).Length != 0 && ValidDisposition(row)) &&
        ValidSubscriptionSnapshot(snapshot);

    private static bool ValidDisposition(CommercialSpendRecord row)
    {
        if (row.RateHoldTicks < 0 || row.RateReceiptStamp is not null && (!row.RateKnown || !HexDigest(row.RateReceiptStamp)) ||
            row.RetirementReceiptStamp is not null && (!row.UpstreamRetired ||
                row.Phase is not (CommercialSpendPhase.Settled or CommercialSpendPhase.Quarantined) ||
                !HexDigest(row.RetirementReceiptStamp))) return false;
        if (row.PriorRateReceiptStamps is { } prior && (row.RateReceiptStamp is null || prior.Contains(row.RateReceiptStamp, StringComparer.Ordinal) ||
            prior.Distinct(StringComparer.Ordinal).Count() != prior.Length || !prior.All(HexDigest))) return false;
        if (row.SupersededBilling is { } billing)
        {
            if (row.Phase != CommercialSpendPhase.Settled || !billing.Valid || billing.Total <= (ulong)row.MaximumMicroUsd ||
                !HexDigest(row.SupersededReceiptStamp)) return false;
        }
        else if (row.SupersededReceiptStamp is not null) return false;
        return row.Phase switch
        {
            CommercialSpendPhase.Armed => row.SettledMicroUsd is null && row.ReceiptStamp is null && row.Billing is null,
            CommercialSpendPhase.NeverSent => row.SettledMicroUsd is null && row.UpstreamRetired && row.RateHoldTicks == 0 &&
                (row.ReceiptStamp is null && row.Billing is null || HexDigest(row.ReceiptStamp) && row.Billing is { Valid: true } noSend && noSend.Total == 0),
            CommercialSpendPhase.Settled => row.SettledMicroUsd is { } amount && amount >= 0 && amount <= row.MaximumMicroUsd &&
                HexDigest(row.ReceiptStamp) && row.Billing is { Valid: true } settled && settled.Total == (ulong)amount,
            CommercialSpendPhase.Quarantined => row.SettledMicroUsd is null && HexDigest(row.ReceiptStamp) &&
                row.Billing is { Valid: true } disputed && disputed.Total > (ulong)row.MaximumMicroUsd,
            _ => false,
        };
    }

    private void Update(CommercialSpendRecord before, CommercialSpendRecord after)
    {
        Apply(before, add: false);
        Apply(after, add: true);
        _confirmed[after.Attempt] = after;
    }

    private void Apply(CommercialSpendRecord record, bool add)
    {
        foreach (var name in record.Budgets)
        {
            var budget = _budgets[name];
            if (record.Phase == CommercialSpendPhase.Settled)
                Adjust(ref budget.Settled, (ulong)record.SettledMicroUsd!.Value, add);
            if (record.Phase is CommercialSpendPhase.Armed or CommercialSpendPhase.Quarantined)
                Adjust(ref budget.Unresolved, (ulong)record.MaximumMicroUsd, add);
            if (record.Phase == CommercialSpendPhase.Quarantined) budget.Quarantined += add ? 1 : -1;
        }
    }

    private static void Adjust(ref UInt128 field, ulong amount, bool add) => field = add ? field + amount : field - amount;

    internal CommercialLiabilityStatus Status()
    {
        lock (_gate)
        {
            // The verified group-wide cap, when enrolled, covers every attempt once.
            // Otherwise the disjoint per-account caps yield a nonduplicated aggregate.
            var aggregate = _enrollment.Budgets.Where(static budget => budget.Scope is null).ToArray();
            if (aggregate.Length == 0) aggregate = _enrollment.Budgets.Where(static budget => budget.Scope?.Kind == CommercialScopeKind.Account).ToArray();
            UInt128 limit = 0, provisional = 0, unresolved = 0, settled = 0;
            foreach (var item in aggregate)
            {
                var budget = _budgets[item.Name];
                limit += (ulong)budget.Limit;
                provisional += budget.Provisional;
                unresolved += budget.Unresolved;
                settled += budget.Settled;
            }
            return new(ReportAmount(limit), ReportAmount(provisional), ReportAmount(unresolved), ReportAmount(settled),
                _active.Count, _accounts.Values.Count(static account => account.Uncertain), !_closed && _writer.IsCurrent,
                _confirmed.Values.Count(static row => row.Phase == CommercialSpendPhase.Quarantined));
        }
    }

    internal CommercialAttemptLiability? ReadLiability(CommercialAttemptLiability? ticket)
    {
        if (ticket is null) return null;
        lock (_gate)
            return !_active.ContainsKey(ticket.Attempt) && _confirmed.TryGetValue(ticket.Attempt, out var row)
                ? new(row.Attempt, row.MaximumMicroUsd, Disposition(row), row.SettledMicroUsd,
                    PredictionName(row.Subscription?.Prediction), ObservedName(row.Subscription)) : ticket;
    }

    private static long ReportAmount(UInt128 amount) => (long)UInt128.Min(amount, long.MaxValue);
    private static string Disposition(CommercialSpendRecord row) => row.Phase switch
    {
        CommercialSpendPhase.NeverSent => "never_sent", CommercialSpendPhase.Settled => "settled", CommercialSpendPhase.Quarantined => "quarantined",
        _ => "unresolved",
    };

    private void EnterOperation()
    {
        lock (_gate)
        {
            if (_closed || !_attached || !_writer.IsCurrent) throw Unavailable();
            _operations++;
        }
    }

    private void LeaveOperation()
    {
        lock (_gate)
        {
            _operations--;
            ReleaseWhenDrained();
        }
    }

    internal void Stop()
    {
        lock (_gate)
        {
            _closed = true;
            ReleaseWhenDrained();
        }
    }

    private void ReleaseWhenDrained()
    {
        if (!_closed || _operations != 0 || _releasing) return;
        _releasing = true;
        _ = Task.Run(ReleaseAsync);
    }

    private async Task ReleaseAsync()
    {
        try
        {
            foreach (var account in _accounts.Values) account.Serial.Dispose();
            await _fence.DisposeAsync().ConfigureAwait(false);
            await _writer.DisposeAsync().ConfigureAwait(false);
            _disposed.TrySetResult();
        }
        catch (Exception error) { _disposed.TrySetException(error); }
    }

    public ValueTask DisposeAsync()
    {
        Stop();
        return new(_disposed.Task);
    }

    internal static bool HexDigest(string? value) => value is { Length: 64 } && value.All(static x => x is >= '0' and <= '9' or >= 'a' and <= 'f');
    private static IOException InvalidJournal() => new("commercial spend requires current, exclusive journal authority");
    private static RouterRequestException Unavailable() => new("commercial_spend_authority_unavailable", "commercial liability could not be confirmed");
    private static RouterRequestException InvalidReceipt() => new("commercial_receipt_unverified", "the commercial receipt did not authorize a settlement");

    internal sealed class AccountJournal(string path, CommercialSpendSnapshot snapshot, CommercialSpendHead head)
    {
        internal string Path { get; } = path;
        internal SemaphoreSlim Serial { get; } = new(1);
        internal CommercialSpendSnapshot Snapshot = snapshot;
        internal CommercialSpendHead Head = head;
        internal volatile bool Uncertain;
        internal long SubscriptionIngressRevision;
    }

    private sealed class BudgetState(long limit)
    {
        internal long Limit { get; } = limit;
        internal UInt128 Provisional;
        internal UInt128 Unresolved;
        internal UInt128 Settled;
        internal UInt128 Total => Provisional + Unresolved + Settled;
        internal int Quarantined;
        internal int PendingQuarantines;
        internal bool Fenced => Quarantined != 0 || PendingQuarantines != 0;
    }

    internal sealed class Reservation(CommercialCapacity.Attempt attempt, RouterTicket ticket, long maximum, string[] budgets,
        AccountJournal account, SubscriptionAttemptRecord? subscription)
    {
        internal CommercialCapacity.Attempt Attempt { get; } = attempt;
        internal RouterTicket Ticket { get; } = ticket;
        internal AccountJournal Account { get; } = account;
        internal SubscriptionAttemptRecord? Subscription { get; } = subscription;
        internal long Maximum { get; } = maximum;
        internal string[] Budgets { get; } = budgets;
        internal bool PublicationStarted;
        internal bool Consumed;
        internal DirectChatBinding? Binding;
        internal CommercialSpendRecord? Record;
        internal WriterCommercialUse? WriterUse;
        internal void Report(string state, long? settled = null) => Ticket.CommercialLiability = new(Attempt.Id, Maximum, state, settled,
            PredictionName(Subscription?.Prediction), Subscription is null ? null : "unknown");
    }
}
