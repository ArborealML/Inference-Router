using System.Collections.Immutable;

namespace Arboreal.InferenceRouter.Lifecycle;

internal sealed partial class ServingBrokerLedger
{
    internal TuningBrokerReply ReadTuning(TuningAcquire acquire)
    {
        if (!acquire.IsValid()) return new(TuningBrokerOutcome.Refused);
        return ReadTuning(acquire, ReadCurrent()?.Record);
    }

    internal TuningBrokerReply AcquireTuning(TuningAcquire acquire, DateTimeOffset now)
    {
        if (!acquire.IsValid()) return new(TuningBrokerOutcome.Refused);
        using var mutation = _mutate.EnterScope();
        var current = ReadCurrent();
        var prior = ReadTuning(acquire, current?.Record);
        if (prior.Outcome != TuningBrokerOutcome.Refused || current is null) return prior;
        var record = current.Record;
        if (acquire.Expires <= now || TuningBrokerProtocol.IssuedAt(acquire.Id) > now + TuningBrokerProtocol.ClockSkew ||
            record.IssuerEpoch != issuerEpoch || record.ManagerOperations is not { } operations ||
            operations.Authority != acquire.Authority || !MatchesOpen(record, acquire.Route) ||
            record.Tuning?.Current is not null || record.Binding.TotalSlots != 1 || HasOutstandingUses(record) ||
            operations.Records.Any(static operation => !operation.IsSettled))
            return new(TuningBrokerOutcome.Refused);

        var tuning = CompactTuning(record.Tuning ?? TuningBrokerState.Empty, now);
        // Reserve space for the eventual release at acquisition. A retained floor
        // prevents compacted IDs from becoming fresh after clock rollback.
        if (tuning.Released.Length >= TuningBrokerProtocol.ReleasedLimit ||
            TuningBrokerProtocol.IssuedAt(acquire.Id)?.ToUnixTimeMilliseconds() <= tuning.ReplayFloorMilliseconds)
            return new(TuningBrokerOutcome.Refused);
        var lease = new TuningLease(acquire, TuningLeasePhase.Pending, null, [], [], [], 0, 0);
        return WriteTuning(current, tuning with { Current = lease })
            ? new(TuningBrokerOutcome.Pending) : new(TuningBrokerOutcome.Unknown);
    }

    internal TuningBrokerReply DrainTuning(TuningAcquire acquire)
    {
        if (!acquire.IsValid()) return new(TuningBrokerOutcome.Refused);
        using var mutation = _mutate.EnterScope();
        var current = ReadCurrent();
        var previous = ReadTuning(acquire, current?.Record);
        if (previous.Outcome is not (TuningBrokerOutcome.Pending or TuningBrokerOutcome.Held) ||
            current?.Record.Tuning is not { Current: { } lease } tuning) return previous;

        var originals = lease.Originals.Select(static original => original.Phase == TuningOriginalPhase.Claimed
            ? original with { Phase = TuningOriginalPhase.NoUse } : original).ToImmutableArray();
        return WriteTuning(current, tuning with
        {
            Current = lease with { Phase = TuningLeasePhase.Draining, Originals = originals, LastIdleChallenge = null },
        }) ? new(TuningBrokerOutcome.Draining) : new(TuningBrokerOutcome.Unknown);
    }

    internal TuningBrokerReply FenceAbsentTuning(TuningAcquire acquire, DateTimeOffset now)
    {
        if (!acquire.IsValid()) return new(TuningBrokerOutcome.Refused);
        using var mutation = _mutate.EnterScope();
        var current = ReadCurrent();
        var previous = ReadTuning(acquire, current?.Record);
        if (current is null || previous.Outcome != TuningBrokerOutcome.Refused ||
            current.Record.ManagerOperations?.Authority != acquire.Authority) return previous;
        var tuning = CompactTuning(current.Record.Tuning ?? TuningBrokerState.Empty, now);
        var issued = TuningBrokerProtocol.IssuedAt(acquire.Id)!.Value.ToUnixTimeMilliseconds();
        if (acquire.Expires <= now || issued <= tuning.ReplayFloorMilliseconds)
        {
            var retainedFloor = current.Record.Tuning?.ReplayFloorMilliseconds ?? 0;
            return retainedFloor >= issued || WriteTuning(current, tuning with
                { ReplayFloorMilliseconds = Math.Max(issued, tuning.ReplayFloorMilliseconds) })
                ? new(TuningBrokerOutcome.Released) : new(TuningBrokerOutcome.Unknown);
        }
        // A different current lease already reserved one receipt position.
        var limit = TuningBrokerProtocol.ReleasedLimit - (tuning.Current is null ? 0 : 1);
        if (tuning.Released.Length >= limit) return new(TuningBrokerOutcome.Unknown);
        return WriteTuning(current, tuning with { Released = tuning.Released.Add(acquire) })
            ? new(TuningBrokerOutcome.Released) : new(TuningBrokerOutcome.Unknown);
    }

