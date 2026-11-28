namespace Arboreal.InferenceRouter.Lifecycle;

internal sealed partial class ServingBrokerLedger
{
    // The protected bootstrap supplies the writer/domain binding while holding the
    // original reservation. A reopened writer may adopt only the exact binding.
    internal bool BindManager(ManagerAuthorityBinding authority, string? signerSha256 = null,
        ManagerDelegationAuthority? delegation = null)
    {
        using var mutation = _mutate.EnterScope();
        if (!authority.Covers(scope) || ReadCurrent() is not { } current ||
            current.Record.IssuerEpoch != issuerEpoch ||
            signerSha256 is not null && !OperationHeadProtocol.IsCanonicalDigest(signerSha256) ||
            delegation is not null && (!delegation.IsValid() || signerSha256 is null)) return false;
        if (current.Record.ManagerOperations is not { } existing)
            return Write(current, current.Record with { ManagerOperations = new(authority, 0, 0, [], signerSha256, DelegationAuthority: delegation) });
        if (existing.Authority != authority) return false;
        if (existing.AdoptionSignerSha256 == signerSha256 && existing.DelegationAuthority == delegation) return true;
        if (existing.AdoptionSignerSha256 != signerSha256 && (existing.AdoptionSignerSha256 is not null ||
            existing.Records.Any(row => row.Offer.RetainProofUntilAdopted)) ||
            existing.DelegationAuthority != delegation && existing.DelegationAuthority is not null) return false;
        return Save(current, existing with { AdoptionSignerSha256 = signerSha256, DelegationAuthority = delegation });
    }

    internal bool MatchesManagerSigner(ManagerAuthorityBinding authority, string? signerSha256,
        ManagerDelegationAuthority? delegation = null) =>
        ReadCurrent()?.Record is { ManagerOperations: { } window } record && record.IssuerEpoch == issuerEpoch &&
        window.Authority == authority && window.AdoptionSignerSha256 == signerSha256 && window.DelegationAuthority == delegation;

    internal ManagerWriterGrant? ReadManagerGrant(ManagerAuthorityBinding authority) =>
        ReadCurrent()?.Record is { ManagerOperations: { } window } record && record.IssuerEpoch == issuerEpoch &&
        window.Authority == authority ? window.WriterGrant : null;

    internal bool InstallManagerGrant(ManagerWriterGrant grant, DateTimeOffset now)
    {
        using var mutation = _mutate.EnterScope();
        if (!grant.IsValid() || !grant.IsCurrent(now) || ReadCurrent() is not { } current ||
            current.Record.IssuerEpoch != issuerEpoch || current.Record.ManagerOperations is not { AdoptionSignerSha256: not null } window ||
            window.Authority != grant.Authority || window.DelegationAuthority?.CommercialDomain != grant.Incarnation.CommercialDomain) return false;
        return window.WriterGrant == grant || (window.WriterGrant is null || grant.Advances(window.WriterGrant)) &&
            Save(current, window with { WriterGrant = grant });
    }

    internal ManagerOfferReply OfferManager(ManagerOffer offer, DateTimeOffset now) =>
        ResolveOffer(offer, now, action: OfferAction.Accept);

    internal ManagerOfferReply ReconcileManager(ManagerOffer offer) =>
        ResolveOffer(offer, default, action: OfferAction.Read);

    internal ManagerOfferReply SignalManager(ManagerSignal signal, DateTimeOffset now,
        bool authenticatedProof = false, bool mayPersistAdoption = true) => signal.AdoptedProof is { } proof
        ? AdoptManagerProof(signal, proof, authenticatedProof, mayPersistAdoption, now)
        : ResolveOffer(signal.Offer, now, signal.Delivery switch
        {
            null => OfferAction.Cancel,
            ManagerDelivery.Departed => OfferAction.Departed,
            ManagerDelivery.Delivered => OfferAction.Delivered,
            _ => OfferAction.Invalid,
        }, signal.CurrentWriter);

