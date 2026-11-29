using Arboreal.InferenceRouter.Lifecycle;

namespace Arboreal.InferenceRouter;

public sealed partial class RouterCore
{
    private const int DirectChatDefaultStreamLimitBytes = 64 * 1024;

    private async Task RunControlledDirectChatAsync(QueuedRequest candidate, EngineRuntime engine, CancellationToken ct)
    {
        var ticket = candidate.Ticket;
        var provider = engine.DirectChat!;
        if (_directChat is null || !provider.Models.TryGetValue(ticket.Model, out var model)) throw ControlledDirectChat.Unavailable();
        var attempt = candidate.CommercialAttempt ?? throw ControlledDirectChat.Unavailable();
        var prepared = ticket.CommercialPreparation?.Prepared;
        var choices = prepared?.Choices ?? 1;
        ReadOnlyMemory<byte> body = prepared?.Body ?? DirectChatProtocol.Project(candidate.Request, provider, model, out choices);
        if (!engine.TryBeginForward(ct)) throw new OperationCanceledException(ct);
        using var validation = new DirectChatResponse(provider, model, ResponseTimeoutClockForTests, choices, ct);
        using var watchStop = new CancellationTokenSource();
        var watch = ObserveDirectDeadlineAsync();
        var upstreamRetired = false;
        try
        {
            await using var use = await _directChat.SendAsync(provider, model, ticket, attempt, body, prepared, validation.Token, _writerJournal)
                .ConfigureAwait(false);
            var response = use.Response;
            attempt.ObserveHeaders(response);
            validation.Bind(response);
            var status = (int)response.StatusCode;
            if (status is 400 or 401 or 402 or 403 or 404 or 429)
            {
                // The controlled protocol treats these validated HTTP refusal statuses as
                // nonacceptance. No response-body consumption is needed to enforce their restriction.
                upstreamRetired = true;
                throw validation.Metrics.Refusal(default, status);
            }
            if (!response.IsSuccessStatusCode || !ticket.IsStreamingRequest)
            {
                if (response.IsSuccessStatusCode && !string.Equals(response.Content.Headers.ContentType?.MediaType,
                    "application/json", StringComparison.OrdinalIgnoreCase)) throw DirectChatProtocol.BadResponse();
                var complete = await validation.ReadBufferedAsync(response).ConfigureAwait(false);
                upstreamRetired = true;
                ticket.CommercialEvidence = validation.Evidence();
                ticket.InferenceCost = validation.CostEvidence(attempt.Id, engine.Name);
                Complete(ticket, complete);
                return;
            }
            if (!string.Equals(response.Content.Headers.ContentType?.MediaType, "text/event-stream", StringComparison.OrdinalIgnoreCase))
                throw DirectChatProtocol.BadResponse();
            var observer = StartStreamObservation(ticket, model.ServedId, choices);
            validation.Observe(observer);
            try
            {
                var streamError = await PumpStreamAsync(engine, ticket, response.Content, ticket.StreamChannel!, observer,
                    gate: null, ct, directChat: validation).ConfigureAwait(false);
                if (streamError is not null) throw DirectChatProtocol.BadResponse();
                upstreamRetired = true;
                ticket.CommercialEvidence = validation.Evidence();
                ticket.InferenceCost = validation.CostEvidence(attempt.Id, engine.Name);
                if (ticket.HttpDelivery is { } delivery) delivery.Seal(HttpStreamOutcome.Acknowledged);
                else Complete(ticket);
            }
            catch
            {
                observer.End(StreamInputEnd.Fault);
                throw;
            }
        }
        catch (RouterRequestException error) when (!upstreamRetired && error.Code == "commercial_rate_limited")
        {
            attempt.ObserveMappedBackoff(validation.Evidence().RetryAfterMilliseconds);
            throw;
        }
        catch (Exception error) when (!upstreamRetired && !ct.IsCancellationRequested && validation.TimedOut &&
            OwnedPrivatePolicy.IsRecoverableAuthorityFailure(error))
        {
            throw validation.Timeout();
        }
        finally
        {
            if (validation.Metrics is not null) ticket.CommercialEvidence = validation.Evidence();
            attempt.Finish(upstreamRetired);
            engine.EndForward();
            await watchStop.CancelAsync().ConfigureAwait(false);
            await watch.ConfigureAwait(false);
        }

        async Task ObserveDirectDeadlineAsync()
        {
            using var wait = CancellationTokenSource.CreateLinkedTokenSource(validation.DeadlineToken, ct, watchStop.Token);
            try { await Task.Delay(System.Threading.Timeout.InfiniteTimeSpan, wait.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) when (wait.IsCancellationRequested) { }
            if (!ct.IsCancellationRequested && validation.TimedOut)
            {
                var failure = validation.Timeout();
                if (validation.Metrics is not null) ticket.CommercialEvidence = validation.Evidence();
                Fail(ticket, failure.Code, failure.Message);
            }
        }
    }

    private static bool AllowsControlledCommercialTopology(RouterConfig config, ControlledDirectChat direct,
        Func<EngineDefinition, IEngineLifecycleProvider>? lifecycleFactory) => config.Engines.Count == 0 ||
        direct.Routing is not null && lifecycleFactory is null && config.Engines.Values.All(static engine =>
            DirectChatProvider.IsControlledLoopback(engine.Endpoint) && engine.ResolveLifecycleOwner() == EngineLifecycleOwner.External &&
            engine.LifecycleGroup is null && engine.ApiKey is null && engine.ApiKeyFile is null);

    private IReadOnlyDictionary<DirectChatProvider, CommercialRouteOffer>? ReadCommercialService(ConfigurationGeneration generation,
        string model, InferenceRequest request, long estimatedInput, OwnedTicketPolicy? policy)
    {
        if (_commercialCapacity is null) return null;
        var eligible = new Dictionary<DirectChatProvider, CommercialRouteOffer>();
        if (_directChat?.Routing?.Fallback == CommercialFallback.PrivateOnly) return eligible;
        var hasPrivateAlternative = generation.Engines.Values.Any(engine => engine.DirectChat is null && engine.CanServeModel(model));
        var equivalence = hasPrivateAlternative ? _directChat?.PrivateEquivalences?.GetValueOrDefault(model) : null;
        foreach (var engine in generation.Engines.Values)
        {
            if (engine.DirectChat is not { } provider || policy is not null && !AllowsOwnedRoute(policy, engine) ||
                !provider.Models.TryGetValue(model, out var definition) ||
                hasPrivateAlternative && equivalence != definition.Equivalence) continue;
            var ceiling = _commercialSpend?.Quote(provider, request);
            if (_commercialSpend is not null && ceiling is null) continue;
            if (!DirectChatProtocol.TryReadService(request, provider, definition, estimatedInput, out var cost)) continue;
            SubscriptionQuote? quota = null;
            if (_commercialSpend is { } spend && spend.HasSubscriptionPlan(provider))
            {
                var projection = DirectChatProtocol.Project(request, provider, definition, out _);
                quota = spend.QuoteSubscription(provider, model, projection);
                if (quota is null) continue;
            }
            eligible.Add(provider, new(cost, ceiling, quota, policy?.Scope.Permits(OwnedInferencePermission.CommercialOverflow) == true));
        }
        return eligible;
    }

    private Blocker? ProbeCommercial(QueuedRequest request, DirectChatProvider provider)
    {
        if (request.CommercialService?.TryGetValue(provider, out var offer) != true) return new("commercial_route_ineligible");
        var preparation = request.Ticket.CommercialPreparation;
        if (_commercialSpend is { } spend)
        {
            if (request.CommercialRefusals?.TryGetValue(provider, out var refusal) == true) return new(refusal);
            if (preparation is not null)
            {
                if (preparation.Prepared is null || !ReferenceEquals(preparation.Provider, provider))
                    return new("commercial_spend_preparing");
                if (spend.ProbePrepared(preparation.Reservation) is { } unavailable) return new(unavailable);
            }
            else if (spend.Probe(CommercialScopeIdentity.For(provider, provider.Models[request.Ticket.Model]), offer.Maximum!.Value,
                offer.Subscription, offer.Overflow) is { } spent)
                return new(spent);
        }
        if (_directChat?.Routing is { Fallback: CommercialFallback.WaitForPrivate } policy &&
            policy.PrivateWait - ReadQueueElapsed(request) is var remaining && remaining > TimeSpan.Zero)
        {
            _commercialCapacity!.WakeAfter(remaining);
            return new("commercial_wait_for_private");
        }
        var block = preparation is null ? _commercialCapacity!.Probe(provider, provider.Models[request.Ticket.Model]) :
            preparation.Reservation.Attempt.ProbeReserved();
        if (block is not { } blocked) return null;
        return new(blocked.Reason, blocked.Scope switch
        {
            CommercialScopeKind.Provider => "provider",
            CommercialScopeKind.Account => "account",
            CommercialScopeKind.Model => "model",
            CommercialScopeKind.Key => "key",
            _ => null,
        });
    }

    private CommercialRouteRank? DescribeCommercialRank(QueuedRequest request, EngineRuntime engine)
    {
        if (_commercialCapacity is null) return null;
        if (engine.DirectChat is not { } provider) return new(_directChat?.Routing?.PrivatePreference ?? 0, 0m);
        var offer = request.CommercialService?.GetValueOrDefault(provider);
        var prepared = request.Ticket.CommercialPreparation;
        var mode = ReferenceEquals(prepared?.Provider, provider) ? prepared?.Reservation.Subscription?.Prediction : null;
        mode ??=
            (offer is { Subscription: { } quote, Maximum: { } maximum } && _commercialSpend is { } spend
                ? spend.PreviewSubscription(CommercialScopeIdentity.For(provider, provider.Models[request.Ticket.Model]), maximum, quote, offer.Value.Overflow)
                : SubscriptionPrediction.NotEnrolled);
        return new(provider.Limits.Preference, offer?.Cost, Commercial: true, PredictedIncluded: mode == SubscriptionPrediction.Included);
    }

    private static bool SharesCommercialScope(EngineRuntime earlier, QueuedRequest prior, EngineRuntime selected,
        QueuedRequest candidate) => earlier.DirectChat is { } left && selected.DirectChat is { } right &&
        left.Models.TryGetValue(prior.Ticket.Model, out var first) && right.Models.TryGetValue(candidate.Ticket.Model, out var second) &&
        CommercialCapacity.SharesScope(left, first, right, second);

    internal bool ConfirmCommercialRetirementForTests(Guid writer, Guid attempt) =>
        _commercialCapacity?.ConfirmRetired(writer, attempt) == true;
}
