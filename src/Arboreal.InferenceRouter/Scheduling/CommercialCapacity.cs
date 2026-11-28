using System.Globalization;
using System.Net;
using System.Net.Http.Headers;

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

// The controlled issuer supplies one recovery grant. A durable writer fence and recovery of
// the attempt/rate journal belong to the same production authority as spend reservation.
internal sealed class CommercialRecovery(Guid writer, IReadOnlyList<RecoveredCommercialAttempt> unknown,
    IReadOnlyList<RecoveredCommercialRestriction>? restrictions = null)
{
    private int _claimed;
    internal Guid Writer { get; } = writer;
    internal IReadOnlyList<RecoveredCommercialAttempt> Unknown { get; } = Array.AsReadOnly(unknown.ToArray());
    internal IReadOnlyList<RecoveredCommercialRestriction> Restrictions { get; } = Array.AsReadOnly(restrictions?.ToArray() ?? []);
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
}

internal sealed class CommercialCapacity : IDisposable
{
    private const int MaxAttempts = 4096;
    private static readonly CommercialScopeKind[] s_kinds =
        [CommercialScopeKind.Provider, CommercialScopeKind.Account, CommercialScopeKind.Model, CommercialScopeKind.Key];
    private static readonly TimeSpan s_maxTimerStep = TimeSpan.FromDays(1);
    private readonly TimeProvider _clock;
    private readonly Action _wake;
    private readonly Dictionary<CommercialScope, ScopeState> _scopes;
    private readonly Dictionary<Guid, Attempt> _active = [];
    private readonly Guid _writer;
    private Deadline? _nextWake;
    private ITimer? _timer;
    private bool _closed;

    // The router and queue gates can enclose this small in-memory gate. No call made under
    // this gate enters the router, a queue, the credential issuer, or any durable adapter.
    internal object Gate { get; } = new();

    internal CommercialCapacity(IEnumerable<DirectChatProvider> providers, CommercialRecovery recovery,
        TimeProvider clock, Action wake)
    {
        _clock = clock;
        _wake = wake;
        (_scopes, var known) = BuildTopology(providers);
        if (recovery.Unknown.Count > MaxAttempts || recovery.Restrictions.Count > _scopes.Count) throw InvalidRecovery();
        _writer = recovery.Writer;
        foreach (var entry in recovery.Unknown)
        {
            if (entry.Id == Guid.Empty || !known.Contains(entry.Scope) || _active.ContainsKey(entry.Id)) throw InvalidRecovery();
            var states = States(entry.Scope);
            foreach (var scope in states)
            {
                scope.Occupancy++;
                scope.Rate?.Debits.Enqueue(_clock.GetTimestamp());
            }
            _active.Add(entry.Id, new(this, entry.Id, entry.Scope, states) { State = CommercialAttemptState.Unknown });
        }
        foreach (var restriction in recovery.Restrictions)
        {
            if (restriction.Remaining <= TimeSpan.Zero || !_scopes.TryGetValue(restriction.Scope, out var scope) || scope.Cooldown is not null)
                throw InvalidRecovery();
            var now = _clock.GetTimestamp();
            scope.Cooldown = new(now, restriction.Remaining);
        }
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

    internal Attempt? TryReserve(DirectChatProvider provider, DirectChatModel model, RouterTicket ticket)
    {
        lock (Gate)
        {
            var identity = CommercialScopeIdentity.For(provider, model);
            if (Blocker(identity) is not null) return null;
            var states = States(identity);
            foreach (var scope in states)
            {
                scope.Occupancy++;
                if (scope.Rate is { } rate) rate.Unsent++;
            }
            var attempt = new Attempt(this, Guid.NewGuid(), identity, states, provider, model, ticket);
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
        if (_nextWake is { } previous && previous.Remaining(_clock, now) is var oldDelay &&
            oldDelay > TimeSpan.Zero && oldDelay <= delay) return true;
        _nextWake = candidate;
        SetTimer(delay);
        return true;
    }

    private void SetTimer(TimeSpan delay)
    {
        _timer?.Dispose();
        _timer = _clock.CreateTimer(static state => ((CommercialCapacity)state!).OnTimer(), this,
            delay > s_maxTimerStep ? s_maxTimerStep : delay, System.Threading.Timeout.InfiniteTimeSpan);
    }

    private void OnTimer()
    {
        lock (Gate)
        {
            if (_closed || _nextWake is not { } next) return;
            var delay = next.Remaining(_clock, _clock.GetTimestamp());
            if (delay > TimeSpan.Zero)
            {
                SetTimer(delay);
                return;
            }
            _nextWake = null;
        }
        _wake();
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
            };
        }
    }

    private int TotalLimits(CommercialScopeKind kind) => _scopes.Values.Where(s => s.Kind == kind).Sum(static s => s.Cap ?? 0);

    internal bool ConfirmRetired(Guid writer, Guid id)
    {
        lock (Gate)
        {
            if (_closed || _writer != writer || !_active.TryGetValue(id, out var attempt) ||
                attempt.State != CommercialAttemptState.Unknown) return false;
            attempt.Release(CommercialAttemptState.UpstreamRetired);
        }
        _wake();
        return true;
    }

