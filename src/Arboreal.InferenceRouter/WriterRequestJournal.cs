using System.Buffers;
using System.Collections.Immutable;
using System.Collections.Frozen;
using System.Globalization;
using System.Text.Json.Serialization;
using Arboreal.InferenceRouter.Lifecycle;

namespace Arboreal.InferenceRouter;

internal sealed record WriterManagerWatermark(ManagerAuthorityBinding Authority, long Sequence);

internal sealed record WriterManagerUse(ManagerOffer Offer, ManagerDisposition? Proof = null, bool Acknowledged = false,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? FrameSha256 = null)
{
    internal bool IsValid(string ticket, Guid writer, ManagerOfferKind kind) => Offer is { } offer && offer.IsValid() &&
        offer.Ticket == ticket && offer.Authority.Writer == writer && offer.Kind == kind && offer.RetainProofUntilAdopted &&
        (offer.Authorization is null ? FrameSha256 is null : OperationHeadProtocol.IsCanonicalDigest(FrameSha256)) &&
        (Proof is null ? !Acknowledged : IsRetirementProof(offer, Proof));

    internal static bool IsRetirementProof(ManagerOffer offer, ManagerDisposition proof) =>
        proof.Offer == offer && proof.SettledAt is { Offset.Ticks: 0 } &&
        (offer.Kind == ManagerOfferKind.Activate
            ? proof is { Retirement: ManagerRetirement.NoUse, Effect: ManagerEffect.NoEffect or ManagerEffect.Failed, ReadyRoute: null } ||
              proof is { Retirement: ManagerRetirement.NoUse, Effect: ManagerEffect.Ready, ReadyRoute: { } route } && offer.Fits(route)
            : proof is { ReadyRoute: null, Delivery: ManagerDelivery.Delivered or ManagerDelivery.Departed } &&
              (proof is { Retirement: ManagerRetirement.NoUse, Effect: ManagerEffect.NoEffect or ManagerEffect.Possible or ManagerEffect.Ended } ||
               proof is { Retirement: ManagerRetirement.Retired, Effect: ManagerEffect.Possible or ManagerEffect.Ended }));
}

internal sealed record WriterDirectUse(string Engine, Uri Endpoint, int BodyLength, string BodyDigest, bool Ended = false)
{
    internal bool IsValid() => OwnedPrivatePolicy.IsIdentifier(Engine) &&
        Endpoint is { } endpoint && OwnedPrivatePolicy.IsPrivateLiteral(endpoint) && endpoint.AbsoluteUri.Length <= 512 &&
        BodyLength > 0 && OperationHeadProtocol.IsCanonicalDigest(BodyDigest);
}

internal enum WriterCommercialDisposition { Pending, NoUse, AccountOwns, AccountRetired }

internal sealed record WriterCommercialUse(Guid Domain, Guid Session, Guid Attempt, string Ticket, string Account, string Provider,
    string ProjectionSha256, long CredentialEpoch, long MaximumMicroUsd, string BindingStamp,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] WriterCommercialDisposition Disposition = WriterCommercialDisposition.Pending,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? ModelVariant = null)
{
    internal bool IsValid(Guid domain, string ticket) => Domain != Guid.Empty && Domain == domain && Session != Guid.Empty &&
        Attempt != Guid.Empty && Ticket == ticket && OwnedPrivatePolicy.IsIdentifier(Account) && OwnedPrivatePolicy.IsIdentifier(Provider) &&
        CommercialSpendStore.HexDigest(ProjectionSha256) && CommercialSpendStore.HexDigest(BindingStamp) && CredentialEpoch > 0 &&
        MaximumMicroUsd >= 0 && (ModelVariant is null || DirectChatProvider.IsModel(ModelVariant)) &&
        Disposition is WriterCommercialDisposition.Pending or WriterCommercialDisposition.AccountOwns or WriterCommercialDisposition.AccountRetired;
}

internal sealed record WriterTicketTerminal(TicketState State, string? Code, long Event, DateTimeOffset At)
{
    internal bool IsValid(long accepted, long head) => State is TicketState.Completed or TicketState.Cancelled or TicketState.Failed &&
        (State == TicketState.Completed ? Code is null : OwnedPrivatePolicy.IsIdentifier(Code)) &&
        Event > accepted && Event <= head && At.Offset == TimeSpan.Zero;
}

