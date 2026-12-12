using System.Globalization;
using System.Net;

namespace Arboreal.InferenceRouter;

internal readonly record struct CommercialScope(CommercialScopeKind Kind, string Primary, string? Secondary = null);

internal sealed record CommercialScopeIdentity(string Provider, string Account, string Model, string Key)
{
    internal static CommercialScopeIdentity For(DirectChatProvider provider, DirectChatModel model) => new(
        provider.Limits.ProviderScope ?? provider.Name, provider.Account, model.Equivalence,
        provider.Limits.KeyScope ?? provider.CredentialReference);

    internal CommercialScope Scope(CommercialScopeKind kind) => kind switch
    {
        CommercialScopeKind.Provider => new(kind, Provider),
        CommercialScopeKind.Account => new(kind, Account),
        CommercialScopeKind.Model => new(kind, Account, Model),
        CommercialScopeKind.Key => new(kind, Account, Key),
        _ => throw new ArgumentOutOfRangeException(nameof(kind)),
    };
}

internal sealed record RecoveredCommercialAttempt(Guid Id, CommercialScopeIdentity Scope);
internal sealed record RecoveredCommercialRestriction(CommercialScope Scope, TimeSpan Remaining);
internal sealed record RecoveredCommercialRateFence(Guid Id, CommercialScope[] Scopes);

// The controlled issuer supplies one recovery grant. A durable writer fence and recovery of
// the attempt/rate journal belong to the same production authority as spend reservation.
internal sealed class CommercialRecovery(Guid writer, IReadOnlyList<RecoveredCommercialAttempt> unknown,
    IReadOnlyList<RecoveredCommercialRestriction>? restrictions = null, IReadOnlyList<RecoveredCommercialAttempt>? rateDebits = null,
    IReadOnlyList<RecoveredCommercialRateFence>? rateFences = null)
{
    private int _claimed;
    internal Guid Writer { get; } = writer;
    internal IReadOnlyList<RecoveredCommercialAttempt> Unknown { get; } = Array.AsReadOnly(unknown.ToArray());
    internal IReadOnlyList<RecoveredCommercialAttempt> RateDebits { get; } = Array.AsReadOnly(rateDebits?.ToArray() ?? []);
    internal IReadOnlyList<RecoveredCommercialRestriction> Restrictions { get; } = Array.AsReadOnly(restrictions?.ToArray() ?? []);
    internal IReadOnlyList<RecoveredCommercialRateFence> RateFences { get; } = Array.AsReadOnly(rateFences?.ToArray() ?? []);
    internal bool IsClaimed => Volatile.Read(ref _claimed) != 0;
    internal bool TryClaim() => Writer != Guid.Empty && Interlocked.CompareExchange(ref _claimed, 1, 0) == 0;
    internal static CommercialRecovery EmptyFixture() => new(Guid.NewGuid(), []);
}

internal enum CommercialAttemptState { ReservedUnsent, SubmissionPossible, NeverSent, UpstreamRetired, Unknown }

public sealed record CommercialCapacityStatus(int ProviderScopes, int AccountScopes, int ModelScopes, int KeyScopes,
    int ReservedAttempts, int PossibleAttempts, int UnknownAttempts, int CoolingScopes, long? NextRecheckMilliseconds)
{
    public int ProviderAttemptLimit { get; init; }
    public int AccountAttemptLimit { get; init; }
    public int ModelAttemptLimit { get; init; }
    public int KeyAttemptLimit { get; init; }
    public int RateWindowScopes { get; init; }
    public int ObservedRateScopes { get; init; }
    public int UncertainRateScopes { get; init; }
}

internal sealed class CommercialCapacity : IDisposable
{
    private const int MaxAttempts = 4096;
    private static readonly CommercialScopeKind[] s_kinds =
        [CommercialScopeKind.Provider, CommercialScopeKind.Account, CommercialScopeKind.Model, CommercialScopeKind.Key];
    private static readonly TimeSpan s_maxTimerStep = TimeSpan.FromDays(1);
    private static readonly TimeSpan s_timerResolution = TimeSpan.FromMilliseconds(1);
    private readonly TimeProvider _clock;
    private readonly Action _wake;
    private readonly Dictionary<CommercialScope, ScopeState> _scopes;
    private readonly Dictionary<Guid, Attempt> _active = [];
    private readonly Dictionary<Guid, ScopeState[]> _rateFences = [];
    private readonly Guid _writer;
    private Deadline? _nextWake;
    private ITimer? _timer;
    private WakeRegistration? _wakeRegistration;
    private bool _closed;

