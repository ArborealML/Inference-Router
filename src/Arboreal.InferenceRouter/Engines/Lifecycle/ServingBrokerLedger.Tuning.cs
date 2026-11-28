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
        if (!ManagedOperationDeadline.MatchesTuningPolicy(acquire.ManagedOperationTimeoutMs, ManagedOperationTimeoutMs) ||
            acquire.Expires <= now || TuningBrokerProtocol.IssuedAt(acquire.Id) > now + TuningBrokerProtocol.ClockSkew ||
            record.IssuerEpoch != issuerEpoch || record.ManagerOperations is not { } operations ||
            operations.Authority != acquire.Authority || !AllowsManagerControl(operations, acquire.OriginWriter, now) ||
            !MatchesOpen(record, acquire.Route) ||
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

    internal TuningBrokerReply DrainTuning(TuningAcquire acquire, ManagerWriterIncarnation? writer = null,
        DateTimeOffset? time = null)
    {
        if (!acquire.IsValid()) return new(TuningBrokerOutcome.Refused);
        using var mutation = _mutate.EnterScope();
        var current = ReadCurrent();
        if (!AllowsTuningControl(current?.Record, acquire, writer, time ?? DateTimeOffset.UtcNow)) return new(TuningBrokerOutcome.Unknown);
        var previous = ReadTuning(acquire, current?.Record);
        if (previous.Outcome is not (TuningBrokerOutcome.Pending or TuningBrokerOutcome.Held) ||
            current?.Record.Tuning is not { Current: { } lease } tuning) return previous;

        var originals = lease.Originals.Select(static original => original.Phase == TuningOriginalPhase.Claimed
            ? original with { Phase = TuningOriginalPhase.NoUse } : original).ToImmutableArray();
        return WriteTuning(current, tuning with
        {
            Current = lease with { Phase = TuningLeasePhase.Draining, Originals = originals, LastIdleChallenge = null, LastIdleWriter = null },
        }) ? new(TuningBrokerOutcome.Draining) : new(TuningBrokerOutcome.Unknown);
    }

    internal TuningBrokerReply FenceAbsentTuning(TuningAcquire acquire, DateTimeOffset now, ManagerWriterIncarnation? writer = null)
    {
        if (!acquire.IsValid()) return new(TuningBrokerOutcome.Refused);
        using var mutation = _mutate.EnterScope();
        var current = ReadCurrent();
        var previous = ReadTuning(acquire, current?.Record);
        if (!AllowsTuningControl(current?.Record, acquire, writer, now)) return new(TuningBrokerOutcome.Unknown);
        if (current is null || previous.Outcome != TuningBrokerOutcome.Refused) return previous;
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

    internal TuningBrokerReply ReleaseTuning(TuningAcquire acquire, Guid observedIdle, ManagerWriterIncarnation? writer = null,
        DateTimeOffset? time = null)
    {
        if (!acquire.IsValid()) return new(TuningBrokerOutcome.Refused);
        using var mutation = _mutate.EnterScope();
        var current = ReadCurrent();
        if (!AllowsTuningControl(current?.Record, acquire, writer, time ?? DateTimeOffset.UtcNow)) return new(TuningBrokerOutcome.Unknown);
        var previous = ReadTuning(acquire, current?.Record);
        if (previous.Outcome != TuningBrokerOutcome.Draining || current?.Record.Tuning is not { Current: { } lease } tuning)
            return previous;
        if (observedIdle == Guid.Empty || lease.LastIdleChallenge != observedIdle || lease.LastIdleWriter != writer || HasOutstandingUses(current.Record) ||
            lease.Originals.Any(static original => original.Phase is TuningOriginalPhase.Claimed or TuningOriginalPhase.Accepted) ||
            current.Record.ManagerOperations is not { } window || window.Records.Any(static operation => !operation.IsSettled))
            return previous;

        return WriteTuning(current, tuning with { Current = null, Released = tuning.Released.Add(acquire) })
            ? new(TuningBrokerOutcome.Released) : new(TuningBrokerOutcome.Unknown);
    }

    internal ServingBrokerUse? ReserveTuningExchange(TuningAcquire acquire, TuningExchange exchange, DateTimeOffset now,
        ManagerWriterIncarnation? writer = null)
    {
        using var mutation = _mutate.EnterScope();
        if (!acquire.IsValid() || !exchange.IsValid() || exchange.Lease != acquire.Id ||
            ReadCurrent() is not { Record: { Tuning: { Current: { } lease } tuning } record } current ||
            lease.Acquire != acquire || record.IssuerEpoch != issuerEpoch || !record.Open || record.Close is not null ||
            !AllowsTuningControl(record, acquire, writer, now) || !exchange.DrainProbe && writer != acquire.OriginWriter ||
            HasOutstandingUses(record) || !MayBeginExchange(lease, exchange.DrainProbe, now) ||
            !exchange.DrainProbe && (exchange.Challenge.Version == TuningBrokerProtocol.DrainChallengeVersion ||
                lease.Challenges.Length >= TuningBrokerProtocol.ChallengeLimit || lease.Challenges.Contains(exchange.Challenge)))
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

        var next = lease with { LastIdleChallenge = null, LastIdleWriter = null };
        var challenge = exchange.Challenge;
        if (exchange.DrainProbe)
        {
            var sequence = lease.DrainProbeSequence;
            do
            {
                if (sequence == TuningBrokerProtocol.DrainProbeSequenceLimit) return null;
                challenge = TuningBrokerProtocol.DrainChallenge(acquire.Id, ++sequence);
            } while (lease.Challenges.Contains(challenge));
            next = next with { DrainProbeSequence = sequence };
        }
        else
        {
            next = next with { Challenges = lease.Challenges.Add(challenge) };
        }
        if (exchange.Kind == TuningExchangeKind.Count)
        {
            if (lease.Phase != TuningLeasePhase.Held || acquire.Expires <= now || lease.CountCalls >= TuningBrokerProtocol.CountLimit ||
                lease.CountBytes + exchange.BodyLength > TuningBrokerProtocol.CountByteLimit ||
                lease.Originals.Any(static original => original.Phase is TuningOriginalPhase.Claimed or TuningOriginalPhase.Accepted))
                return null;
            next = next with { CountCalls = lease.CountCalls + 1, CountBytes = lease.CountBytes + exchange.BodyLength };
        }

        var kind = exchange.Kind == TuningExchangeKind.Count ? ServingBrokerUseKind.TuningCount : ServingBrokerUseKind.TuningObserve;
        var exact = new TuningSocketBinding(acquire.Id, challenge, exchange.Original, exchange.BodySha256,
            exchange.BodyLength, originalUse, exchange.DrainProbe, Writer: writer);
        var use = new ServingBrokerUse(Guid.NewGuid(), acquire.Route, kind, challenge, null,
            ServingBrokerUsePhase.Reserved, Tuning: exact);
        return Write(current, record with { Uses = record.Uses.Add(use), Tuning = tuning with { Current = next } }) ? use : null;
    }

    internal bool CancelTuningIssueBeforeConnect(ServingBrokerUse original)
    {
        using var mutation = _mutate.EnterScope();
        if (original is not { Phase: ServingBrokerUsePhase.Reserved, Tuning: not null, Accepted: null } ||
            ReadCurrent() is not { } current || current.Record.IssuerEpoch != issuerEpoch) return false;
        var persisted = current.Record.Uses.FirstOrDefault(use => use.Id == original.Id);
        return persisted is not null && (persisted == original || persisted == original with { Phase = ServingBrokerUsePhase.Issued }) &&
            ReplaceUse(current, persisted, persisted with { Phase = ServingBrokerUsePhase.Retired });
    }

    internal bool MayConnectTuningExchange(ServingBrokerUse issued, DateTimeOffset now)
    {
        using var mutation = _mutate.EnterScope();
        return ReadCurrent()?.Record is { } record && CurrentTuningExchange(record, issued, now);
    }

    private bool CurrentTuningExchange(ServingBrokerRecord record, ServingBrokerUse use, DateTimeOffset now) =>
        use is { Phase: ServingBrokerUsePhase.Issued, Tuning: { } exact } &&
        record is { Tuning.Current: { } lease, Open: true, Close: null } &&
        lease.Acquire.Id == exact.Lease && record.Uses.Contains(use) &&
        AllowsTuningControl(record, lease.Acquire, exact.Writer, now) && MayBeginExchange(lease, exact.DrainProbe, now);

    internal ServingBrokerUse? ReadTuningBinding(ServingBrokerUse issued, ServingHostAcceptedSocket accepted)
    {
        using var mutation = _mutate.EnterScope();
        var bound = issued with { Accepted = accepted };
        return ReadCurrent()?.Record is { } record && record.Uses.Contains(bound) ? bound : null;
    }

    internal bool MayWriteTuningExchange(ServingBrokerUse bound, DateTimeOffset now)
    {
        using var mutation = _mutate.EnterScope();
        return bound.Accepted is not null && ReadCurrent()?.Record is { } record && CurrentTuningExchange(record, bound, now);
    }

    private static bool MayBeginExchange(TuningLease lease, bool drainProbe, DateTimeOffset now) =>
        drainProbe ? lease.Phase == TuningLeasePhase.Draining :
        lease.Phase is TuningLeasePhase.Pending or TuningLeasePhase.Held && lease.Acquire.Expires > now;

    internal bool RetireUnboundTuningNoRequest(ServingBrokerUse issued, ServingHostTerminalProof terminal)
    {
        if (terminal.Kind != ServingHostTerminalKind.NoRequestWritten ||
            issued is not { Phase: ServingBrokerUsePhase.Issued, Accepted: null, Tuning: { } tuning } ||
            terminal.Socket is not { } socket || !terminal.Binds(socket) ||
            socket.Request.UseId != issued.Id || socket.Request.Tuning != tuning || socket.Request.Kind != issued.Kind) return false;
        // Join exactly once even if the first binding commit lost its acknowledgment.
        // A post-connect unresolved use with no exact accepted descriptor stays live.
        var bound = ReadTuningBinding(issued, socket) ?? BindAccepted(issued, socket);
        return bound is not null && Retire(bound, terminal);
    }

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
        var validEvidence = terminal.Kind == ServingHostTerminalKind.WorkTerminal &&
            AllowsTuningControl(record, lease.Acquire, exact.Writer, now) && MayBeginExchange(lease, exact.DrainProbe, now) &&
            (expected.Kind switch
        {
            ServingBrokerUseKind.TuningObserve => idle is { } report && report.IsIdle(lease.Acquire, accepted) &&
                (lease.ExclusionSha256 is null || lease.ExclusionSha256 == report.ExclusionSha256) &&
                (exact.DrainProbe || report.ContextReserve is >= 0 and <= 64 && report.Context > report.ContextReserve &&
                    (lease.BaselineReserve is null || lease.BaselineReserve == report.ContextReserve && lease.BaselineContext == report.Context)),
            ServingBrokerUseKind.TuningCount => count is { } observed && observed.IsValid() &&
                observed.BodySha256 == exact.BodySha256 && lease.ExclusionSha256 == accepted.ExclusionDigest &&
                observed.ContextReserve == lease.BaselineReserve && observed.Context == lease.BaselineContext,
            _ => false,
        });

        if (validEvidence && expected.Kind == ServingBrokerUseKind.TuningObserve)
        {
            next = lease with
            {
                Phase = lease.Phase == TuningLeasePhase.Pending && lease.Acquire.Expires > now
                    ? TuningLeasePhase.Held : lease.Phase,
                ExclusionSha256 = idle!.ExclusionSha256,
                BaselineReserve = lease.BaselineReserve ?? (exact.DrainProbe ? null : idle.ContextReserve),
                BaselineContext = lease.BaselineContext ?? (exact.DrainProbe ? null : idle.Context),
                LastIdleChallenge = exact.Original is null ? exact.Challenge : null,
                LastIdleWriter = exact.Original is null ? exact.Writer : null,
            };
        }
        else if (validEvidence && count is { } receipt && lease.Phase == TuningLeasePhase.Held && lease.Acquire.Expires > now)
        {
            var prior = lease.Counts.FirstOrDefault(row => row.BodySha256 == receipt.BodySha256);
            validEvidence = prior is null || prior == receipt;
            if (prior is null) next = lease with { Counts = lease.Counts.Add(receipt) };
            else if (!validEvidence) next = lease with { Phase = TuningLeasePhase.Draining, LastIdleChallenge = null, LastIdleWriter = null };
        }
        else
        {
            validEvidence = false;
        }

        var updated = record with { Uses = record.Uses.RemoveAt(index), Tuning = tuning with { Current = next } };
        return Write(current, updated) && validEvidence;
    }

    internal TuningOriginal? ClaimTuningOriginal(TuningAcquire acquire, Guid request, string bodySha256, int outputAllowance,
        DateTimeOffset now, ManagerWriterIncarnation? writer = null)
    {
        if (!acquire.IsValid() || request == Guid.Empty || outputAllowance <= 0 ||
            !OperationHeadProtocol.IsCanonicalDigest(bodySha256)) return null;
        using var mutation = _mutate.EnterScope();
        if (ReadCurrent() is not { Record: { Tuning: { Current: { } lease } tuning } record } current ||
            record.IssuerEpoch != issuerEpoch || lease.Acquire != acquire || lease.Phase != TuningLeasePhase.Held ||
            writer != acquire.OriginWriter || !AllowsTuningControl(record, acquire, writer, now) ||
            acquire.Expires <= now || HasOutstandingUses(record) || lease.Originals.Length >= TuningBrokerProtocol.OriginalLimit ||
            lease.Originals.Any(original => original.Request == request ||
                original.Phase is TuningOriginalPhase.Claimed or TuningOriginalPhase.Accepted) ||
            lease.Counts.FirstOrDefault(count => count.BodySha256 == bodySha256) is not { } receipt ||
            receipt.OutputAllowance != outputAllowance ||
            receipt.PromptTokens + (long)outputAllowance + receipt.ContextReserve > receipt.Context)
            return null;
        var original = new TuningOriginal(request, receipt, TuningOriginalPhase.Claimed);
        return WriteTuning(current, tuning with { Current = lease with { Originals = lease.Originals.Add(original),
            LastIdleChallenge = null, LastIdleWriter = null } }) ? original : null;
    }

    internal TuningOriginal? ReadTuningOriginal(TuningAcquire acquire, Guid request) =>
        acquire.IsValid() && ReadCurrent()?.Record is { Tuning.Current: { } lease } record &&
        record.IssuerEpoch == issuerEpoch && lease.Acquire == acquire
            ? lease.Originals.FirstOrDefault(original => original.Request == request) : null;

    private bool AllowsTuningControl(ServingBrokerRecord? record, TuningAcquire acquire, ManagerWriterIncarnation? writer,
        DateTimeOffset now) => record?.IssuerEpoch == issuerEpoch && record.ManagerOperations is { } window &&
        window.Authority == acquire.Authority && AllowsManagerControl(window, writer, now);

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
            lease.Acquire.Id == binding.Lease && lease.Acquire.Expires is { } expires && expires > now &&
            (offer.HostDeadline is null || offer.Deadline <= expires) &&
            lease.Acquire.ManagedOperationTimeoutMs == offer.HostDeadline?.TimeoutMs &&
            lease.Acquire.Route == offer.Route && lease.Acquire.Target == offer.Recipe &&
            lease.Acquire.CredentialEpoch == offer.CredentialEpoch && lease.Acquire.Authority == offer.Authority &&
            lease.Acquire.OriginWriter == offer.Authorization?.Writer &&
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
            record.ManagerOperations is { } window && window.Records.Any(row => row.Offer.Operation == invocation.Id &&
                row.Offer.Tuning == binding && row.Offer.Authorization?.Writer == lease.Acquire.OriginWriter &&
                AllowsManagerEffect(window, row.Offer, DateTimeOffset.UtcNow) && row.Offer.Route == invocation.Route &&
                !row.IsSettled && !row.CancelRequested && row.Effect == ManagerEffect.Possible) &&
            lease.Originals.Any(original => original.Request == binding.Request && original.Phase == TuningOriginalPhase.Accepted &&
                original.Operation == invocation.Id && original.Use is null);
    }
}