internal sealed record WriterTicketRecord(string Id, PolicyGroupKey Group, string Thread, string Model, DateTimeOffset Created, DateTimeOffset Deadline,
    long AcceptedEvent, long? SelectedEvent = null, DateTimeOffset? SelectedAt = null, string? Engine = null, WriterTicketTerminal? Terminal = null,
    WriterManagerUse? Activation = null, WriterManagerUse? Dispatch = null, WriterDirectUse? Direct = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] WriterCommercialUse? Commercial = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? SelectedCommercial = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? ModelVariant = null)
{
    private static readonly SearchValues<char> CanonicalHex = SearchValues.Create("0123456789abcdef");

    internal bool CanForget => Terminal is not null &&
        (Activation?.Acknowledged ?? true) && (Dispatch?.Acknowledged ?? true) && (Direct?.Ended ?? true) &&
        Commercial?.Disposition != WriterCommercialDisposition.Pending;

    internal bool? BoundDestinationIsCommercial(bool privateOnly)
    {
        if (SelectedEvent is null || Engine is not { } engine) return null;
        if (SelectedCommercial is { } selected) return selected;
        if (Commercial?.Provider == engine) return true;
        if (privateOnly || Direct?.Engine == engine || Dispatch?.Offer.Recipe.Engine == engine || Activation?.Offer.Recipe.Engine == engine)
            return false;
        return null;
    }

    internal bool IsValid(WriterJournalSnapshot state)
    {
        return Id is { Length: >= 14 and <= 27 } && Id[0] == 't' && Id[^5] == '-' &&
            long.TryParse(Id.AsSpan(1, Id.Length - 6), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var sequence) &&
            sequence > 0 && sequence <= state.TicketCeiling && Id.AsSpan(1, Id.Length - 6).IndexOfAnyExcept(CanonicalHex) < 0 &&
            Id.AsSpan(^4).IndexOfAnyExcept(CanonicalHex) < 0 &&
            OwnedPrivatePolicy.IsIdentifier(Group.Owner) && Guid.TryParseExact(Group.Group, "N", out _) &&
            Thread is { Length: > 0 and <= WireText.IdentifierChars } && Model is { Length: > 0 and <= WireText.IdentifierChars } &&
            Created.Offset == TimeSpan.Zero && Deadline.Offset == TimeSpan.Zero && AcceptedEvent > 0 && AcceptedEvent <= state.EventHead &&
            (SelectedEvent is { } selected
                ? selected > AcceptedEvent && selected <= state.EventHead && SelectedAt is { Offset.Ticks: 0 } && OwnedPrivatePolicy.IsIdentifier(Engine)
                : Engine is null && SelectedAt is null && Dispatch is null && Direct is null && SelectedCommercial is null &&
                  ModelVariant is null) &&
            (ModelVariant is null || ModelVariant is { Length: > 0 and <= WireText.IdentifierChars } &&
                (Dispatch is null || Dispatch.Offer.Recipe.Model == ModelVariant)) &&
            (SelectedCommercial != true || state.CommercialDomain != Guid.Empty && Activation is null && Dispatch is null && Direct is null) &&
            (SelectedCommercial != false || Commercial is null) &&
            (Terminal is null || Terminal.IsValid(SelectedEvent ?? AcceptedEvent, state.EventHead)) &&
            (Activation is null || IsValidUse(Activation, ManagerOfferKind.Activate, state)) &&
            (Dispatch is null || IsValidUse(Dispatch, ManagerOfferKind.Dispatch, state)) &&
            (Direct is null || Direct.Engine == Engine && Direct.IsValid() && Activation is null && Dispatch is null) &&
            (Commercial is null || Commercial.IsValid(state.CommercialDomain, Id) && Activation is null && Dispatch is null && Direct is null &&
                (Engine is null || Engine == Commercial.Provider && Commercial.ModelVariant == ModelVariant));
    }

    private bool IsValidUse(WriterManagerUse use, ManagerOfferKind kind, WriterJournalSnapshot state) =>
        use.IsValid(Id, state.Writer, kind) && use.Offer.Deadline <= Deadline &&
        (kind == ManagerOfferKind.Activate || use.Offer.Recipe.Engine == Engine) &&
        state.Managers.Any(item => item.Authority == use.Offer.Authority && item.Sequence >= use.Offer.Sequence);
}