    // The router and queue gates can enclose this small in-memory gate. No call made under
    // this gate enters the router, a queue, the credential issuer, or any durable adapter.
    internal object Gate { get; } = new();

    internal CommercialCapacity(IEnumerable<DirectChatProvider> providers, CommercialRecovery recovery,
        TimeProvider clock, Action wake, bool claimImmediately = true)
    {
        _clock = clock;
        _wake = wake;
        (_scopes, var known) = BuildTopology(providers);
        if (recovery.Unknown.Count > MaxAttempts || recovery.RateDebits.Count > MaxAttempts ||
            recovery.RateFences.Count > MaxAttempts || recovery.Restrictions.Count > _scopes.Count)
            throw InvalidRecovery();
        _writer = recovery.Writer;
        foreach (var entry in recovery.Unknown)
        {
            if (entry.Id == Guid.Empty || !known.Contains(entry.Scope) || _active.ContainsKey(entry.Id)) throw InvalidRecovery();
            var states = States(entry.Scope);
            foreach (var scope in states) scope.Occupancy++;
            _active.Add(entry.Id, new(this, entry.Id, entry.Scope, states) { State = CommercialAttemptState.Unknown });
        }
        // Local monotonic timestamps cannot prove cross-process elapsed time. Replay a
        // possible submission for one complete configured rate window from this verified open.
        var debits = recovery.Unknown.ToDictionary(static attempt => attempt.Id, static attempt => attempt.Scope);
        foreach (var debit in recovery.RateDebits)
        {
            if (debit.Id == Guid.Empty || !known.Contains(debit.Scope) ||
                !debits.TryAdd(debit.Id, debit.Scope) && debits[debit.Id] != debit.Scope) throw InvalidRecovery();
        }
        if (debits.Count > MaxAttempts) throw InvalidRecovery();
        var now = _clock.GetTimestamp();
        foreach (var identity in debits.Values)
            foreach (var scope in States(identity)) scope.Rate?.Debits.Enqueue(now);
        foreach (var restriction in recovery.Restrictions)
        {
            if (restriction.Remaining <= TimeSpan.Zero || !_scopes.TryGetValue(restriction.Scope, out var scope) || scope.Cooldown is not null)
                throw InvalidRecovery();
            scope.Cooldown = new(now, restriction.Remaining);
        }
        foreach (var fence in recovery.RateFences)
        {
            if (!debits.TryGetValue(fence.Id, out var identity) || fence.Scopes.Length is < 1 or > 4 ||
                fence.Scopes.Distinct().Count() != fence.Scopes.Length || !fence.Scopes.All(scope => Enum.IsDefined(scope.Kind) &&
                    scope == identity.Scope(scope.Kind)) || _rateFences.ContainsKey(fence.Id)) throw InvalidRecovery();
            FenceRate(fence.Id, fence.Scopes.Select(scope => _scopes[scope]).ToArray());
        }
        if (recovery.IsClaimed || recovery.Writer == Guid.Empty) throw InvalidRecovery();
        if (claimImmediately) ClaimRecovery(recovery);
    }

    internal static void ClaimRecovery(CommercialRecovery recovery)
    {
        if (!recovery.TryClaim()) throw InvalidRecovery();
    }

    internal static void CheckDeclarations(IEnumerable<DirectChatProvider> providers) => _ = BuildTopology(providers);

