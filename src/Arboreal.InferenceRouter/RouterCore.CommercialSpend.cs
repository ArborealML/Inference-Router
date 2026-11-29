namespace Arboreal.InferenceRouter;

internal readonly record struct CommercialRouteOffer(decimal? Cost, long? Maximum, SubscriptionQuote? Subscription, bool Overflow);

// The queued ticket owns the preparation until exact take or queue retirement. The
// spending reservation owns the account writer through asynchronous finalization.
internal sealed class CommercialSpendPreparation(EngineRuntime engine, DirectChatProvider provider, string model,
    CommercialSpendStore.Reservation reservation, CancellationTokenSource stop) : IDisposable
{
    internal EngineRuntime Engine { get; } = engine;
    internal DirectChatProvider Provider { get; } = provider;
    internal string Model { get; } = model;
    internal CommercialSpendStore.Reservation Reservation { get; } = reservation;
    internal CancellationTokenSource Stop { get; } = stop;
    internal TaskCompletionSource Finished { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal volatile PreparedCommercialSend? Prepared;
    internal void Cancel() => _ = Stop.CancelAsync();

    [System.Diagnostics.CodeAnalysis.SuppressMessage("IDisposableAnalyzers.Correctness", "IDISP007:Don't dispose injected",
        Justification = "The queued preparation exclusively owns the transferred cancellation source.")]
    public void Dispose() => Stop.Dispose();
}

public sealed partial class RouterCore
{
    private static readonly TimeSpan s_spendPreparationLimit = TimeSpan.FromSeconds(10);
    internal TimeSpan CommercialSpendPreparationLimitForTests = s_spendPreparationLimit;

    private static bool IsCommercialSpendRefusal(string reason) => reason is "commercial_charge_unbounded" or
        "commercial_budget_exhausted" or "commercial_spend_authority_unavailable" or "commercial_spend_reconciliation_required" or
        "commercial_transport_unavailable";

    [System.Diagnostics.CodeAnalysis.SuppressMessage("Microsoft.Reliability", "CA2000:Dispose objects before losing scope",
        Justification = "The queued ticket owns the preparation or transfers it to physical retirement.")]
    [System.Diagnostics.CodeAnalysis.SuppressMessage("IDisposableAnalyzers.Correctness", "IDISP001:Dispose created",
        Justification = "The queued ticket owns the preparation or transfers it to physical retirement.")]
    private AdmissionTake StartCommercialPreparation(QueuedRequest request, EngineRuntime engine, DirectChatProvider provider, string model)
    {
        var ticket = request.Ticket;
        if (ticket.CommercialPreparation is not null) return new(TakeResult.Preparing);
        if (ticket.ExecCts is not { } execution || request.CommercialService?.TryGetValue(new(engine, model), out var offer) != true)
            return new(TakeResult.Ineligible);
        var capacity = _commercialCapacity!.TryReserve(provider, provider.Models[model], ticket, durableRate: true);
        if (capacity is null) return new(TakeResult.Ineligible);
        var reservation = _commercialSpend!.TryReserve(capacity, offer.Maximum!.Value, ticket, offer.Subscription, offer.Overflow);
        if (reservation is null)
        {
            capacity.Finish(upstreamRetired: false);
            return new(TakeResult.Ineligible, FinalBlocker: new(_commercialSpend.Probe(capacity.Identity, offer.Maximum!.Value,
                offer.Subscription, offer.Overflow) ??
                "commercial_spend_authority_unavailable"));
        }
        var preparation = new CommercialSpendPreparation(engine, provider, model, reservation,
            CancellationTokenSource.CreateLinkedTokenSource(_shutdownToken, request.CallerToken, execution.Token));
        ticket.CommercialPreparation = preparation;
        return new(TakeResult.Preparing, StartPreparation: () =>
        {
            _ = Task.Run(() => PrepareCommercialAsync(request, preparation));
            _ = WatchCommercialPreparationAsync(request.Ticket, preparation);
        });
    }

    private async Task WatchCommercialPreparationAsync(RouterTicket ticket, CommercialSpendPreparation preparation)
    {
        try { await preparation.Finished.Task.WaitAsync(CommercialSpendPreparationLimitForTests, _clock).ConfigureAwait(false); }
        catch (TimeoutException)
        {
            const string code = "commercial_spend_authority_unavailable";
            bool removed;
            lock (_gate)
                removed = ReferenceEquals(ticket.CommercialPreparation, preparation) && ClaimQueuedEnd(ticket, code) == QueueEndClaim.Removed;
            if (removed) SettleQueueEnd(ticket, code, null);
        }
    }

    private void WithdrawRevokedCommercialPreparation(QueuedRequest request)
    {
        lock (_gate)
        {
            if (!_queues.TryGetValue(request.Ticket.Model, out var queue) || !queue.Contains(request) ||
                request.Ticket.CommercialPreparation is not { Prepared: not null } preparation ||
                _commercialSpend!.ProbePrepared(preparation.Reservation) is not { } refusal) return;
            RecordCommercialRefusal(request, new(preparation.Engine, preparation.Model), refusal);
            RetireCommercialPreparation(request.Ticket);
        }
    }

    private async Task PrepareCommercialAsync(QueuedRequest request, CommercialSpendPreparation preparation)
    {
        try
        {
            preparation.Prepared = await _directChat!.PrepareSpendAsync(request, preparation.Provider, preparation.Model, preparation.Reservation,
                _writerJournal, preparation.Stop.Token).ConfigureAwait(false);
        }
        catch (Exception error) when (OwnedPrivatePolicy.IsRecoverableAuthorityFailure(error))
        {
            lock (_gate)
            {
                RecordCommercialRefusal(request, new(preparation.Engine, preparation.Model),
                    (error as RouterRequestException)?.Code ?? "commercial_spend_authority_unavailable");
                if (ReferenceEquals(request.Ticket.CommercialPreparation, preparation))
                    RetireCommercialPreparation(request.Ticket);
            }
        }
        finally
        {
            preparation.Finished.TrySetResult();
            SignalDispatch();
        }
    }

    private static void RecordCommercialRefusal(QueuedRequest request, ModelRoute route, string reason)
    {
        // A fresh anchored quota observation can make a parked route eligible again.
        if (!CommercialSpendStore.IsSubscriptionRefusal(reason))
            (request.CommercialRefusals ??= []).TryAdd(route, reason);
    }

    private void RetireCommercialPreparation(RouterTicket ticket)
    {
        if (Interlocked.Exchange(ref ticket.CommercialPreparation, null) is not { } preparation) return;
        preparation.Cancel();
        _ = Task.Run(() => FinishCommercialAsync(preparation));
    }

    [System.Diagnostics.CodeAnalysis.SuppressMessage("IDisposableAnalyzers.Correctness", "IDISP007:Don't dispose injected",
        Justification = "Detaching the preparation from the ticket transfers exclusive disposal ownership.")]
    private async Task FinishCommercialAsync(CommercialSpendPreparation preparation)
    {
        using (preparation)
        {
            await preparation.Finished.Task.ConfigureAwait(false);
            preparation.Reservation.Attempt.Finish(upstreamRetired: false);
            await _commercialSpend!.FinishAsync(preparation.Reservation).ConfigureAwait(false);
            if (preparation.Reservation.WriterUse is { } use && _writerJournal is { } journal)
            {
                journal.ResolveCommercialUse(use, _commercialSpend.ResolveWriterUse(use));
                SignalDispatch();
            }
            var ticket = preparation.Reservation.Ticket;
            _events.Append(new RouterEvent { Kind = "request.commercial_liability", TicketId = ticket.Id,
                ThreadId = ticket.ThreadId, Engine = preparation.Engine.Name, Model = ticket.Model, CommercialLiability = ticket.CommercialLiability });
        }
    }

    internal async Task<CommercialSpendRecord> ReconcileCommercialSpendAsync(CommercialSpendReceipt receipt, CancellationToken cancellationToken)
    {
        if (_commercialSpend is not { } spend) throw ControlledDirectChat.Unavailable();
        var (result, changed) = await spend.ReconcileAsync(receipt, _commercialCapacity!, cancellationToken).ConfigureAwait(false);
        if (_writerJournal is { } journal && journal.Read().Tickets.FirstOrDefault(row => row.Commercial?.Attempt == result.Attempt)
            ?.Commercial is { } use)
        {
            journal.ResolveCommercialUse(use, spend.ResolveWriterUse(use));
            SignalDispatch();
        }
        if (changed)
            _events.Append(new RouterEvent { Kind = "commercial.liability_reconciled",
                CommercialLiability = spend.ReadLiability(new(result.Attempt, result.MaximumMicroUsd, "unresolved")) });
        return result;
    }

    internal Task ApplyCommercialSubscriptionAsync(SubscriptionUpdate update, CancellationToken cancellationToken) =>
        (_commercialSpend ?? throw ControlledDirectChat.Unavailable()).ApplySubscriptionAsync(update, cancellationToken);
}