internal sealed record WriterJournalSnapshot(Guid Writer, long Revision, string? Predecessor, long Epoch, Guid Ingress,
    long TicketCeiling, long EventHead, ImmutableArray<WriterManagerWatermark> Managers, ImmutableArray<WriterTicketRecord> Tickets,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] Guid CommercialDomain = default,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] WriterTuningReservation? Tuning = null)
{
    internal static WriterJournalSnapshot Genesis(Guid writer) => new(writer, 0, null, 0, Guid.Empty, 0, 0, [], []);

    internal bool IsValid(Guid writer, long revision) => Writer == writer && Revision == revision &&
        !Managers.IsDefault && !Tickets.IsDefault && Writer != Guid.Empty &&
        (revision == 0
            ? Predecessor is null && Epoch == 0 && Ingress == Guid.Empty && TicketCeiling == 0 && EventHead == 0 &&
              Managers.IsEmpty && Tickets.IsEmpty && CommercialDomain == Guid.Empty && Tuning is null
            : OperationHeadProtocol.IsCanonicalDigest(Predecessor) && Epoch > 0 && Ingress != Guid.Empty && Ingress != Writer &&
              TicketCeiling > 0 && EventHead >= 0 && (Tuning is null || Tuning.IsValid(writer, Epoch, CommercialDomain)) && Managers.Length <= 16 && Tickets.Length <= WriterRequestJournal.RecordLimit &&
              Managers.All(row => row is { Sequence: > 0 and < long.MaxValue, Authority: { } authority } &&
                  authority.IsValid() && authority.Writer == writer) &&
              Managers.Select(row => row.Authority).Distinct().Count() == Managers.Length &&
              Tickets.All(ticket => ticket is not null && ticket.IsValid(this)) &&
              Tickets.Select(ticket => ticket.Id).Distinct(StringComparer.Ordinal).Count() == Tickets.Length);
}

internal sealed record WriterTuningReservation(TuningAcquire Acquire, long Epoch, bool Draining = false, bool Released = false)
{
    internal bool IsValid(Guid writer, long current, Guid commercialDomain) => Epoch > 0 && Epoch <= current &&
        Acquire is { } acquire && acquire.IsValid() && acquire.Authority.Writer == writer &&
        (commercialDomain == Guid.Empty ? acquire.OriginWriter is null : acquire.OriginWriter is { } origin &&
            origin.CommercialDomain == commercialDomain && origin.RecoveryEpoch == Epoch);
}

[JsonSourceGenerationOptions(IgnoreReadOnlyProperties = true, UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
    AllowDuplicateProperties = false, RespectNullableAnnotations = true, RespectRequiredConstructorParameters = true)]
[JsonSerializable(typeof(WriterJournalSnapshot))]
internal sealed partial class WriterJournalJson : JsonSerializerContext;

// This is the protected writer's metadata journal. It has no request bodies or runnable
// queue entries. Every state change advances a separately authenticated durable head.
internal sealed class WriterRequestJournal
{
    internal const string RecordsName = "writer-requests.records";
    internal const string FenceName = "writer-requests.lock";
    internal const int RecordLimit = 64;
    private const long TicketsPerEpoch = 1L << 32;

    private readonly Lock _gate = new();
    private readonly AnchoredSnapshotFile<WriterJournalSnapshot> _store;
    private readonly FrozenSet<string> _recovered;
    private AnchoredSnapshot<WriterJournalSnapshot> _current;
    private int _unavailable;

    private WriterRequestJournal(AnchoredSnapshotFile<WriterJournalSnapshot> store, AnchoredSnapshot<WriterJournalSnapshot> current,
        int maxSubscribers)
    {
        _store = store;
        _current = current;
        _recovered = current.Record.Tickets.Select(static row => row.Id).ToFrozenSet(StringComparer.Ordinal);
        TicketFloor = current.Record.TicketCeiling;
        Events = new(current.Record.EventHead, maxSubscribers, ReadEvents);
    }

    internal long TicketFloor { get; }
    internal EventRing Events { get; }
    internal bool Available => Volatile.Read(ref _unavailable) == 0;
    internal WriterJournalSnapshot Read() => Volatile.Read(ref _current).Record;
    internal bool Recovered(string ticket) => _recovered.Contains(ticket);