    private static (Dictionary<CommercialScope, ScopeState>, HashSet<CommercialScopeIdentity>) BuildTopology(
        IEnumerable<DirectChatProvider> providers)
    {
        var states = new Dictionary<CommercialScope, ScopeState>();
        var identities = new HashSet<CommercialScopeIdentity>();
        foreach (var provider in providers)
        foreach (var model in provider.Models.Values)
        {
            var identity = CommercialScopeIdentity.For(provider, model);
            identities.Add(identity);
            var limits = provider.Limits;
            foreach (var kind in s_kinds)
            {
                var key = identity.Scope(kind);
                if (!states.TryGetValue(key, out var state)) states.Add(key, state = new(kind));
                var cap = kind switch
                {
                    CommercialScopeKind.Provider => limits.ProviderLimit,
                    CommercialScopeKind.Account => limits.AccountLimit,
                    CommercialScopeKind.Model => limits.ModelLimit,
                    _ => limits.KeyLimit,
                };
                if (cap is { } value)
                {
                    if (state.Cap is { } prior && prior != value) throw DirectChatProvider.Invalid();
                    state.Cap = value;
                }
                if (kind != limits.RateScope || limits.RequestsPerWindow is not { } requests) continue;
                if (state.Rate is { } rate && (rate.Cap != requests || rate.Window != limits.RateWindow))
                    throw DirectChatProvider.Invalid();
                state.Rate ??= new(requests, limits.RateWindow);
            }
        }
        foreach (var state in states.Values)
            if (state.Kind == CommercialScopeKind.Provider) state.Cap ??= DirectChatLimits.DefaultProviderLimit;
        return (states, identities);
    }

    internal static bool SharesScope(DirectChatProvider first, DirectChatModel firstModel, DirectChatProvider second,
        DirectChatModel secondModel)
    {
        var left = CommercialScopeIdentity.For(first, firstModel);
        var right = CommercialScopeIdentity.For(second, secondModel);
        return left.Provider == right.Provider || left.Account == right.Account;
    }

    internal CapacityBlock? Probe(DirectChatProvider provider, DirectChatModel model)
    {
        lock (Gate) return Blocker(CommercialScopeIdentity.For(provider, model));
    }

    // Only the applicable rate and occupancy facts. Reading advice never expires debits,
    // changes allowances or arms the dispatcher timer.
    internal void AppendDispatchEvidence(DispatchDigest digest, CommercialScopeIdentity identity)
    {
        lock (Gate)
        {
            var now = _clock.GetTimestamp();
            digest.Add(_closed);
            digest.Add(_active.Count == MaxAttempts);
            foreach (var kind in s_kinds)
            {
                var scope = _scopes[identity.Scope(kind)];
                digest.Add(scope.Revision);
                digest.Add(scope.Cooldown?.Remaining(_clock, now) > TimeSpan.Zero);
                if (scope.Rate is not { } rate) continue;
                digest.Add(rate.ProviderAllowance?.Until.Remaining(_clock, now) > TimeSpan.Zero);
                var activeDebits = rate.Debits.Count;
                foreach (var timestamp in rate.Debits)
                {
                    if (_clock.GetElapsedTime(timestamp, now) < rate.Window) break;
                    activeDebits--;
                }
                digest.Add(activeDebits);
            }
        }
    }

    internal Attempt? TryReserve(DirectChatProvider provider, DirectChatModel model, RouterTicket ticket, bool durableRate = false)
    {
        lock (Gate)
        {
            var identity = CommercialScopeIdentity.For(provider, model);
            if (Blocker(identity) is not null) return null;
            var states = States(identity);
            foreach (var scope in states)
            {
                scope.Occupancy++;
                scope.Revision++;
                if (scope.Rate is { } rate) rate.Unsent++;
            }
            var attempt = new Attempt(this, Guid.NewGuid(), identity, states, provider, model, ticket, durableRate);
            attempt.State = CommercialAttemptState.ReservedUnsent;
            _active.Add(attempt.Id, attempt);
            return attempt;
        }
    }

    internal readonly record struct CapacityBlock(string Reason, CommercialScopeKind? Scope = null);

