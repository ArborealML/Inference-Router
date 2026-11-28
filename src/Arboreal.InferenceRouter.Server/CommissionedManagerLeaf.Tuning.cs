using System.Text.Json;
using Arboreal.InferenceRouter.Lifecycle;

namespace Arboreal.InferenceRouter.Server;

internal sealed partial class CommissionedManagerLeaf
{
    public async Task<ManagerTuningReply> TuneAsync(ManagerTuningRequest request, ReadOnlyMemory<byte> body,
        CancellationToken cancellationToken)
    {
        if (!request.IsValid() || request.Acquire.Authority != authority || tuning?.Matches(request.Acquire.Target) != true ||
            request.Acquire.CapabilitySha256 != tuning.CapabilitySha256 || request.BodyLength != body.Length ||
            request.Action == ManagerTuningAction.Count && (TuningBrokerProtocol.Digest(body.Span) != request.BodySha256 ||
                TuningBrokerProtocol.ReadTextAllowance(body, request.Acquire.Target.Model) == 0))
            return new(TuningBrokerOutcome.Refused, RefusalStage: TuningRefusalStage.ManagerEnrollment);

        var writer = request.CurrentWriter;
        if ((writerGate is null ? writer is not null || request.Acquire.OriginWriter is not null : writerGate.Current != writer || writer is null) ||
            request.Action is not (ManagerTuningAction.Release or ManagerTuningAction.Read) && writer != request.Acquire.OriginWriter)
            return new(TuningBrokerOutcome.Refused, RefusalStage: TuningRefusalStage.ManagerWriter);

        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(shutdown, cancellationToken);
        var token = lifetime.Token;
        var acquire = request.Acquire;
        var prior = ledger.ReadTuning(acquire).Outcome;
        if (request.Action == ManagerTuningAction.Read)
            return new(prior, Original: request.Original is { } original ? ledger.ReadTuningOriginal(acquire, original) : null);

        if (request.Action == ManagerTuningAction.Release)
        {
            prior = ledger.DrainTuning(acquire, writer).Outcome;
            if (prior == TuningBrokerOutcome.Refused)
                return new(ledger.FenceAbsentTuning(acquire, DateTimeOffset.UtcNow, writer).Outcome);
            if (prior != TuningBrokerOutcome.Draining) return new(prior);
            foreach (var operation in _active.Values)
                if (operation.Offer.Tuning?.Lease == acquire.Id)
                    Signal(new(operation.Offer, ManagerDelivery.Departed, CurrentWriter: writer));
        }

        if (request.Action == ManagerTuningAction.Acquire && prior != TuningBrokerOutcome.Refused)
            return new(prior);
        if (!AllowsTuningEffect())
            return request.Action == ManagerTuningAction.Release ? new(TuningBrokerOutcome.Draining) :
                new(TuningBrokerOutcome.Refused, RefusalStage: TuningRefusalStage.ManagerEffectAuthority);
        if (await native.ReadTuningGenerationAsync(acquire, token).ConfigureAwait(false) is not { } generation)
            return new(prior == TuningBrokerOutcome.Refused ? TuningBrokerOutcome.Refused : prior);

        if (request.Action == ManagerTuningAction.Acquire)
        {
            prior = ledger.AcquireTuning(acquire, DateTimeOffset.UtcNow).Outcome;
            if (prior != TuningBrokerOutcome.Pending) return new(prior);
        }
        if (request.Action == ManagerTuningAction.Claim)
        {
            var claimed = ledger.ClaimTuningOriginal(acquire, request.Original!.Value, request.BodySha256!,
                request.OutputAllowance, DateTimeOffset.UtcNow, writer);
            if (claimed is not null) return new(TuningBrokerOutcome.Held, Original: claimed);
            var retained = ledger.ReadTuningOriginal(acquire, request.Original!.Value);
            return new(retained is not null ? TuningBrokerOutcome.Conflict : TuningBrokerOutcome.Refused, Original: retained);
        }
        if (request.Action == ManagerTuningAction.Observe && request.Original is { } sample)
        {
            while (ledger.ReadTuningOriginal(acquire, sample) is { Phase: TuningOriginalPhase.Accepted })
                await Task.Delay(TimeSpan.FromMilliseconds(50), token).ConfigureAwait(false);
        }

        var exchange = new TuningExchange(acquire.Id, request.Challenge,
            request.Action == ManagerTuningAction.Count ? TuningExchangeKind.Count : TuningExchangeKind.Observe,
            request.Original, request.BodySha256, request.BodyLength, DrainProbe: request.Action == ManagerTuningAction.Release);

        ManagerTuningReply reply;
        var pollMilliseconds = 50;
        do
        {
            if (writerGate is not null && writerGate.Current != writer)
                return new(TuningBrokerOutcome.Refused, RefusalStage: TuningRefusalStage.ManagerWriter);
            var read = await ReadNativeAsync(generation, acquire, exchange, body, writer, token).ConfigureAwait(false);
            if (read is not null)
            {
                reply = read;
                break;
            }
            var outcome = ledger.ReadTuning(acquire).Outcome;
            if (request.Action != ManagerTuningAction.Release || outcome != TuningBrokerOutcome.Draining) return new(outcome);
            await Task.Delay(TimeSpan.FromMilliseconds(pollMilliseconds), token).ConfigureAwait(false);
            pollMilliseconds = Math.Min(pollMilliseconds * 2, 500);
        } while (true);
        if (request.Action == ManagerTuningAction.Release)
            return new(ledger.ReleaseTuning(acquire, reply.Observation!.Idle.Challenge, writer).Outcome);
        return reply;
    }