    internal static WriterRequestJournal Open(HostReservationScope scope, Guid writer, IServingBrokerAnchor anchor,
        long epoch, Guid ingress, TimeProvider clock, int maxSubscribers, Func<WriterJournalSnapshot, bool>? verify = null,
        Guid commercialDomain = default, Func<WriterCommercialUse, WriterCommercialDisposition>? commercialRecovery = null)
    {
        var root = scope.AuthorityDirectory;
        var store = new AnchoredSnapshotFile<WriterJournalSnapshot>(scope, Path.Combine(root, RecordsName), anchor,
            () => new FileStream(Path.Combine(root, FenceName), FileMode.Open, FileAccess.ReadWrite, FileShare.None),
            WriterJournalJson.Default.WriterJournalSnapshot, (state, revision) => state.IsValid(writer, revision),
            static state => state.Predecessor);
        if (store.Read() is not { } initial || initial.Record.Epoch == long.MaxValue || epoch != initial.Record.Epoch + 1 ||
            ingress == initial.Record.Ingress || initial.Record.TicketCeiling > long.MaxValue - TicketsPerEpoch ||
            initial.Record.CommercialDomain != Guid.Empty && initial.Record.CommercialDomain != commercialDomain ||
            (commercialDomain == Guid.Empty) != (commercialRecovery is null) ||
            verify?.Invoke(initial.Record) == false)
            throw new IOException("The independently anchored writer epoch could not be opened.");
        var journal = new WriterRequestJournal(store, initial, maxSubscribers);
        if (!journal.StartEpoch(epoch, ingress, clock.GetUtcNow(), commercialDomain, commercialRecovery))
            throw new IOException("The independently anchored writer epoch could not be advanced.");
        return journal;
    }

    private bool StartEpoch(long epoch, Guid ingress, DateTimeOffset now, Guid commercialDomain,
        Func<WriterCommercialUse, WriterCommercialDisposition>? commercialRecovery)
    {
        var state = _current.Record;
        var head = state.EventHead;
        var tickets = state.Tickets.ToBuilder();
        for (var index = 0; index < tickets.Count; index++)
        {
            var ticket = tickets[index];
            var selected = ticket.BoundDestinationIsCommercial(privateOnly: state.CommercialDomain == Guid.Empty);
            if (ticket.SelectedCommercial != selected)
                tickets[index] = ticket = ticket with { SelectedCommercial = selected };
            if (ticket.Commercial is { } commercial)
            {
                var reconciled = commercialRecovery!(commercial);
                if (reconciled == WriterCommercialDisposition.Pending) return false;
                tickets[index] = ticket = ticket with { Commercial = Resolve(commercial, reconciled) };
            }
            if (ticket.Terminal is not null) continue;
            if (head == long.MaxValue) return false;
            var possibleUse = ticket.Activation is not null || ticket.Dispatch is not null || ticket.Direct is not null || ticket.Commercial is not null;
            tickets[index] = ticket with { Terminal = possibleUse
                ? new(TicketState.Failed, "writer_outcome_indeterminate", ++head, now)
                : new(TicketState.Cancelled, "cancelled", ++head, now) };
        }
        if (!Save(state with { Epoch = epoch, Ingress = ingress, TicketCeiling = state.TicketCeiling + TicketsPerEpoch,
                EventHead = head, Tickets = tickets.ToImmutable(), CommercialDomain = commercialDomain,
                Tuning = state.Tuning is { Released: false } tuning ? tuning with { Draining = true } : state.Tuning })) return false;
        Events.RestoreRecordedHead(head);
        return true;
    }

    internal bool RegisterTuning(TuningAcquire acquire)
    {
        using var guard = _gate.EnterScope();
        var state = _current.Record;
        if (!Available || acquire.Authority.Writer != state.Writer ||
            state.Tuning is { Released: false } || state.Tuning?.Acquire.Id == acquire.Id) return false;
        return Save(state with { Tuning = new(acquire, state.Epoch) });
    }

    internal bool DrainTuning(TuningAcquire acquire)
    {
        using var guard = _gate.EnterScope();
        var state = _current.Record;
        return Available && state.Tuning is { } current && current.Acquire == acquire &&
            (current.Draining || Save(state with { Tuning = current with { Draining = true } }));
    }

    internal bool ClearTuning(TuningAcquire acquire)
    {
        using var guard = _gate.EnterScope();
        var state = _current.Record;
        return Available && state.Tuning is { } current && current.Acquire == acquire &&
            (current.Released || Save(state with { Tuning = current with { Draining = true, Released = true } }));
    }

