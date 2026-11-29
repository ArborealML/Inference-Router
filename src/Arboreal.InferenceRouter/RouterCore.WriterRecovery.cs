using System.Security.Cryptography;

namespace Arboreal.InferenceRouter;

public sealed partial class RouterCore
{
    internal const string WriterAuthorityUnavailable = "writer_authority_unavailable";

    private TicketSnapshot? ReadWriterTicket(string id, PolicyGroupKey? scope)
    {
        if (scope is null || _writerJournal?.Read() is not { } recorded ||
            recorded.Tickets.FirstOrDefault(row => row.Id == id && row.Group == scope) is not { } ticket)
            return null;
        var terminal = ticket.Terminal;
        var state = terminal?.State ?? (ticket.SelectedEvent is null ? TicketState.Queued : TicketState.Executing);
        return new TicketSnapshot
        {
            Id = ticket.Id, ThreadId = ticket.Thread, Model = ticket.Model, QueuedAt = ticket.Created,
            State = state.ToString(), Engine = ticket.Engine, ModelVariant = ticket.ModelVariant, ErrorCode = terminal?.Code,
            Error = terminal?.Code switch
            {
                "writer_outcome_indeterminate" => "the prior writer could have started this request",
                "cancelled" => "cancelled before the prior writer proved an effect",
                _ => null,
            },
            PrivateAttemptMayHaveSent = ticket.Dispatch is not null || ticket.Direct is not null,
            DestinationTrust = SelectedDestinationTrust(ticket.Engine,
                ticket.BoundDestinationIsCommercial(privateOnly: recorded.CommercialDomain == Guid.Empty)),
            WriterPhysicalState = ReadWriterPhysicalState(ticket),
        };
    }

    private static string? SelectedDestinationTrust(string? engine, bool? commercial) =>
        engine is null || commercial is null ? null : commercial.Value ? "commercial" : "private";

    private bool WriterCancellationPending(string id, PolicyGroupKey? scope) => scope is not null &&
        _writerJournal?.Read().Tickets.Any(row => row.Id == id && row.Group == scope &&
            (row.Activation is { Proof: null } || row.Dispatch is { Proof: null } || row.Direct is { Ended: false } ||
                row.Commercial is { Disposition: WriterCommercialDisposition.Pending or WriterCommercialDisposition.AccountOwns })) == true;

    internal void WakeWriterDispatch() => SignalDispatch();

    private string? ReadWriterPhysicalState(string id) => _writerJournal?.Read().Tickets.FirstOrDefault(row => row.Id == id) is { } row
        ? ReadWriterPhysicalState(row) : null;

    private static string ReadWriterPhysicalState(WriterTicketRecord row)
    {
        if (row.Commercial is { } use)
            return use.Disposition == WriterCommercialDisposition.AccountRetired ? "retired" : row.Terminal is null ? "pending" : "quarantined";
        if (row.Direct is { Ended: false }) return row.Terminal is null ? "pending" : "quarantined";
        if (row.Activation is { Proof: null } || row.Dispatch is { Proof: null }) return "pending";
        return row.Direct is { Ended: true } || row.Dispatch?.Proof?.Retirement == Lifecycle.ManagerRetirement.Retired
            ? "retired" : "no_use";
    }

    private bool CommitWriterTerminal(RouterTicket ticket, TicketState outcome, string? code)
    {
        if (!ticket.WriterDurable || _writerJournal?.Finish(ticket.Id, outcome, code, _clock.GetUtcNow()) == true) return true;
        // The external commit may have succeeded even when its exact readback did not.
        // Keep the unanswered terminal for the next writer. Close the current exchange
        // without publishing an event or semantic terminal for either possible outcome.
        ticket.WriterTerminalUnavailable = true;
        const string reason = "the protected writer could not confirm the request outcome";
        ticket.Error = reason;
        ticket.ErrorCode = WriterAuthorityUnavailable;
        ticket.DetachWaitHooks();
        RetainTerminalTicket(ticket);
        ticket.StoreTerminalState(TicketState.Failed);
        ticket.SignalTerminalStream();
        ticket.StreamChannel?.Writer.TryComplete();
        ticket.CompletionTcs.TrySetException(new RouterRequestException(WriterAuthorityUnavailable, reason));
        SignalDispatch();
        return false;
    }

    private WriterDirectUse? RecordWriterDirectUse(RouterTicket ticket, string engine, Uri endpoint, byte[] body)
    {
        if (!ticket.WriterDurable || _writerJournal is not { } journal) return null;
        if (ticket.WriterDeadline is not { } deadline || deadline <= _clock.GetUtcNow())
            throw new RouterRequestException("deadline_exceeded", "the protected request deadline expired");
        var use = new WriterDirectUse(engine, endpoint, body.Length, Convert.ToHexString(SHA256.HashData(body)));
        if (!journal.PrepareDirectUse(ticket.Id, use))
            throw new RouterRequestException(WriterAuthorityUnavailable, "the protected writer could not confirm the exact exchange");
        ticket.WriterDirectUse = use;
        return use;
    }

    private void FinishWriterDirectUse(RouterTicket ticket)
    {
        if (ticket.WriterDirectUse is { } use && _writerJournal?.EndDirectUse(ticket.Id, use) == true)
        {
            ticket.WriterDirectUse = null;
            SignalDispatch();
        }
    }
}