    private ManagerOfferReply AdoptManagerProof(ManagerSignal signal, ManagerDisposition proof,
        bool authenticatedProof, bool mayPersist, DateTimeOffset now)
    {
        var offer = signal.Offer;
        if (signal.Delivery is not null || !offer.IsValid() || !offer.RetainProofUntilAdopted ||
            proof.Offer != offer || !proof.IsSettled || proof.Retirement is not (ManagerRetirement.NoUse or ManagerRetirement.Retired))
            return new(ManagerReplyKind.Refused);
        using var mutation = _mutate.EnterScope();
        if (ReadCurrent() is not { } current) return new(ManagerReplyKind.Unknown);
        if (current.Record.IssuerEpoch != issuerEpoch || current.Record.ManagerOperations is not { } window ||
            window.Authority != offer.Authority) return new(ManagerReplyKind.Fenced);
        if (mayPersist && !AllowsManagerControl(window, signal.CurrentWriter, now)) return new(ManagerReplyKind.Fenced);
        var index = IndexOf(window, offer);
        if (index < 0)
        {
            if (offer.Sequence > window.SequenceFloor) return new(ManagerReplyKind.Unknown);
            // Only an authentic positive proof for this issuer could have been retained.
            // A protected proof can leave the window only after exact adoption commits.
            return authenticatedProof && proof.Seal is { } seal && seal.IssuerEpoch == issuerEpoch &&
                seal.SignerSha256 == window.AdoptionSignerSha256
                ? new(ManagerReplyKind.AdoptionCompacted, proof with { ProofAdopted = true })
                : new(ManagerReplyKind.Fenced);
        }
        var retained = window.Records[index];
        if ((retained with { ProofAdopted = proof.ProofAdopted }) != (proof with { Seal = null })) return new(ManagerReplyKind.Conflict);
        if (!mayPersist || window.AdoptionSignerSha256 is not null && !authenticatedProof)
            return new(ManagerReplyKind.Known, retained);
        var adopted = retained with { ProofAdopted = true };
        return retained.ProofAdopted || Save(current, window with { Records = window.Records.SetItem(index, adopted) })
            ? new(ManagerReplyKind.Known, adopted) : new(ManagerReplyKind.Unknown);
    }

    internal bool TryBeginManagerEffect(ManagerOffer offer, DateTimeOffset now) =>
        ChangeManagerEffect(offer, now, state => !state.CancelRequested && state.Effect == ManagerEffect.Pending &&
            offer.Deadline > now ? state with { Effect = ManagerEffect.Possible } : null);

    internal bool MarkManagerReady(ManagerOffer offer, VerifiedInstanceRoute route, DateTimeOffset now) =>
        ChangeManagerEffect(offer, now, state => offer.Kind == ManagerOfferKind.Activate && offer.Fits(route) &&
            state.Effect == ManagerEffect.Possible && offer.Deadline > now ? state with
            {
                Effect = ManagerEffect.Ready, ReadyRoute = route, Retirement = ManagerRetirement.NoUse, SettledAt = now,
            } : null, requiresCurrentRoute: route);

    // This call requires conclusive no-issue evidence from the local operation owner.
    // A lost controller or transport result keeps the durable operation Possible.
    internal bool FinishManagerBeforeIssue(ManagerOffer offer, DateTimeOffset now) =>
        ChangeManagerEffect(offer, now, state => state.Effect is ManagerEffect.Pending or ManagerEffect.Possible
            ? FinishWithoutUse(state, now) : null);

    internal bool MarkManagerResponseEnd(ManagerOffer offer, DateTimeOffset now) =>
        ChangeManagerEffect(offer, now, state => offer.Kind == ManagerOfferKind.Dispatch && state.Effect == ManagerEffect.Possible
            ? state with { Effect = ManagerEffect.Ended } : null);