    internal bool Accept(RouterTicket ticket)
    {
        using var guard = _gate.EnterScope();
        var state = _current.Record;
        if (!Available || state.EventHead == long.MaxValue || ticket.OwnedPolicy is not { } policy || ticket.WriterDeadline is not { } deadline ||
            IndexOf(state, ticket.Id) >= 0) return false;
        var records = state.Tickets;
        if (records.Length >= RecordLimit)
        {
            var oldest = records.FirstOrDefault(static row => row.CanForget);
            if (oldest is null) return false;
            records = records.Remove(oldest);
        }
        var row = new WriterTicketRecord(ticket.Id, policy.Key, WireText.Ident(ticket.ThreadId), WireText.Ident(ticket.Model),
            ticket.QueuedAt.ToUniversalTime(), deadline.ToUniversalTime(), state.EventHead + 1);
        return Save(state with { EventHead = row.AcceptedEvent, Tickets = records.Add(row) },
            Project(row, row.AcceptedEvent, row.Created, "request.enqueued", null, null));
    }

    internal bool Select(string ticket, string engine, DateTimeOffset now, bool commercial = false, string? modelVariant = null)
    {
        using var guard = _gate.EnterScope();
        var state = _current.Record;
        var index = IndexOf(state, ticket);
        if (!Available || index < 0 || state.EventHead == long.MaxValue || state.Tickets[index].Terminal is not null) return false;
        var row = state.Tickets[index];
        if (row.SelectedEvent is not null) return row.Engine == engine && row.ModelVariant == modelVariant &&
            row.BoundDestinationIsCommercial(privateOnly: state.CommercialDomain == Guid.Empty) == commercial;
        if (commercial ? row.Commercial?.Provider != engine || row.Commercial?.ModelVariant != modelVariant :
            row.Commercial is not null) return false;
        return Update(state with { EventHead = state.EventHead + 1 }, index,
            row with { SelectedEvent = state.EventHead + 1, SelectedAt = now, Engine = engine, SelectedCommercial = commercial, ModelVariant = modelVariant },
            Project(row, state.EventHead + 1, now, "request.selected", engine, null));
    }

    internal ManagerOffer? PrepareManagerUse(string ticket, ManagerAuthorityBinding authority, long sequenceFloor,
        ManagerOfferKind kind, Func<long, ManagerOffer> materialize, Func<ManagerOffer, string>? frameDigest = null)
    {
        using var guard = _gate.EnterScope();
        var state = _current.Record;
        var index = IndexOf(state, ticket);
        if (!Available || index < 0 || state.Tickets[index] is not { Terminal: null } row || row.Direct is not null || row.Commercial is not null ||
            kind == ManagerOfferKind.Dispatch && row.SelectedEvent is null || Use(row, kind) is not null) return null;

        var mark = state.Managers.FirstOrDefault(item => item.Authority == authority);
        var highest = Math.Max(sequenceFloor, mark?.Sequence ?? 0);
        if (highest < 0 || highest >= long.MaxValue - 1) return null;
        var offer = materialize(highest + 1);
        if (!offer.IsValid() || offer.Authority != authority || offer.Kind != kind || offer.Ticket != ticket || offer.Deadline > row.Deadline ||
            kind == ManagerOfferKind.Dispatch && offer.Recipe.Engine != row.Engine || !offer.RetainProofUntilAdopted) return null;
        var next = new WriterManagerWatermark(authority, offer.Sequence);
        var marks = mark is null ? state.Managers.Add(next) : state.Managers.Replace(mark, next);
        var use = new WriterManagerUse(offer, FrameSha256: frameDigest?.Invoke(offer));
        return use.IsValid(ticket, state.Writer, kind) && Update(state with { Managers = marks }, index, SetUse(row, kind, use))
            ? offer : null;
    }

    internal bool Adopt(ManagerOffer offer, ManagerDisposition proof, bool acknowledged = false)
    {
        using var guard = _gate.EnterScope();
        var state = _current.Record;
        var index = IndexOf(state, offer.Ticket);
        if (!Available || index < 0 || !WriterManagerUse.IsRetirementProof(offer, proof)) return false;
        var row = state.Tickets[index];
        if (Use(row, offer.Kind) is not { } use || use.Offer != offer ||
            (use.Proof is { } prior && prior != (proof with { ProofAdopted = prior.ProofAdopted, Seal = prior.Seal })) ||
            (acknowledged && (use.Proof is null || !proof.ProofAdopted))) return false;
        if (use.Proof is not null && (use.Acknowledged || !acknowledged && (use.Proof.Seal is not null || proof.Seal is null))) return true;
        return Update(state, index, SetUse(row, offer.Kind, use with { Proof = proof, Acknowledged = acknowledged }));
    }

