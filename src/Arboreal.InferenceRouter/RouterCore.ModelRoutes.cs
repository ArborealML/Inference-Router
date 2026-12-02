using System.Collections.Immutable;

namespace Arboreal.InferenceRouter;

internal sealed record LogicalModelIntent(long Generation, LogicalModel Definition, ImmutableArray<ModelRoute> Candidates);
internal readonly record struct ModelRoute(EngineRuntime Engine, string Model);

public sealed partial class RouterCore
{
    internal const string PrivateRouteUnavailableCode = "private_route_unavailable";

    private static RouterRequestException PrivateRouteUnavailable() =>
        new(PrivateRouteUnavailableCode, "the requested model has no eligible private AIR route");

    private LogicalModelIntent? ReadLogicalIntent(string requested, ConfigurationGeneration generation,
        OwnedTicketPolicy? policy, bool privateOnly)
    {
        if (!generation.Settings.LogicalModels.TryGetValue(requested, out var definition)) return null;
        var candidates = ImmutableArray.CreateBuilder<ModelRoute>(definition.Placements.Length);
        foreach (var placement in definition.Placements)
        {
            if (!generation.Engines.TryGetValue(placement.Engine, out var engine) ||
                privateOnly && !engine.AllowsPrivateInference(placement.Model)) continue;
            if (policy is not null && (!AllowsOwnedRoute(policy, engine) ||
                _workstationRoute is { } route && (route.Engine != engine.Name || route.Model != placement.Model))) continue;
            if (engine.DirectChat is { } provider && !MatchesLogicalEquivalence(definition, generation.Settings, provider, placement.Model))
                continue;
            candidates.Add(new(engine, placement.Model));
        }
        if (candidates.Count == 0 && policy is not null)
            throw new RouterRequestException("policy_route_denied", "the logical model has no authorized route");
        return new(generation.Number, definition, candidates.ToImmutable());
    }

    private bool MatchesLogicalEquivalence(LogicalModel logical, RouterConfig settings, DirectChatProvider provider, string model)
    {
        var equivalent = provider.Models[model].Equivalence;
        foreach (var placement in logical.Placements)
        {
            if (settings.Engines.ContainsKey(placement.Engine))
            {
                if (_directChat?.PrivateEquivalences?.GetValueOrDefault(placement.Model) != equivalent) return false;
            }
            else if (settings.CommercialProviders[placement.Engine].Enabled &&
                settings.CommercialProviders[placement.Engine].Models[placement.Model].Equivalence != equivalent)
                return false;
        }
        return true;
    }

    internal static string[] ReadModelAliases(ConfigurationGeneration generation, EngineModelDefinition model,
        string[]? selectors, bool privateOnly = false)
    {
        var settings = generation.Settings;
        var exactNames = privateOnly ? generation.PrivateExactNames : generation.ExactNames;
        var mappedAliases = privateOnly ? generation.PrivateAliases : generation.Aliases;
        var aliases = model.Aliases.Where(alias => !settings.LogicalModels.ContainsKey(alias) &&
            (!exactNames.TryGetValue(alias, out var exact) || exact.Equals(model.Name, StringComparison.OrdinalIgnoreCase)) &&
            (!mappedAliases.TryGetValue(alias, out var canonical) || canonical is not null));
        return [.. aliases, .. selectors ?? []];
    }

    internal string[]? ReadModelSelectors(ConfigurationGeneration generation, EngineRuntime engine, string model)
    {
        var settings = generation.Settings;
        var placement = new ModelPlacement(engine.Name, model);
        var selectors = settings.LogicalModels.Values.Where(logical => logical.Placements.Contains(placement) &&
            (engine.DirectChat is not { } provider || MatchesLogicalEquivalence(logical, settings, provider, model)))
            .Select(static logical => logical.Name).Order(StringComparer.Ordinal).ToArray();
        return selectors.Length == 0 ? null : selectors;
    }

    private static IEnumerable<ModelRoute> ReadModelRoutes(ConfigurationGeneration generation, QueuedRequest request) =>
        ReadModelRoutes(generation, request.Ticket.Model, request.LogicalIntent, request.PrivateOnly);

    private static IEnumerable<ModelRoute> ReadModelRoutes(ConfigurationGeneration generation, string model,
        LogicalModelIntent? logical, bool privateOnly = false)
    {
        if (logical is null)
        {
            var exact = (privateOnly ? generation.PrivateExactNames : generation.ExactNames).ContainsKey(model);
            foreach (var engine in generation.Engines.Values)
                if ((!privateOnly || engine.AllowsPrivateInference(model)) && (!exact || CanForwardExactModel(engine, model)))
                    yield return new(engine, model);
            yield break;
        }
        // A reload may remove a candidate. Its replacement must never change a queued request's identity.
        foreach (var route in logical.Candidates)
            if (ReferenceEquals(generation.Engines.GetValueOrDefault(route.Engine.Name), route.Engine))
                yield return route;
    }

    private static bool NoPrivateRoute(ConfigurationGeneration generation, string model, LogicalModelIntent? logical)
    {
        if (logical is not null) return !ReadModelRoutes(generation, model, logical, privateOnly: true).Any();
        ICapabilitySource[] candidates = [.. ReadModelRoutes(generation, model, logical, privateOnly: true)
            .Select(static route => route.Engine)];
        // The global indices identify a known name. Only private resolution decides its forwarding spelling.
        var catalogName = generation.ExactNames.ContainsKey(model) || generation.Aliases.ContainsKey(model);
        return candidates.Length == 0 || CapabilityScan.DefinitelyHopeless(candidates, model, requireHealthy: !catalogName);
    }

    private static bool CanForwardExactModel(EngineRuntime engine, string model) =>
        string.Equals(engine.CanonicalModel(model) ?? model, model, StringComparison.OrdinalIgnoreCase);
}