    internal bool SettleManagerUse(ManagerOffer offer, VerifiedTerminal terminal, DateTimeOffset now) =>
        terminal.Conclusive && ChangeManagerEffect(offer, now, state =>
            offer.Kind == ManagerOfferKind.Dispatch && state.Effect is ManagerEffect.Possible or ManagerEffect.Ended &&
            (state.Delivery != ManagerDelivery.Pending || terminal.Retirement == VerifiedRetirement.NoUse) &&
            state.Retirement == ManagerRetirement.Pending
                ? SettleDelivery(state with
                {
                    Retirement = terminal.Retirement == VerifiedRetirement.Confirmed ? ManagerRetirement.Retired : ManagerRetirement.NoUse,
                }, now)
                : null);

    // The exact local socket owner still performs the generation and first-write checks.
    // This read supplies the independently committed remote-operation half of that cut.
    internal bool IsCurrentManagerDispatch(ManagerOffer offer, DateTimeOffset now)
    {
        using var mutation = _mutate.EnterScope();
        return offer.Kind == ManagerOfferKind.Dispatch && offer.Deadline > now &&
            ReadCurrent()?.Record is { ManagerOperations: { } window } record && record.IssuerEpoch == issuerEpoch &&
            window.Authority == offer.Authority && AllowsManagerEffect(window, offer, now) && CurrentTuningDispatch(record, offer, now) &&
            IndexOf(window, offer) is var index && index >= 0 && window.Records[index] is
                { Effect: ManagerEffect.Possible, CancelRequested: false, Retirement: ManagerRetirement.Pending, IsSettled: false } entry &&
            entry.Offer == offer;
    }

    private static bool CurrentTuningDispatch(ServingBrokerRecord record, ManagerOffer offer, DateTimeOffset now) =>
        offer.Tuning is not { } binding ? record.Tuning?.Current is null :
        record.Tuning?.Current is { Phase: TuningLeasePhase.Held } lease && lease.Acquire.Id == binding.Lease &&
            lease.Acquire.Expires > now;

    internal (long Floor, long Highest, int Slots)? ReadManagerInventory(ManagerAuthorityBinding authority,
        VerifiedInstanceRoute? route)
    {
        if (ReadCurrent()?.Record is not { ManagerOperations: { } window } record ||
            record.IssuerEpoch != issuerEpoch || window.Authority != authority) return null;
        var slots = record.Tuning?.Current is null && MatchesOpen(record, route) ? Math.Max(0, record.Binding.TotalSlots - window.Records.Count(entry =>
            entry.Offer.Kind == ManagerOfferKind.Dispatch && entry.Offer.Route == route &&
            !entry.IsSettled)) : 0;
        return (window.SequenceFloor, window.HighestSequence, slots);
    }

    private enum OfferAction { Invalid, Accept, Read, Cancel, Delivered, Departed }