    internal bool ConfirmCompactedAdoption(ManagerOffer offer, ManagerDisposition confirmation)
    {
        using var guard = _gate.EnterScope();
        var state = _current.Record;
        var index = IndexOf(state, offer.Ticket);
        if (!Available || index < 0 || !confirmation.ProofAdopted) return false;
        var row = state.Tickets[index];
        if (Use(row, offer.Kind) is not { Proof.Seal: not null } use || use.Offer != offer ||
            confirmation != (use.Proof with { ProofAdopted = true })) return false;
        return use.Acknowledged || Update(state, index, SetUse(row, offer.Kind,
            use with { Proof = confirmation, Acknowledged = true }));
    }

    internal bool PrepareDirectUse(string ticket, WriterDirectUse use) => ChangeDirectUse(ticket,
        row => row.Direct is null && row.Terminal is null && row.Engine == use.Engine && row.Activation is null && row.Dispatch is null && row.Commercial is null
            ? row with { Direct = use } : null);

    internal bool PrepareCommercialUse(WriterCommercialUse use)
    {
        using var guard = _gate.EnterScope();
        var state = _current.Record;
        var index = IndexOf(state, use.Ticket);
        return Available && index >= 0 && use.IsValid(state.CommercialDomain, use.Ticket) &&
            state.Tickets[index] is { Terminal: null, SelectedEvent: null, Activation: null, Dispatch: null, Direct: null, Commercial: null } row &&
            Update(state, index, row with { Commercial = use });
    }

    internal bool AllowsChoice(string ticket, string engine, bool commercial, string? modelVariant = null)
    {
        var state = Read();
        var index = IndexOf(state, ticket);
        if (!Available || index < 0 || state.Tickets[index] is not { Terminal: null } row) return false;
        if (row.SelectedEvent is not null && (row.Engine != engine || row.ModelVariant != modelVariant ||
            row.BoundDestinationIsCommercial(privateOnly: state.CommercialDomain == Guid.Empty) != commercial)) return false;
        return commercial ? row is { Activation: null, Dispatch: null, Direct: null } &&
            (row.Commercial is null || row.Commercial is { Disposition: WriterCommercialDisposition.Pending } use && use.Provider == engine &&
                use.ModelVariant == modelVariant)
            : row.Commercial is null;
    }

    internal bool ConfirmsCommercialUse(WriterCommercialUse use)
    {
        var state = Read();
        var index = IndexOf(state, use.Ticket);
        return Available && index >= 0 && state.Tickets[index] is { Terminal: null, SelectedEvent: not null } row && row.Commercial == use;
    }

    internal void ResolveCommercialUse(WriterCommercialUse use, WriterCommercialDisposition disposition)
    {
        if (disposition == WriterCommercialDisposition.Pending) return;
        using var guard = _gate.EnterScope();
        var state = _current.Record;
        var index = IndexOf(state, use.Ticket);
        if (!Available || index < 0 || state.Tickets[index] is not { Commercial: { } prior } row ||
            prior != (use with { Disposition = prior.Disposition }) ||
            prior.Disposition == WriterCommercialDisposition.AccountRetired && disposition == WriterCommercialDisposition.AccountOwns) return;
        var resolved = Resolve(prior, disposition);
        if (resolved != prior)
            _ = Update(state, index, row with { Commercial = resolved,
                SelectedCommercial = row.BoundDestinationIsCommercial(privateOnly: state.CommercialDomain == Guid.Empty) });
    }

    private static WriterCommercialUse? Resolve(WriterCommercialUse use, WriterCommercialDisposition disposition) =>
        disposition == WriterCommercialDisposition.NoUse ? null : use with { Disposition = disposition };

    internal bool EndDirectUse(string ticket, WriterDirectUse use) => ChangeDirectUse(ticket,
        row => row.Direct == use ? row with { Direct = use with { Ended = true } } : null);

    private bool ChangeDirectUse(string ticket, Func<WriterTicketRecord, WriterTicketRecord?> change)
    {
        using var guard = _gate.EnterScope();
        var state = _current.Record;
        var index = IndexOf(state, ticket);
        return Available && index >= 0 && change(state.Tickets[index]) is { } next && Update(state, index, next);
    }

