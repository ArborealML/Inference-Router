namespace Arboreal.InferenceRouter;

public sealed partial class RouterCore
{
    private bool SupportsNumericCandidate(EngineRuntime engine, string model, OwnedTicketPolicy? policy) =>
        _writerJournal is null && engine.ResponseTimeout is not null && engine.DirectChat is null && engine.Definition.MayaContextFit is { Renderer: MayaContextFit.Renderer } enrollment &&
        enrollment.Model == model &&
        OwnedPrivatePolicy.IsPrivateLiteral(engine.Definition.Endpoint) && engine.Definition.Endpoint.AbsolutePath is "/v1" or "/v1/" &&
        _hostManager?.Owns(engine.Name) != true && (policy is null || _ownedPolicy?.AllowsMayaFit(policy, engine.Name) == true);

    private void RequireNumericCandidates(ConfigurationGeneration generation, string model, long floor, OwnedTicketPolicy? policy)
    {
        var anyQualified = false;
        var anyUnknownWindow = false;
        foreach (var engine in generation.Engines.Values)
        {
            if (!SupportsNumericCandidate(engine, model, policy)) continue;
            anyQualified = true;
            var cap = engine.Capability;
            var window = cap.Serving.WindowFor(model);
            if (window == 0) anyUnknownWindow = true;
            if (window >= floor || generation.Settings.AutoSwitch && LocalGroup(engine.Name) is not null &&
                PrefixAwareScheduler.SmallestFittingProfile(engine.ProfilesForModel(model), floor) is not null)
                return;
        }
        if (!anyQualified || anyUnknownWindow) throw MayaContextFit.Unavailable();
        throw new RouterRequestException("context_does_not_fit", "The requested floor exceeds the eligible serving context.");
    }
}