    internal TuningBrokerReply ReleaseTuning(TuningAcquire acquire, Guid observedIdle)
    {
        if (!acquire.IsValid()) return new(TuningBrokerOutcome.Refused);
        using var mutation = _mutate.EnterScope();
        var current = ReadCurrent();
        var previous = ReadTuning(acquire, current?.Record);
        if (previous.Outcome != TuningBrokerOutcome.Draining || current?.Record.Tuning is not { Current: { } lease } tuning)
            return previous;
        if (observedIdle == Guid.Empty || lease.LastIdleChallenge != observedIdle || HasOutstandingUses(current.Record) ||
            lease.Originals.Any(static original => original.Phase is TuningOriginalPhase.Claimed or TuningOriginalPhase.Accepted) ||
            current.Record.ManagerOperations is not { } window || window.Records.Any(static operation => !operation.IsSettled))
            return previous;

        return WriteTuning(current, tuning with { Current = null, Released = tuning.Released.Add(acquire) })
            ? new(TuningBrokerOutcome.Released) : new(TuningBrokerOutcome.Unknown);
    }

    internal ServingBrokerUse? ReserveTuningExchange(TuningAcquire acquire, TuningExchange exchange, DateTimeOffset now)
    {
        using var mutation = _mutate.EnterScope();
        if (!acquire.IsValid() || !exchange.IsValid() || exchange.Lease != acquire.Id ||
            ReadCurrent() is not { Record: { Tuning: { Current: { } lease } tuning } record } current ||
            lease.Acquire != acquire || record.IssuerEpoch != issuerEpoch || !record.Open || record.Close is not null ||
            HasOutstandingUses(record) || lease.Challenges.Length >= TuningBrokerProtocol.ChallengeLimit ||
            lease.Challenges.Contains(exchange.Challenge) || !MayBeginExchange(lease, exchange.DrainProbe, now))
            return null;

        Guid? originalUse = null;
        if (exchange.Kind == TuningExchangeKind.Observe && exchange.Original is { } request)
        {
            if (lease.Phase == TuningLeasePhase.Pending ||
                lease.Originals.FirstOrDefault(original => original.Request == request) is not
                    { Phase: TuningOriginalPhase.Retired, Use: { } useId }) return null;
            originalUse = useId;
        }
        var pending = record.ManagerOperations?.Records.Any(static operation => !operation.IsSettled) != false;
        if (pending) return null;

        var next = lease with { Challenges = lease.Challenges.Add(exchange.Challenge), LastIdleChallenge = null };
        if (exchange.Kind == TuningExchangeKind.Count)
        {
            if (lease.Phase != TuningLeasePhase.Held || acquire.Expires <= now || lease.CountCalls >= TuningBrokerProtocol.CountLimit ||
                lease.CountBytes + exchange.BodyLength > TuningBrokerProtocol.CountByteLimit ||
                lease.Originals.Any(static original => original.Phase is TuningOriginalPhase.Claimed or TuningOriginalPhase.Accepted))
                return null;
            next = next with { CountCalls = lease.CountCalls + 1, CountBytes = lease.CountBytes + exchange.BodyLength };
        }

        var kind = exchange.Kind == TuningExchangeKind.Count ? ServingBrokerUseKind.TuningCount : ServingBrokerUseKind.TuningObserve;
        var exact = new TuningSocketBinding(acquire.Id, exchange.Challenge, exchange.Original, exchange.BodySha256,
            exchange.BodyLength, originalUse, exchange.DrainProbe);
        var use = new ServingBrokerUse(Guid.NewGuid(), acquire.Route, kind, exchange.Challenge, null,
            ServingBrokerUsePhase.Reserved, Tuning: exact);
        return Write(current, record with { Uses = record.Uses.Add(use), Tuning = tuning with { Current = next } }) ? use : null;
    }

    internal bool MayWriteTuningExchange(ServingBrokerUse bound, DateTimeOffset now)
    {
        using var mutation = _mutate.EnterScope();
        return bound is { Phase: ServingBrokerUsePhase.Issued, Accepted: not null, Tuning: { } exact } &&
            ReadCurrent()?.Record is { Tuning.Current: { } lease, Open: true, Close: null } record &&
            record.IssuerEpoch == issuerEpoch && lease.Acquire.Id == exact.Lease && record.Uses.Contains(bound) &&
            MayBeginExchange(lease, exact.DrainProbe, now);
    }