    private ScopeState[] States(CommercialScopeIdentity identity) => s_kinds.Select(kind => _scopes[identity.Scope(kind)]).ToArray();
    private static RouterConfigException InvalidRecovery() => new("commercial admission requires qualified one-use recovery evidence");

    public void Dispose()
    {
        lock (Gate)
        {
            _closed = true;
            _timer?.Dispose();
            _timer = null;
        }
    }

    internal sealed class Attempt(CommercialCapacity owner, Guid id, CommercialScopeIdentity identity, ScopeState[] states,
        DirectChatProvider? provider = null, DirectChatModel? model = null, RouterTicket? ticket = null)
    {
        private CommercialAttemptState _state;
        private long _submissionAt;
        internal Guid Id { get; } = id;
        internal Guid Writer => owner._writer;
        internal CommercialAttemptState State
        {
            get { lock (owner.Gate) return _state; }
            set { lock (owner.Gate) Transition(value); }
        }

        internal bool TryAuthorize(DirectChatBinding binding, ControlledChatPermit permit, CancellationToken ct)
        {
            lock (owner.Gate)
            {
                if (owner._closed || ct.IsCancellationRequested || _state != CommercialAttemptState.ReservedUnsent ||
                    binding.Invocation != Id || binding.Writer != Writer || provider != binding.Provider || model != binding.Model ||
                    ticket?.Id != binding.Ticket) return false;
                var now = owner._clock.GetTimestamp();
                foreach (var scope in states)
                {
                    if (scope.Cooldown?.Remaining(owner._clock, now) > TimeSpan.Zero) return false;
                    scope.Rate?.Expire(owner._clock, now);
                    if (scope.Rate?.ProviderAllowance?.Remaining == 0) return false;
                }
                if (!permit.TryConsume(binding)) return false;
                _submissionAt = now;
                foreach (var scope in states)
                    if (scope.Rate is { } rate)
                    {
                        rate.Unsent--;
                        rate.Debits.Enqueue(now);
                        if (rate.ProviderAllowance is { } allowance)
                            rate.ProviderAllowance = allowance with { Remaining = allowance.Remaining - 1 };
                    }
                Transition(CommercialAttemptState.SubmissionPossible);
                return true;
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
            var delay = RetryAfter(response.Headers, declaration.Response.RetryAfter, owner._clock.GetUtcNow(), declaration.Limits.MissingRetry);
            RecordBackoff(delay);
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
                if (!owner._closed) owner.ArmWake(rate.ProviderAllowance.Value.Until, now);
            }
            owner._wake();
        }

        internal void ObserveMappedBackoff(DirectChatMetric observation) => RecordBackoff(
            observation is { State: "available", Value: >= 0 }
                ? TimeSpan.FromMilliseconds(observation.Value.Value) : provider!.Limits.MissingRetry);

        private void RecordBackoff(TimeSpan delay)
        {
            var declaration = provider!;
            lock (owner.Gate)
            {
                if (_state != CommercialAttemptState.SubmissionPossible) return;
                var scope = owner._scopes[identity.Scope(declaration.Limits.RateScope)];
                var now = owner._clock.GetTimestamp();
                if (delay > TimeSpan.Zero && (scope.Cooldown is not { } old || old.Remaining(owner._clock, now) < delay))
                    scope.Cooldown = new(now, delay);
                if (!owner._closed && scope.Cooldown is { } cooling) owner.ArmWake(cooling, now);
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
                    if (upstreamRetired) Release(CommercialAttemptState.UpstreamRetired);
                    else Transition(CommercialAttemptState.Unknown);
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
        internal int Occupancy;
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

    private static TimeSpan RetryAfter(HttpResponseHeaders headers, DirectChatScalar? mapped, DateTimeOffset now, TimeSpan fallback)
    {
        var standard = Read("Retry-After", DirectChatScalarUnit.Seconds, allowDate: true);
        var custom = mapped is { Source: DirectChatScalarSource.Header } value ? Read(value.Name, value.Unit, allowDate: false) : null;
        if (standard is null && custom is null) return fallback;
        var milliseconds = Math.Max(standard ?? 0, custom ?? 0);
        if (milliseconds <= 0) return TimeSpan.Zero;
        return milliseconds >= (decimal)TimeSpan.MaxValue.TotalMilliseconds ? TimeSpan.MaxValue : TimeSpan.FromMilliseconds((double)milliseconds);

        decimal? Read(string header, DirectChatScalarUnit unit, bool allowDate)
        {
            if (!headers.TryGetValues(header, out var values) || DirectChatMetrics.Single(values) is not { } text) return null;
            if (allowDate && DateTimeOffset.TryParseExact(text, "R", CultureInfo.InvariantCulture,
                    DateTimeStyles.AssumeUniversal, out var date)) return (decimal)(date - now).TotalMilliseconds;
            if (!text.All(char.IsAsciiDigit)) return null;
            if (!decimal.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var raw) || raw > decimal.MaxValue / 1000)
                return decimal.MaxValue;
            return unit switch
            {
                DirectChatScalarUnit.Seconds => raw * 1000,
                DirectChatScalarUnit.UnixSeconds => raw * 1000 - now.ToUnixTimeMilliseconds(),
                DirectChatScalarUnit.UnixMilliseconds => raw - now.ToUnixTimeMilliseconds(),
                _ => raw,
            };
        }
    }
}