    private CapacityBlock? Blocker(CommercialScopeIdentity identity)
    {
        if (_closed) return new("commercial_admission_closed");
        if (_active.Count >= MaxAttempts) return new("commercial_attempt_capacity");
        var now = _clock.GetTimestamp();
        CapacityBlock? block = null;
        foreach (var kind in s_kinds)
        {
            var scope = _scopes[identity.Scope(kind)];
            if (scope.RateFences != 0) block ??= new("commercial_rate_recovery_required", kind);
            if (scope.Cooldown is { } cooldown)
            {
                if (ArmWake(cooldown, now)) block ??= new("commercial_rate_backoff", kind);
                else scope.Cooldown = null;
            }
            if (scope.Rate is { } rate)
            {
                rate.Expire(_clock, now);
                if (rate.ProviderAllowance is { } restriction && rate.Unsent >= restriction.Remaining)
                {
                    ArmWake(restriction.Until, now);
                    block ??= new("commercial_observed_rate_limit", kind);
                }
                if (rate.Unsent + rate.Debits.Count >= rate.Cap)
                {
                    if (rate.Debits.TryPeek(out var oldest)) ArmWake(new(oldest, rate.Window), now);
                    block ??= new("commercial_rate_window", kind);
                }
            }
            if (scope.Cap is { } cap && scope.Occupancy >= cap) block ??= new("commercial_scope_capacity", kind);
        }
        return block;
    }

    internal void WakeAfter(TimeSpan duration)
    {
        lock (Gate)
        {
            if (!_closed)
            {
                var now = _clock.GetTimestamp();
                ArmWake(new(now, duration), now);
            }
        }
    }

    private bool ArmWake(Deadline candidate, long now)
    {
        var delay = candidate.Remaining(_clock, now);
        if (delay <= TimeSpan.Zero) return false;
        if (_nextWake is { } previous && previous.Remaining(_clock, now) is var oldDelay && oldDelay <= delay)
        {
            if (oldDelay <= TimeSpan.Zero && _timer is not null) QueueOverdueWake();
            return true;
        }
        _nextWake = candidate;
        RegisterWake(candidate);
        return true;
    }

    private void RegisterWake(Deadline deadline)
    {
        var remaining = deadline.Remaining(_clock, _clock.GetTimestamp());
        for (var attempt = 0; attempt < 3 && remaining > TimeSpan.Zero; attempt++)
        {
            // Retry one late registration against the same deadline. If registration stalls
            // again, a short checkpoint bounds the delay without retrying under the gate.
            var limit = attempt == 2 ? s_timerResolution : s_maxTimerStep;
            var delay = remaining > limit ? limit : remaining;
            SetTimer(delay);
            remaining = deadline.Remaining(_clock, _clock.GetTimestamp());
            if (remaining > TimeSpan.Zero && delay - remaining < s_timerResolution) return;
        }
        QueueOverdueWake();
    }

    private void SetTimer(TimeSpan delay)
    {
        _timer?.Dispose();
        var registration = new WakeRegistration(this);
        _wakeRegistration = registration;
        _timer = _clock.CreateTimer(static state => ((WakeRegistration)state!).Fire(), registration,
            delay, Timeout.InfiniteTimeSpan);
    }

    private void QueueOverdueWake()
    {
        StopTimer();
        var registration = new WakeRegistration(this);
        _wakeRegistration = registration;
        // This path can run inside the router's admission locks. Let the callback
        // claim the wake under Gate and signal the dispatcher after leaving it.
        ThreadPool.UnsafeQueueUserWorkItem(static wake => wake.Fire(), registration, preferLocal: false);
    }

    private void StopTimer()
    {
        _wakeRegistration = null;
        _timer?.Dispose();
        _timer = null;
    }

    private void OnTimer(WakeRegistration registration)
    {
        lock (Gate)
        {
            if (_closed || !ReferenceEquals(_wakeRegistration, registration) || _nextWake is not { } next) return;
            if (next.Remaining(_clock, _clock.GetTimestamp()) > TimeSpan.Zero)
            {
                RegisterWake(next);
                return;
            }
            StopTimer();
            _nextWake = null;
        }
        _wake();
    }

    private sealed class WakeRegistration(CommercialCapacity owner)
    {
        internal void Fire() => owner.OnTimer(this);
    }