    private static bool MayBeginExchange(TuningLease lease, bool drainProbe, DateTimeOffset now) =>
        drainProbe ? lease.Phase == TuningLeasePhase.Draining :
        lease.Phase is TuningLeasePhase.Pending or TuningLeasePhase.Held && lease.Acquire.Expires > now;

    // Terminal proof and a successful observation are independent. A malformed reply still
    // retires the exact physical use once its socket and worker have been proven finished.
    internal bool CompleteTuningExchange(ServingBrokerUse expected, ServingHostTerminalProof terminal,
        TuningIdleEvidence? idle, TuningCountReceipt? count, DateTimeOffset now)
    {
        using var mutation = _mutate.EnterScope();
        if (expected is not { Phase: ServingBrokerUsePhase.Issued, Accepted: { } accepted, Tuning: { } exact } ||
            !terminal.Binds(accepted) || ReadCurrent() is not { Record: { Tuning: { Current: { } lease } tuning } record } current ||
            lease.Acquire.Id != exact.Lease || record.Uses.IndexOf(expected) is var index && index < 0 ||
            expected.Kind is not (ServingBrokerUseKind.TuningObserve or ServingBrokerUseKind.TuningCount))
            return false;

        var next = lease;
        var validEvidence = terminal.Kind == ServingHostTerminalKind.WorkTerminal && (expected.Kind switch
        {
            ServingBrokerUseKind.TuningObserve => idle is { } report && report.IsIdle(lease.Acquire, accepted) &&
                (lease.ExclusionSha256 is null || lease.ExclusionSha256 == report.ExclusionSha256),
            ServingBrokerUseKind.TuningCount => count is { } observed && observed.IsValid() &&
                observed.BodySha256 == exact.BodySha256 && lease.ExclusionSha256 == accepted.ExclusionDigest,
            _ => false,
        });

        if (validEvidence && expected.Kind == ServingBrokerUseKind.TuningObserve)
        {
            next = lease with
            {
                Phase = lease.Phase == TuningLeasePhase.Pending && lease.Acquire.Expires > now
                    ? TuningLeasePhase.Held : lease.Phase,
                ExclusionSha256 = idle!.ExclusionSha256,
                LastIdleChallenge = exact.Original is null ? exact.Challenge : null,
            };
        }
        else if (validEvidence && count is { } receipt && lease.Phase == TuningLeasePhase.Held && lease.Acquire.Expires > now)
        {
            var prior = lease.Counts.FirstOrDefault(row => row.BodySha256 == receipt.BodySha256);
            validEvidence = prior is null || prior == receipt;
            if (prior is null) next = lease with { Counts = lease.Counts.Add(receipt) };
            else if (!validEvidence) next = lease with { Phase = TuningLeasePhase.Draining, LastIdleChallenge = null };
        }
        else
        {
            validEvidence = false;
        }

        var updated = record with { Uses = record.Uses.RemoveAt(index), Tuning = tuning with { Current = next } };
        return Write(current, updated) && validEvidence;
    }

    internal TuningOriginal? ClaimTuningOriginal(TuningAcquire acquire, Guid request, string bodySha256, int outputAllowance,
        DateTimeOffset now)
    {
        if (!acquire.IsValid() || request == Guid.Empty || outputAllowance <= 0 ||
            !OperationHeadProtocol.IsCanonicalDigest(bodySha256)) return null;
        using var mutation = _mutate.EnterScope();
        if (ReadCurrent() is not { Record: { Tuning: { Current: { } lease } tuning } record } current ||
            record.IssuerEpoch != issuerEpoch || lease.Acquire != acquire || lease.Phase != TuningLeasePhase.Held ||
            acquire.Expires <= now || HasOutstandingUses(record) || lease.Originals.Length >= TuningBrokerProtocol.OriginalLimit ||
            lease.Originals.Any(original => original.Request == request ||
                original.Phase is TuningOriginalPhase.Claimed or TuningOriginalPhase.Accepted) ||
            lease.Counts.FirstOrDefault(count => count.BodySha256 == bodySha256) is not { } receipt ||
            receipt.OutputAllowance != outputAllowance ||
            receipt.PromptTokens + (long)outputAllowance + receipt.ContextReserve > receipt.Context)
            return null;
        var original = new TuningOriginal(request, receipt, TuningOriginalPhase.Claimed);
        return WriteTuning(current, tuning with { Current = lease with { Originals = lease.Originals.Add(original),
            LastIdleChallenge = null } }) ? original : null;
    }

