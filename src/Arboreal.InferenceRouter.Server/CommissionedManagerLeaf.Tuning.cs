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
            return new(TuningBrokerOutcome.Refused);

        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(shutdown, cancellationToken);
        var token = lifetime.Token;
        var acquire = request.Acquire;
        var prior = ledger.ReadTuning(acquire).Outcome;
        if (request.Action == ManagerTuningAction.Read)
            return new(prior, Original: request.Original is { } original ? ledger.ReadTuningOriginal(acquire, original) : null);

        if (request.Action == ManagerTuningAction.Release)
        {
            prior = ledger.DrainTuning(acquire).Outcome;
            if (prior == TuningBrokerOutcome.Refused)
                return new(ledger.FenceAbsentTuning(acquire, DateTimeOffset.UtcNow).Outcome);
            if (prior != TuningBrokerOutcome.Draining) return new(prior);
            foreach (var operation in _active.Values)
                if (operation.Offer.Tuning?.Lease == acquire.Id)
                    Signal(new(operation.Offer, ManagerDelivery.Departed));
        }

        if (request.Action == ManagerTuningAction.Acquire && prior != TuningBrokerOutcome.Refused)
            return new(prior);
        if (!AllowsTuningEffect())
            return new(request.Action == ManagerTuningAction.Release ? TuningBrokerOutcome.Draining : TuningBrokerOutcome.Refused);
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
                request.OutputAllowance, DateTimeOffset.UtcNow);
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
        do
        {
            var read = await ReadNativeAsync(generation, acquire, exchange, body, token).ConfigureAwait(false);
            if (read is not null)
            {
                reply = read;
                break;
            }
            if (request.Action != ManagerTuningAction.Release) return new(ledger.ReadTuning(acquire).Outcome);
            await Task.Delay(TimeSpan.FromMilliseconds(50), token).ConfigureAwait(false);
        } while (true);
        if (request.Action == ManagerTuningAction.Release)
            return new(ledger.ReleaseTuning(acquire, request.Challenge).Outcome);
        return reply;
    }

    private async ValueTask<ManagerTuningReply?> ReadNativeAsync(CommissionedServingIssuer.PreparedGeneration generation,
        TuningAcquire acquire, TuningExchange exchange, ReadOnlyMemory<byte> body, CancellationToken token)
    {
        if (ledger.ReserveTuningExchange(acquire, exchange, DateTimeOffset.UtcNow) is not { } reserved) return null;
        if (token.IsCancellationRequested || ledger.Issue(reserved) is not { } issued)
        {
            _ = ledger.CancelBeforeConnect(reserved);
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
                issued, deadline: null, token).ConfigureAwait(false);
            bound = ledger.BindAccepted(issued, connection.Accepted);
            if (bound is null || token.IsCancellationRequested ||
                await native.ReadTuningGenerationAsync(acquire, token).ConfigureAwait(false) != generation ||
                !ledger.MayWriteTuningExchange(bound, DateTimeOffset.UtcNow) || !AllowsTuningEffect() ||
                !generation.Endpoint.Evidence.IsLive(connection.Accepted))
                return null;

            var bytes = await connection.ReadTuningAsync(generation.Resident.Endpoint, generation.Resident.Credential, body,
                token).ConfigureAwait(false);
            if (exchange.Kind == TuningExchangeKind.Count)
            {
                if (JsonSerializer.Deserialize(bytes, TuningTransportJson.Default.TuningNativeCount) is { } evidence &&
                    evidence.Lease == acquire.Id && evidence.Use == bound.Id && evidence.Challenge == exchange.Challenge &&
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
        catch (Exception error) when (OperationHeadTransport.IsUnavailable(error) || error is HttpRequestException)
        {
            // An unusable response cannot stand in for a backend measurement or for FD retirement.
        }
        finally
        {
            if (bound is null)
            {
                if (connection is not null) await connection.DisposeAsync().ConfigureAwait(false);
            }
            else if (connection is not null && await connection.CloseAndConfirmTerminalAsync(generation.Endpoint.Evidence,
                native.TuneTerminalTimeout).ConfigureAwait(false) is { } terminal)
            {
                committed = ledger.CompleteTuningExchange(bound, terminal, observation?.Idle, count, DateTimeOffset.UtcNow);
            }
        }
        return committed ? new(ledger.ReadTuning(acquire).Outcome, count, observation, original) : null;
    }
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