    private ManagerOfferReply ResolveOffer(ManagerOffer offer, DateTimeOffset now, OfferAction action,
        ManagerWriterIncarnation? writer = null)
    {
        using var mutation = _mutate.EnterScope();
        if (action == OfferAction.Invalid || !offer.IsValid()) return new(ManagerReplyKind.Refused);
        if (ReadCurrent() is not { } current) return new(ManagerReplyKind.Unknown);
        if (current.Record.IssuerEpoch != issuerEpoch || current.Record.ManagerOperations is not { } window ||
            window.Authority != offer.Authority)
            return new(ManagerReplyKind.Fenced);

        if (action == OfferAction.Accept && !AllowsManagerEffect(window, offer, now)) return new(ManagerReplyKind.Fenced);
        if (action is OfferAction.Cancel or OfferAction.Delivered or OfferAction.Departed &&
            !AllowsManagerControl(window, writer, now)) return new(ManagerReplyKind.Fenced);

        var index = IndexOf(window, offer);
        if (index >= 0)
        {
            var retained = window.Records[index];
            if (retained.Offer != offer) return new(ManagerReplyKind.Conflict);
            if (action is OfferAction.Read or OfferAction.Accept) return new(ManagerReplyKind.Known, retained);
            var changed = Signal(retained, action, now);
            if (changed is null) return new(ManagerReplyKind.Refused, retained);
            if (retained == changed) return new(ManagerReplyKind.Known, changed);
            var record = current.Record with { ManagerOperations = window with { Records = window.Records.SetItem(index, changed) } };
            if (changed.Retirement == ManagerRetirement.NoUse && offer.Tuning is { } cancelledTuning)
                record = ChangeTuningOriginal(record, cancelledTuning, original => original with { Phase = TuningOriginalPhase.NoUse });
            return Write(current, record) ? new(ManagerReplyKind.Known, changed) : new(ManagerReplyKind.Unknown);
        }

        // The floor fences *absent* operations. Retained unresolved operations
        // below it must still be readable and able to finish after a restart.
        if (offer.Sequence <= window.SequenceFloor) return new(ManagerReplyKind.Fenced);

        if (action is OfferAction.Read or OfferAction.Delivered or OfferAction.Departed)
            return new(ManagerReplyKind.Unknown);

        window = Compact(window, now);
        if (offer.Sequence <= window.SequenceFloor)
            return Save(current, window) ? new(ManagerReplyKind.Fenced) : new(ManagerReplyKind.Unknown);
        if (window.Records.Length >= RemoteManagerProtocol.RecordLimit)
            return new(ManagerReplyKind.Refused);

        var cancelling = action == OfferAction.Cancel;
        if (!cancelling && (!ManagedOperationDeadline.AllowsNew(offer, now, ManagedOperationTimeoutMs) ||
            offer.Tuning is not null &&
                (!ManagedOperationDeadline.MatchesTuningPolicy(offer.HostDeadline?.TimeoutMs, ManagedOperationTimeoutMs) ||
                current.Record.Tuning?.Current?.Acquire.Expires is not { } leaseCutoff || offer.Deadline > leaseCutoff) ||
            !HasManagerCapacity(current.Record, window, offer, now, includePending: true)))
            return new(ManagerReplyKind.Refused);

        var accepted = cancelling
            ? new ManagerDisposition(offer, ManagerEffect.NoEffect, ManagerDelivery.Departed, ManagerRetirement.NoUse, true, null, now)
            : new ManagerDisposition(offer, ManagerEffect.Pending, ManagerDelivery.Pending, ManagerRetirement.Pending, false, null, null);
        var next = window with { HighestSequence = Math.Max(window.HighestSequence, offer.Sequence), Records = window.Records.Add(accepted) };
        var updated = current.Record with { ManagerOperations = next };
        if (!cancelling && offer.Tuning is { } tuning)
            updated = ChangeTuningOriginal(updated, tuning, original => original with
            {
                Phase = TuningOriginalPhase.Accepted, Ticket = offer.Ticket, Operation = offer.Operation,
            });
        return Write(current, updated) ? new(cancelling ? ManagerReplyKind.Known : ManagerReplyKind.Accepted, accepted)
            : new(ManagerReplyKind.Unknown);
    }

    private bool ChangeManagerEffect(ManagerOffer offer, DateTimeOffset now,
        Func<ManagerDisposition, ManagerDisposition?> change, VerifiedInstanceRoute? requiresCurrentRoute = null)
    {
        using var mutation = _mutate.EnterScope();
        if (!offer.IsValid() || ReadCurrent() is not { } current || current.Record.IssuerEpoch != issuerEpoch ||
            current.Record.ManagerOperations is not { } window || window.Authority != offer.Authority)
            return false;
        var index = IndexOf(window, offer);
        if (index < 0 || window.Records[index] is not { IsSettled: false } existing || existing.Offer != offer)
            return false;

        var next = change(existing);
        if (next is null || (requiresCurrentRoute is not null && !MatchesOpen(current.Record, requiresCurrentRoute)))
            return false;
        if (next.Effect == ManagerEffect.Possible && existing.Effect == ManagerEffect.Pending &&
            (!AllowsManagerEffect(window, offer, now) || !CanBegin(current.Record, window, offer, now)))
            return false;

        var updated = current.Record with { ManagerOperations = window with { Records = window.Records.SetItem(index, next) } };
        if (offer.Tuning is { } tuning && next.Retirement != ManagerRetirement.Pending)
            updated = ChangeTuningOriginal(updated, tuning, original => original with
            {
                Phase = next.Retirement == ManagerRetirement.Retired ? TuningOriginalPhase.Retired : TuningOriginalPhase.NoUse,
            });
        return Write(current, updated);
    }