    internal TuningOriginal? ReadTuningOriginal(TuningAcquire acquire, Guid request) =>
        acquire.IsValid() && ReadCurrent()?.Record is { Tuning.Current: { } lease } record &&
        record.IssuerEpoch == issuerEpoch && lease.Acquire == acquire
            ? lease.Originals.FirstOrDefault(original => original.Request == request) : null;

    private TuningBrokerReply ReadTuning(TuningAcquire acquire, ServingBrokerRecord? record)
    {
        if (record is null || record.IssuerEpoch != issuerEpoch) return new(TuningBrokerOutcome.Unknown);
        if (record.Tuning?.Current is { } lease && lease.Acquire.Id == acquire.Id)
            return new(lease.Acquire != acquire ? TuningBrokerOutcome.Conflict : lease.Phase switch
            {
                TuningLeasePhase.Pending => TuningBrokerOutcome.Pending,
                TuningLeasePhase.Held => TuningBrokerOutcome.Held,
                _ => TuningBrokerOutcome.Draining,
            });
        if (record.Tuning?.Released.FirstOrDefault(row => row.Id == acquire.Id) is { } released)
            return new(released == acquire ? TuningBrokerOutcome.Released : TuningBrokerOutcome.Conflict);
        return new(TuningBrokerOutcome.Refused);
    }

    private static TuningBrokerState CompactTuning(TuningBrokerState tuning, DateTimeOffset now)
    {
        var floor = tuning.ReplayFloorMilliseconds;
        var retained = tuning.Released.RemoveAll(released =>
        {
            if (released.Expires > now) return false;
            floor = Math.Max(floor, TuningBrokerProtocol.IssuedAt(released.Id)!.Value.ToUnixTimeMilliseconds());
            return true;
        });
        return tuning with { Released = retained, ReplayFloorMilliseconds = floor };
    }

    private bool WriteTuning(ServingBrokerSnapshot current, TuningBrokerState tuning) =>
        Write(current, current.Record with { FormatVersion = ServingBrokerRecord.TuningFormat, Tuning = tuning });

    private static bool AdmitsTuningOffer(ServingBrokerRecord record, ManagerOffer offer, DateTimeOffset now)
    {
        if (offer.Tuning is not { } binding) return record.Tuning?.Current is null;
        return offer.Kind == ManagerOfferKind.Dispatch && record.Tuning?.Current is { Phase: TuningLeasePhase.Held } lease &&
            lease.Acquire.Id == binding.Lease && lease.Acquire.Expires > now &&
            lease.Acquire.Route == offer.Route && lease.Acquire.Target == offer.Recipe &&
            lease.Acquire.CredentialEpoch == offer.CredentialEpoch && lease.Acquire.Authority == offer.Authority &&
            !HasOutstandingUses(record) && lease.Originals.Any(original => original.Request == binding.Request &&
                original.Count.BodySha256 == offer.BodyDigest &&
                (original.Phase == TuningOriginalPhase.Claimed || original.Phase == TuningOriginalPhase.Accepted &&
                    original.Ticket == offer.Ticket && original.Operation == offer.Operation));
    }

    private static ServingBrokerRecord ChangeTuningOriginal(ServingBrokerRecord record, TuningSampleBinding binding,
        Func<TuningOriginal, TuningOriginal> change)
    {
        if (record.Tuning is not { Current: { } lease } tuning || lease.Acquire.Id != binding.Lease) return record;
        for (var index = 0; index < lease.Originals.Length; index++)
        {
            var original = lease.Originals[index];
            if (original.Request != binding.Request) continue;
            return record with { Tuning = tuning with
            {
                Current = lease with { Originals = lease.Originals.SetItem(index, change(original)) },
            } };
        }
        return record;
    }

    private static bool AdmitsTuningApplication(ServingBrokerRecord record, VerifiedInstanceInvocation invocation)
    {
        if (invocation.Tuning is not { } binding) return record.Tuning?.Current is null;
        return record.Tuning?.Current is { Phase: TuningLeasePhase.Held } lease &&
            lease.Acquire.Id == binding.Lease && lease.Acquire.Expires > DateTimeOffset.UtcNow &&
            record.ManagerOperations?.Records.Any(row => row.Offer.Operation == invocation.Id && row.Offer.Tuning == binding &&
                row.Offer.Route == invocation.Route && !row.IsSettled && !row.CancelRequested &&
                row.Effect == ManagerEffect.Possible) == true &&
            lease.Originals.Any(original => original.Request == binding.Request && original.Phase == TuningOriginalPhase.Accepted &&
                original.Operation == invocation.Id && original.Use is null);
    }
}