    internal bool Finish(string ticket, TicketState outcome, string? code, DateTimeOffset now)
    {
        using var guard = _gate.EnterScope();
        var state = _current.Record;
        var index = IndexOf(state, ticket);
        if (!Available || index < 0 || state.EventHead == long.MaxValue) return false;
        var row = state.Tickets[index];
        if (row.Terminal is { } terminal) return terminal.State == outcome && terminal.Code == code;
        var end = new WriterTicketTerminal(outcome, code, state.EventHead + 1, now);
        return Update(state with { EventHead = end.Event }, index, row with { Terminal = end }, ProjectTerminal(row, end));
    }

    internal bool AllowsRoute(ManagerAuthorityBinding? authority, Uri endpoint)
    {
        if (!Available) return false;
        foreach (var row in Read().Tickets)
        {
            var recovered = _recovered.Contains(row.Id);
            if (authority is not null)
            {
                if (recovered && (Unsettled(row.Activation, authority) || Unsettled(row.Dispatch, authority))) return false;
            }
            else if (row.Direct is { Ended: false } direct && (recovered || row.Terminal is not null) &&
                Uri.Compare(direct.Endpoint, endpoint, UriComponents.SchemeAndServer, UriFormat.SafeUnescaped, StringComparison.OrdinalIgnoreCase) == 0)
                return false;
        }
        return true;
    }

    private static bool Unsettled(WriterManagerUse? use, ManagerAuthorityBinding authority) =>
        use is { Proof: null } && use.Offer.Authority == authority;

    private IReadOnlyList<RouterEvent> ReadEvents(long since, int max)
    {
        var events = new List<RouterEvent>();
        foreach (var row in Read().Tickets)
        {
            if (row.AcceptedEvent > since)
                events.Add(Project(row, row.AcceptedEvent, row.Created, "request.enqueued", null, null));
            if (row.SelectedEvent is { } selected && selected > since)
                events.Add(Project(row, selected, row.SelectedAt!.Value, "request.selected", row.Engine, null));
            if (row.Terminal is { } terminal && terminal.Event > since)
                events.Add(ProjectTerminal(row, terminal));
        }
        events.Sort(static (left, right) => left.Seq.CompareTo(right.Seq));
        if (events.Count > max) events.RemoveRange(max, events.Count - max);
        return events;
    }

    private static RouterEvent ProjectTerminal(WriterTicketRecord row, WriterTicketTerminal terminal) => Project(row,
        terminal.Event, terminal.At, terminal.State switch
        {
            TicketState.Completed => "request.completed",
            TicketState.Cancelled => "request.cancelled",
            _ => "request.failed",
        }, row.Engine, terminal.Code);

    private static RouterEvent Project(WriterTicketRecord row, long sequence, DateTimeOffset at, string kind, string? engine,
        string? reason) => new()
    {
        Seq = sequence, Timestamp = at, Kind = kind, OwnerGroup = row.Group, ThreadId = row.Thread, TicketId = row.Id,
        Model = row.Model, Engine = engine, Reason = reason,
    };

    private static int IndexOf(WriterJournalSnapshot state, string ticket)
    {
        for (var index = 0; index < state.Tickets.Length; index++)
            if (state.Tickets[index].Id == ticket) return index;
        return -1;
    }

    private static WriterManagerUse? Use(WriterTicketRecord row, ManagerOfferKind kind) =>
        kind == ManagerOfferKind.Activate ? row.Activation : row.Dispatch;

    private static WriterTicketRecord SetUse(WriterTicketRecord row, ManagerOfferKind kind, WriterManagerUse use) =>
        kind == ManagerOfferKind.Activate ? row with { Activation = use } : row with { Dispatch = use };

    private bool Update(WriterJournalSnapshot state, int index, WriterTicketRecord row, RouterEvent? published = null) =>
        Save(state with { Tickets = state.Tickets.SetItem(index, row) }, published);

    private bool Save(WriterJournalSnapshot proposed, RouterEvent? published = null)
    {
        if (_store.Advance(_current.Head, proposed with { Revision = _current.Head.Revision + 1,
                Predecessor = _current.Head.Digest }) is not { } accepted)
        {
            Volatile.Write(ref _unavailable, 1);
            return false;
        }
        if (published is null) Volatile.Write(ref _current, accepted);
        else Events.PublishRecorded(published, () => Volatile.Write(ref _current, accepted));
        return true;
    }
}