    internal CommercialCapacityStatus Status()
    {
        lock (Gate)
        {
            var now = _clock.GetTimestamp();
            return new(_scopes.Values.Count(static s => s.Kind == CommercialScopeKind.Provider),
                _scopes.Values.Count(static s => s.Kind == CommercialScopeKind.Account),
                _scopes.Values.Count(static s => s.Kind == CommercialScopeKind.Model),
                _scopes.Values.Count(static s => s.Kind == CommercialScopeKind.Key),
                _active.Values.Count(static a => a.State == CommercialAttemptState.ReservedUnsent),
                _active.Values.Count(static a => a.State == CommercialAttemptState.SubmissionPossible),
                _active.Values.Count(static a => a.State == CommercialAttemptState.Unknown),
                _scopes.Values.Count(s => s.Cooldown?.Remaining(_clock, now) > TimeSpan.Zero),
                _nextWake is { } next ? (long)Math.Max(0, next.Remaining(_clock, now).TotalMilliseconds) : null)
            {
                ProviderAttemptLimit = TotalLimits(CommercialScopeKind.Provider),
                AccountAttemptLimit = TotalLimits(CommercialScopeKind.Account),
                ModelAttemptLimit = TotalLimits(CommercialScopeKind.Model),
                KeyAttemptLimit = TotalLimits(CommercialScopeKind.Key),
                RateWindowScopes = _scopes.Values.Count(static s => s.Rate is not null),
                ObservedRateScopes = _scopes.Values.Count(s => s.Rate?.ProviderAllowance?.Until.Remaining(_clock, now) > TimeSpan.Zero),
                UncertainRateScopes = _scopes.Values.Count(static s => s.RateFences != 0),
            };
        }
    }

    private int TotalLimits(CommercialScopeKind kind) => _scopes.Values.Where(s => s.Kind == kind).Sum(static s => s.Cap ?? 0);

    internal bool ConfirmRetired(Guid writer, Guid id) => ConfirmReconciled(writer, id, retired: true, confirmRate: false);

    internal void StageRateIngress(Guid writer, Guid id, CommercialScope[] scopes)
    {
        lock (Gate)
        {
            if (_closed || _writer != writer || _rateFences.ContainsKey(id)) return;
            FenceRate(id, scopes.Select(scope => _scopes[scope]).ToArray());
        }
        _wake();
    }

    internal void ObserveVerifiedRate(Guid writer, CommercialScope[] scopes, TimeSpan delay)
    {
        lock (Gate)
        {
            if (_closed || _writer != writer) return;
            var now = _clock.GetTimestamp();
            foreach (var scope in scopes) RecordCooldown(_scopes[scope], delay, now);
        }
        _wake();
    }

    internal bool ConfirmReconciled(Guid writer, Guid id, bool retired, bool confirmRate)
    {
        var changed = false;
        lock (Gate)
        {
            if (_closed || _writer != writer) return false;
            if (confirmRate && _rateFences.Remove(id, out var scopes))
            {
                foreach (var scope in scopes)
                {
                    scope.RateFences--;
                    scope.Revision++;
                }
                changed = true;
            }
            if (retired && _active.TryGetValue(id, out var attempt) && attempt.State == CommercialAttemptState.Unknown)
            {
                attempt.Release(CommercialAttemptState.UpstreamRetired);
                changed = true;
            }
        }
        if (changed) _wake();
        return changed;
    }

    private void FenceRate(Guid id, ScopeState[] scopes)
    {
        _rateFences.Add(id, scopes);
        foreach (var scope in scopes)
        {
            scope.RateFences++;
            scope.Revision++;
        }
    }

    private void RecordCooldown(ScopeState scope, TimeSpan delay, long now)
    {
        if (delay > TimeSpan.Zero && (scope.Cooldown is not { } old || old.Remaining(_clock, now) < delay))
        {
            scope.Cooldown = new(now, delay);
            scope.Revision++;
        }
        if (!_closed && scope.Cooldown is { } cooling) ArmWake(cooling, now);
    }

    private ScopeState[] States(CommercialScopeIdentity identity) => s_kinds.Select(kind => _scopes[identity.Scope(kind)]).ToArray();
    private static RouterConfigException InvalidRecovery() => new("commercial admission requires qualified one-use recovery evidence");

    public void Dispose()
    {
        lock (Gate)
        {
            _closed = true;
            _nextWake = null;
            StopTimer();
        }
    }

