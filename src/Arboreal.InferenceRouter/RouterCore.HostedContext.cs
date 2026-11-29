namespace Arboreal.InferenceRouter;

public sealed partial class RouterCore
{
    // Only refuse when every ordinary route that could serve this model has a positive
    // refusal. A down, full, or unconfirmed alternative is still allowed to wake.
    private static RouterRequestException? ReadHostedRouteFailure(ConfigurationGeneration generation, string model,
        long required, bool explicitMinimum, IReadOnlyDictionary<DirectChatProvider, CommercialRouteOffer>? commercialService)
    {
        if (!generation.HasHostedForwarder) return null;

        var version = SumCapabilityVersions(generation);
        RouterRequestException? refusal = null;
        foreach (var engine in generation.Engines.Values)
        {
            if (engine.DirectChat is { } provider)
            {
                if (commercialService?.ContainsKey(provider) == true) return null;
                continue;
            }

            var cap = engine.Capability;
            if (!engine.CanServeModel(model, cap))
            {
                if (engine.MayHaveHostedWindow(model, cap) || !cap.Healthy && !engine.HasDeclaredCatalog) return null;
                continue;
            }

            var failure = engine.ReadHostedCapacityFailure(cap, model, required, explicitMinimum);
            if (failure is not null)
            {
                refusal ??= failure;
                continue;
            }
            var tiers = engine.ProfilesForModel(model);
            if (!explicitMinimum || engine.UsesHostedModelWindows || tiers.Count == 0 ||
                PrefixAwareScheduler.SmallestFittingProfile(tiers, required) is not null)
                return null;
        }

        return refusal is not null && version == SumCapabilityVersions(generation) ? refusal : null;
    }

    private static long SumCapabilityVersions(ConfigurationGeneration generation)
    {
        var version = 0L;
        foreach (var engine in generation.Engines.Values) version += engine.Capability.Version;
        return version;
    }

    private bool TryFailHostedQueuedRequest(QueuedRequest request, ConfigurationGeneration generation)
    {
        if (!generation.HasHostedForwarder || request.Ticket.OwnedPolicy is not null || request.AutomaticFit is not null ||
            request.Request.Options is { Profile: not null } or { NumericContextMinimum: not null }) return false;
        RouterRequestException? failure;
        lock (_gate)
        {
            if (!ReferenceEquals(generation, CurrentGeneration) || ReadQueueEnd(request) is not null) return false;
            failure = ReadHostedRouteFailure(generation, request.Ticket.Model, request.RequiredContextTokens,
                request.ExplicitContextMinimum > 0, request.CommercialService);
            if (failure is null || ClaimQueuedEnd(request.Ticket, failure.Code) != QueueEndClaim.Removed) return false;
        }
        SettleQueueEnd(request.Ticket, failure.Code, request.QueueTime, failure.Message);
        return true;
    }
}