    private static bool AllowsManagerEffect(ManagerOperationWindow window, ManagerOffer offer, DateTimeOffset now) =>
        AllowsManagerControl(window, offer.Authorization?.Writer, now);

    private static bool AllowsManagerControl(ManagerOperationWindow window, ManagerWriterIncarnation? writer, DateTimeOffset now) =>
        window.DelegationAuthority is null ? writer is null :
            window.WriterGrant is { } grant && grant.IsCurrent(now) && writer == grant.Incarnation;

    private static bool CanBegin(ServingBrokerRecord broker, ManagerOperationWindow window, ManagerOffer offer, DateTimeOffset now)
    {
        if (offer.Deadline <= now) return false;
        return HasManagerCapacity(broker, window, offer, now, includePending: false);
    }

    private static bool HasManagerCapacity(ServingBrokerRecord broker, ManagerOperationWindow window, ManagerOffer offer,
        DateTimeOffset now, bool includePending)
    {
        if (!AdmitsTuningOffer(broker, offer, now)) return false;
        if (offer.Kind == ManagerOfferKind.Activate)
            return !window.Records.Any(entry => entry.Offer.Kind == ManagerOfferKind.Activate && !entry.IsSettled &&
                (entry.Effect == ManagerEffect.Possible || includePending && entry.Effect == ManagerEffect.Pending));

        return MatchesOpen(broker, offer.Route) && window.Records.Count(entry =>
            entry.Offer.Kind == ManagerOfferKind.Dispatch && !entry.IsSettled &&
            (entry.Effect is ManagerEffect.Possible or ManagerEffect.Ended || includePending && entry.Effect == ManagerEffect.Pending))
            < broker.Binding.TotalSlots;
    }

    private static bool HasUnretiredManagerUses(ServingBrokerRecord broker, VerifiedInstanceRoute route) =>
        broker.ManagerOperations is { } window && window.Records.Any(entry =>
            entry.Offer.Kind == ManagerOfferKind.Dispatch && entry.Offer.Route == route &&
            !entry.IsSettled && entry.Effect is ManagerEffect.Possible or ManagerEffect.Ended);

    // The socket retirement and the matching operation observation share an anchor
    // advance. A manager crash between these two facts cannot strand a proved use.
    private static ServingBrokerRecord SettleManagerSocket(ServingBrokerRecord record, ServingBrokerUse use)
    {
        if (record.ManagerOperations is not { } window || use.Invocation is not { } invocation ||
            use.Kind != ServingBrokerUseKind.Application) return record;
        for (var index = 0; index < window.Records.Length; index++)
        {
            var disposition = window.Records[index];
            if (disposition.Offer.Operation != invocation.Id || disposition.Offer.Route != invocation.Route ||
                disposition.Offer.Kind != ManagerOfferKind.Dispatch || disposition.Retirement != ManagerRetirement.Pending ||
                disposition.Effect is not (ManagerEffect.Possible or ManagerEffect.Ended)) continue;
            var state = SettleDelivery(disposition with
            {
                Retirement = use.Terminal is not null ? ManagerRetirement.Retired : ManagerRetirement.NoUse,
            }, DateTimeOffset.UtcNow);
            var changed = record with { ManagerOperations = window with { Records = window.Records.SetItem(index, state) } };
            return invocation.Tuning is { } tuning ? ChangeTuningOriginal(changed, tuning, original => original with
            {
                Phase = use.Terminal is not null ? TuningOriginalPhase.Retired : TuningOriginalPhase.NoUse,
            }) : changed;
        }
        return record;
    }