    internal sealed class Attempt(CommercialCapacity owner, Guid id, CommercialScopeIdentity identity, ScopeState[] states,
        DirectChatProvider? provider = null, DirectChatModel? model = null, RouterTicket? ticket = null, bool durableRate = false)
    {
        private CommercialAttemptState _state;
        private long _submissionAt;
        private TimeSpan _observedHold;
        private bool _rateKnown;
        internal Guid Id { get; } = id;
        internal Guid Writer => owner._writer;
        internal CommercialScopeIdentity Identity => identity;
        internal (bool Known, long HoldTicks) RateEvidence
        {
            get { lock (owner.Gate) return (_rateKnown, _observedHold.Ticks); }
        }
        internal CommercialAttemptState State
        {
            get { lock (owner.Gate) return _state; }
            set { lock (owner.Gate) Transition(value); }
        }

        internal bool TryAuthorize(DirectChatBinding binding, ControlledChatPermit permit, CancellationToken ct) =>
            TryAuthorizeWrite(binding, () => !ct.IsCancellationRequested && permit.TryConsume(binding), ct);

        internal bool TryAuthorizeWrite(DirectChatBinding binding, Func<bool> consume, CancellationToken ct)
        {
            lock (owner.Gate)
            {
                if (owner._closed || ct.IsCancellationRequested || _state != CommercialAttemptState.ReservedUnsent ||
                    binding.Invocation != Id || binding.Writer != Writer || provider != binding.Provider || model != binding.Model ||
                    ticket?.Id != binding.Ticket) return false;
                var now = owner._clock.GetTimestamp();
                foreach (var scope in states)
                {
                    if (scope.RateFences != 0 || scope.Cooldown?.Remaining(owner._clock, now) > TimeSpan.Zero) return false;
                    scope.Rate?.Expire(owner._clock, now);
                    if (scope.Rate?.ProviderAllowance?.Remaining == 0) return false;
                }
                if (ct.IsCancellationRequested || !consume()) return false;
                _submissionAt = now;
                foreach (var scope in states)
                    if (scope.Rate is { } rate)
                    {
                        rate.Unsent--;
                        rate.Debits.Enqueue(now);
                        scope.Revision++;
                        if (rate.ProviderAllowance is { } allowance)
                            rate.ProviderAllowance = allowance with { Remaining = allowance.Remaining - 1 };
                    }
                Transition(CommercialAttemptState.SubmissionPossible);
                return true;
            }
        }

        internal CapacityBlock? ProbeReserved()
        {
            lock (owner.Gate)
            {
                if (owner._closed || _state != CommercialAttemptState.ReservedUnsent) return new("commercial_admission_closed");
                var now = owner._clock.GetTimestamp();
                foreach (var scope in states)
                {
                    if (scope.RateFences != 0) return new("commercial_rate_recovery_required", scope.Kind);
                    if (scope.Cooldown is { } delay && owner.ArmWake(delay, now)) return new("commercial_rate_backoff", scope.Kind);
                    scope.Rate?.Expire(owner._clock, now);
                    if (scope.Rate?.ProviderAllowance is { Remaining: 0 } allowance)
                    {
                        owner.ArmWake(allowance.Until, now);
                        return new("commercial_observed_rate_limit", scope.Kind);
                    }
                }
                return null;
            }
        }

        internal void ObserveHeaders(HttpResponseMessage response)
        {
            var declaration = provider!;
            if (response.IsSuccessStatusCode && declaration.Limits.RemainingAfterAttemptHeader is { } header &&
                response.Headers.TryGetValues(header, out var values) && DirectChatMetrics.Single(values) is { } value &&
                int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var available) && available >= 0)
                RecordRemaining(available, declaration.Limits.RateScope);
            if (response.StatusCode != HttpStatusCode.TooManyRequests) return;
            var observed = DirectChatRetryAfter.ReadHeaders(response.Headers, declaration.Response.RetryAfter, owner._clock.GetUtcNow());
            RecordBackoff(DirectChatRetryAfter.Delay(observed, declaration.Limits.MissingRetry));
        }

