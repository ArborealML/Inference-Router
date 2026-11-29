using System.Text.Json.Serialization;

namespace Arboreal.InferenceRouter;

public sealed record HostInventoryRow(string Kind, string Provenance, string Id, string Name, string? Locality, string[] Engines)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public HostLinkObservation[]? ManagerLinks { get; init; }
}

public sealed record HostLinkObservation(string State, DateTimeOffset ObservedAt);

internal sealed record HostInventoryHint(string Kind, string Id, string Name, string? Locality)
{
    internal static HostInventoryHint? Parse(EngineInventoryDto? hint)
    {
        if (hint is null) return null;
        if (hint.Kind is not ("machine" or "provider") || !OwnedPrivatePolicy.IsIdentifier(hint.Id) ||
            !ExecutionHostEnrollment.ValidName(hint.Name) || !ExecutionHostEnrollment.ValidLocality(hint.Locality) ||
            hint.Kind == "provider" && hint.Locality is not null)
            throw new RouterConfigException("engine inventory requires a machine or provider kind, ID, and valid display metadata");
        return new(hint.Kind, hint.Id!, hint.Name ?? hint.Id!, hint.Locality);
    }

    internal static void ValidateGroups(IEnumerable<EngineDefinition> engines)
    {
        var groups = new Dictionary<(string Kind, string Id), HostInventoryHint>();
        foreach (var engine in engines)
            if (engine.Inventory is { } hint && !groups.TryAdd((hint.Kind, hint.Id), hint) && groups[(hint.Kind, hint.Id)] != hint)
                throw new RouterConfigException("engine inventory declarations for one ID must agree on name and locality");
    }
}

// A trusted composition can assert a physical execution identity per registered
// engine. Manager/partition IDs establish control authority, not co-location.
internal sealed record ExecutionHostEnrollment(string Id, string? Name = null, string? Locality = null)
{
    internal bool IsValid() => OwnedPrivatePolicy.IsIdentifier(Id) && ValidName(Name) && ValidLocality(Locality);

    internal static bool ValidLocality(string? locality) => locality is null or "local" or "remote";

    internal static bool ValidName(string? name) => name is null ||
        name.Length is >= 1 and <= WireText.IdentifierChars && !string.IsNullOrWhiteSpace(name) && !name.Any(char.IsControl);
}

public sealed partial class RouterCore
{
    private HostInventoryRow[] ReadHostInventory(ConfigurationGeneration generation)
    {
        var entries = generation.Engines.Values.Select(engine =>
        {
            var identity = ReadHostIdentity(generation, engine);
            return (Identity: identity, Engine: engine.Name, Link: _hostManager?.ReadHostLink(engine.Name));
        });
        return [.. entries.GroupBy(static entry => entry.Identity)
            .Select(static group =>
            {
                var identity = group.Key;
                var links = group.Select(static entry => entry.Link).OfType<HostManagerLink>()
                    .DistinctBy(static link => link.Manager).Select(static link => link.Observation).ToArray();
                return new HostInventoryRow(identity.Kind, identity.Provenance, identity.Id, identity.Name, identity.Locality,
                    [.. group.Select(static entry => entry.Engine).Order(StringComparer.Ordinal)])
                {
                    ManagerLinks = links.Length == 0 ? null : links,
                };
            })
            .OrderBy(static entry => entry.Kind, StringComparer.Ordinal)
            .ThenBy(static entry => entry.Name, StringComparer.Ordinal)
            .ThenBy(static entry => entry.Provenance, StringComparer.Ordinal)
            .ThenBy(static entry => entry.Id, StringComparer.Ordinal)];
    }

    private HostInventoryIdentity ReadHostIdentity(ConfigurationGeneration generation, EngineRuntime engine)
    {
        if (engine.DirectChat is { } declared)
            return new("provider", "provider-declaration", declared.Name, declared.Name, null);
        if (_hostManager?.ReadExecutionHost(engine.Name) is { } enrolled)
            return new("machine", "enrollment", enrolled.Id, enrolled.Name ?? enrolled.Id, enrolled.Locality);
        if (_hostManager?.ProvesLocalExecution(engine.Name) == true)
            return new("machine", "local-execution", "router", "Router host", "local");
        if (generation.Settings.Engines.GetValueOrDefault(engine.Name)?.Inventory is { } hint)
            return new(hint.Kind, "configured-hint", hint.Id, hint.Name, hint.Locality);
        return new("unassigned", "unassigned", engine.Name, WireText.Ident(engine.Name), null);
    }

    private sealed record HostInventoryIdentity(string Kind, string Provenance, string Id, string Name, string? Locality);
}