    private bool Save(ServingBrokerSnapshot current, ManagerOperationWindow changed) =>
        Write(current, current.Record with { ManagerOperations = changed });

    private static bool MatchesOpen(ServingBrokerRecord record, VerifiedInstanceRoute? route) =>
        route is not null && record.Open && record.Close is null && record.Binding.Route == route;

    private static int IndexOf(ManagerOperationWindow window, ManagerOffer offer)
    {
        for (var i = 0; i < window.Records.Length; i++)
            if (window.Records[i].Offer.Operation == offer.Operation || window.Records[i].Offer.Sequence == offer.Sequence)
                return i;
        return -1;
    }

    private static ManagerOperationWindow Compact(ManagerOperationWindow window, DateTimeOffset now)
    {
        var floor = window.SequenceFloor;
        var retained = window.Records.ToBuilder();
        for (var index = retained.Count - 1; index >= 0; index--)
        {
            var record = retained[index];
            if (record.SettledAt is not { } settled || !CanEvictReceipt(record) || now - settled < RemoteManagerProtocol.Retention) continue;
            floor = Math.Max(floor, record.Offer.Sequence);
            retained.RemoveAt(index);
        }

        // A live domain with a steady stream of completed operations must be able
        // to admit work even when the retention horizon has not elapsed. Keep the
        // newest receipts as space allows, and retain every unresolved operation.
        if (retained.Count >= RemoteManagerProtocol.RecordLimit &&
            retained.Where(CanEvictReceipt).MinBy(record => record.Offer.Sequence) is { } oldest)
        {
            floor = Math.Max(floor, oldest.Offer.Sequence);
            retained.Remove(oldest);
        }

        return retained.Count == window.Records.Length ? window : window with { SequenceFloor = floor, Records = retained.ToImmutable() };
    }

    private static bool CanEvictReceipt(ManagerDisposition record) => record.IsSettled &&
        (!record.Offer.RetainProofUntilAdopted || record.ProofAdopted);

    private static ManagerDisposition? Signal(ManagerDisposition state, OfferAction action, DateTimeOffset now)
    {
        if (action == OfferAction.Delivered && (state.Offer.Kind != ManagerOfferKind.Dispatch ||
            state.Effect is not (ManagerEffect.Ended or ManagerEffect.NoEffect)))
            return null;
        if (state.IsSettled) return state;
        if (action is OfferAction.Cancel or OfferAction.Departed && state.Effect == ManagerEffect.Pending)
            return state with { Effect = ManagerEffect.NoEffect, Delivery = ManagerDelivery.Departed,
                Retirement = ManagerRetirement.NoUse, CancelRequested = true, SettledAt = now };
        var delivery = action == OfferAction.Delivered ? ManagerDelivery.Delivered : ManagerDelivery.Departed;
        if (state.Delivery != ManagerDelivery.Pending)
            return state.Delivery == delivery ? state : null;
        return SettleDelivery(state with { Delivery = delivery, CancelRequested = action != OfferAction.Delivered }, now);
    }

    private static ManagerDisposition FinishWithoutUse(ManagerDisposition state, DateTimeOffset now)
    {
        var noUse = state with { Effect = ManagerEffect.NoEffect, Retirement = ManagerRetirement.NoUse };
        return state.Offer.Kind == ManagerOfferKind.Activate ? noUse with { SettledAt = now } : SettleDelivery(noUse, now);
    }

    private static ManagerDisposition SettleDelivery(ManagerDisposition state, DateTimeOffset now) =>
        state.Delivery != ManagerDelivery.Pending && state.Retirement != ManagerRetirement.Pending
            ? state with { SettledAt = now } : state;
}