    private async ValueTask<ManagerTuningReply?> ReadNativeAsync(CommissionedServingIssuer.PreparedGeneration generation,
        TuningAcquire acquire, TuningExchange exchange, ReadOnlyMemory<byte> body, ManagerWriterIncarnation? writer,
        CancellationToken token)
    {
        if (ledger.ReserveTuningExchange(acquire, exchange, DateTimeOffset.UtcNow, writer) is not { } reserved) return null;
        if (token.IsCancellationRequested || ledger.Issue(reserved) is not { } issued)
        {
            _ = ledger.CancelTuningIssueBeforeConnect(reserved);
            return null;
        }

        ServingBackendConnection? connection = null;
        ServingBrokerUse? bound = null;
        TuningNativeObservation? observation = null;
        TuningCountReceipt? count = null;
        TuningOriginal? original = null;
        var committed = false;
        try
        {
            connection = await ServingBackendConnection.OpenAsync(generation.Endpoint, ServingBrokerIssuer.ServingIdentity(generation.Binding),
                issued, deadline: null, StartConnect, token).ConfigureAwait(false);
            bound = ledger.BindAccepted(issued, connection.Accepted) ?? ledger.ReadTuningBinding(issued, connection.Accepted) ??
                ledger.BindAccepted(issued, connection.Accepted);
            if (bound is null || token.IsCancellationRequested ||
                await native.ReadTuningGenerationAsync(acquire, token).ConfigureAwait(false) != generation ||
                !ledger.MayWriteTuningExchange(bound, DateTimeOffset.UtcNow) || !AllowsTuningEffect() ||
                !generation.Endpoint.Evidence.IsLive(connection.Accepted))
                return null;

            var bytes = await connection.ReadTuningAsync(generation.Resident.Endpoint, generation.Resident.Credential, body,
                StartWrite, token).ConfigureAwait(false);
            if (exchange.Kind == TuningExchangeKind.Count)
            {
                if (JsonSerializer.Deserialize(bytes, TuningTransportJson.Default.TuningNativeCount) is { } evidence &&
                    evidence.Lease == acquire.Id && evidence.Use == bound.Id && evidence.Challenge == reserved.Tuning!.Challenge &&
                    evidence.CapabilitySha256 == acquire.CapabilitySha256 && evidence.ExclusionSha256 == connection.Accepted.ExclusionDigest &&
                    evidence.MediaInputs == 0 && evidence.ExactFinalPreparation &&
                    evidence.Count is { } measured && measured.Context == generation.Resident.MeasuredWindow)
                    count = measured;
            }
            else if (JsonSerializer.Deserialize(bytes, TuningTransportJson.Default.TuningNativeObservation) is { } report &&
                report.Lease == acquire.Id && report.Use == bound.Id && report.Idle.Context == generation.Resident.MeasuredWindow &&
                report.ContextReserve is >= 0 and <= 64 && report.Idle.IsIdle(acquire, connection.Accepted) &&
                (exchange.DrainProbe || MatchesNativeResident(report, generation, acquire)))
            {
                if (exchange.Original is { } request)
                {
                    original = ledger.ReadTuningOriginal(acquire, request);
                    if (original is not { Phase: TuningOriginalPhase.Retired } || report.Measurement?.Binds(original) != true)
                        report = report with { Measurement = null };
                }
                else if (report.Measurement is not null)
                {
                    return null;
                }
                observation = report;
            }
        }
        catch (ServingBeforeConnectException)
        {
            _ = ledger.CancelBeforeConnect(issued);
        }
        catch (Exception error) when (OperationHeadTransport.IsUnavailable(error) || error is HttpRequestException)
        {
            // An unusable response cannot stand in for a backend measurement or for FD retirement.
        }
        finally
        {
            if (connection is not null && await connection.CloseAndConfirmTuningTerminalAsync(generation.Endpoint.Evidence,
                native.TuneTerminalTimeout).ConfigureAwait(false) is { } terminal)
            {
                if (bound is null) _ = ledger.RetireUnboundTuningNoRequest(issued, terminal);
                else committed = ledger.CompleteTuningExchange(bound, terminal,
                    observation is null ? null : observation.Idle with { ContextReserve = observation.ContextReserve },
                    count, DateTimeOffset.UtcNow);
            }
        }
        return committed ? new(ledger.ReadTuning(acquire).Outcome, count, observation, original) : null;

        ValueTask StartConnect(Func<ValueTask> start) => ledger.MayConnectTuningExchange(issued, DateTimeOffset.UtcNow)
            ? StartTuningEffect(writer, start) : ValueTask.FromException(new ServingEffectFencedException());

        ValueTask StartWrite(Func<ValueTask> start) => bound is not null && ledger.MayWriteTuningExchange(bound, DateTimeOffset.UtcNow)
            ? StartTuningEffect(writer, start) : ValueTask.FromException(new ServingEffectFencedException());

    }