        private void RecordRemaining(int reported, CommercialScopeKind kind)
        {
            lock (owner.Gate)
            {
                var scope = owner._scopes[identity.Scope(kind)];
                var now = owner._clock.GetTimestamp();
                if (_state != CommercialAttemptState.SubmissionPossible || scope.Rate is not { } rate ||
                    reported > rate.Cap || owner._clock.GetElapsedTime(_submissionAt, now) >= rate.Window) return;
                rate.Expire(owner._clock, now);
                // The response is bound to this attempt. No other current debit is proved
                // present in the vendor count, so charge all of them against the report.
                var conservative = Math.Max(0, reported - (rate.Debits.Count - 1));
                if (rate.ProviderAllowance is { } prior) conservative = Math.Min(prior.Remaining, conservative);
                rate.ProviderAllowance = new(conservative, new(now, rate.Window));
                scope.Revision++;
                // A whole-window hold across reopen conservatively retains a validated
                // allowance whose debits and elapsed time cannot be reconstructed exactly.
                if (conservative < rate.Cap && rate.Window > _observedHold) _observedHold = rate.Window;
                if (!owner._closed) owner.ArmWake(rate.ProviderAllowance.Value.Until, now);
            }
            owner._wake();
        }

        internal void ObserveMappedBackoff(DirectChatMetric observation) =>
            RecordBackoff(DirectChatRetryAfter.Delay(observation, provider!.Limits.MissingRetry));

        private void RecordBackoff(TimeSpan delay)
        {
            var declaration = provider!;
            lock (owner.Gate)
            {
                if (_state != CommercialAttemptState.SubmissionPossible) return;
                var scope = owner._scopes[identity.Scope(declaration.Limits.RateScope)];
                _rateKnown = true;
                if (delay > _observedHold) _observedHold = delay;
                owner.RecordCooldown(scope, delay, owner._clock.GetTimestamp());
            }
            owner._wake();
        }

        internal void Finish(bool upstreamRetired)
        {
            lock (owner.Gate)
            {
                if (_state == CommercialAttemptState.ReservedUnsent) Release(CommercialAttemptState.NeverSent);
                else if (_state == CommercialAttemptState.SubmissionPossible)
                {
                    if (upstreamRetired)
                    {
                        _rateKnown = true;
                        Release(CommercialAttemptState.UpstreamRetired);
                    }
                    else
                    {
                        if (durableRate && !_rateKnown) owner.FenceRate(Id, [owner._scopes[identity.Scope(provider!.Limits.RateScope)]]);
                        Transition(CommercialAttemptState.Unknown);
                    }
                }
                else return;
            }
            owner._wake();
        }

        internal void Release(CommercialAttemptState state)
        {
            foreach (var scope in states)
            {
                scope.Occupancy--;
                scope.Revision++;
                if (_state == CommercialAttemptState.ReservedUnsent && scope.Rate is { } rate) rate.Unsent--;
            }
            owner._active.Remove(Id);
            Transition(state);
        }

        private void Transition(CommercialAttemptState state)
        {
            _state = state;
            if (ticket is not null) Volatile.Write(ref ticket.CommercialAttemptState, state switch
            {
                CommercialAttemptState.ReservedUnsent => "reserved_unsent",
                CommercialAttemptState.SubmissionPossible => "submission_possible",
                CommercialAttemptState.NeverSent => "never_sent",
                CommercialAttemptState.UpstreamRetired => "upstream_retired",
                _ => "unknown",
            });
        }
    }

    internal sealed class ScopeState(CommercialScopeKind kind)
    {
        internal readonly CommercialScopeKind Kind = kind;
        internal int? Cap;
        internal long Revision;
        internal int Occupancy;
        internal int RateFences;
        internal RateState? Rate;
        internal Deadline? Cooldown;
    }

    internal sealed class RateState(int cap, TimeSpan window)
    {
        internal readonly int Cap = cap;
        internal readonly TimeSpan Window = window;
        internal readonly Queue<long> Debits = new();
        internal int Unsent;
        internal ObservedAllowance? ProviderAllowance;

        internal void Expire(TimeProvider clock, long now)
        {
            while (Debits.TryPeek(out var committed) && clock.GetElapsedTime(committed, now) >= Window)
                Debits.Dequeue();
            if (ProviderAllowance?.Until.Remaining(clock, now) <= TimeSpan.Zero) ProviderAllowance = null;
        }
    }

    internal readonly record struct ObservedAllowance(int Remaining, Deadline Until);

    internal readonly record struct Deadline(long Started, TimeSpan Delay)
    {
        internal TimeSpan Remaining(TimeProvider clock, long now) => Delay - clock.GetElapsedTime(Started, now);
    }

}