    private ValueTask StartTuningEffect(ManagerWriterIncarnation? writer, Func<ValueTask> start) => !AllowsTuningEffect()
        ? ValueTask.FromException(new ServingEffectFencedException())
        : writerGate is null ? start() : writerGate.StartTuningEffect(writer, start);

    private bool AllowsTuningEffect() => proofSigner?.AllowsNewEffect(DateTimeOffset.UtcNow) == true;

    private static bool MatchesNativeResident(TuningNativeObservation report, CommissionedServingIssuer.PreparedGeneration generation,
        TuningAcquire acquire) => report.ExactSettings && report.Target is { } target && target.IsValid() &&
        target.Model.Value == acquire.Target.Model && target.Tier.Value == acquire.Target.Tier &&
        string.Equals(target.RecipeSha256.Value, acquire.Target.PlanDigest, StringComparison.OrdinalIgnoreCase) &&
        string.Equals(target.AdapterSha256.Value, acquire.CapabilitySha256, StringComparison.OrdinalIgnoreCase) &&
        target.NominalContext.Value == generation.Resident.TierWindow && target.ObservedContext.Value == generation.Resident.MeasuredWindow &&
        target.UsableContext.Value == generation.Resident.MeasuredWindow - report.ContextReserve &&
        target.ConfiguredSlots.Value == 1 && target.ObservedSlots.Value == 1;

}
