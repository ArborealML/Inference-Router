using System.Globalization;

namespace Arboreal.InferenceRouter;

public sealed partial class EngineRuntime
{
    private readonly (AdmissionConcurrency Store, string Host)? _concurrency;

    internal string? ConcurrencyHost => _concurrency?.Host;

    internal int? DesiredConcurrency(string model) => _concurrency is { } concurrency
        ? concurrency.Store.Desired(new(concurrency.Host, Name, model)) : null;

    internal bool NeedsConcurrencyRetirementProof(EngineCapability cap, string model) =>
        _def.LifecycleGroup is not null && (cap.NativeWatch is null or { ReusedWithoutIdleProof: true }) &&
        _concurrency is { } concurrency && concurrency.Store.WasRememberedAtStartup(new(concurrency.Host, Name, model));

    internal AdmissionConcurrencyScope? ReadConcurrencyScope(EngineCapability cap)
    {
        if (cap.Serving is { TotalSlots: > 0, ContextWindow: > 0, Model: { } model } &&
            ReadConcurrencyIdentity(cap) is { } identity && identity.Model == model) return identity;
        return null;
    }

    private AdmissionConcurrencyScope? ReadConcurrencyIdentity(EngineCapability cap)
    {
        if (_concurrency is not { } concurrency ||
            !cap.Healthy || cap.SwitchingToward is not null || cap.ModelRoster.Count != 1 ||
            cap.NativeWatch is { Health: not NativeLaunchHealth.Eligible } ||
            UsesVllmArgv && cap.NativeWatch?.ServingProcess is null ||
            (cap.Serving.Model ?? CanonicalModel(cap.ModelRoster[0])) is not { } model ||
            !string.Equals(cap.ModelRoster[0], model, StringComparison.OrdinalIgnoreCase))
            return null;

        return new(concurrency.Host, Name, model);
    }

    internal string ConcurrencyTag(EngineCapability cap, long generation, long revision) =>
        string.Create(CultureInfo.InvariantCulture, $"\"concurrency-{_runtimeEpoch:N}-{generation}-{cap.Version}-{revision}\"");

    private int EffectiveSlotLimit(EngineCapability cap)
    {
        var ordinary = OrdinarySlotLimit(cap);
        if (_concurrency is not { Store.HasTargets: true } concurrency || !cap.Healthy || cap.SwitchingToward is not null)
            return ordinary;
        if (ReadConcurrencyIdentity(cap) is { } scope)
            return Math.Min(ordinary, concurrency.Store.Desired(scope) ?? int.MaxValue);
        // Ambiguous serving identity cannot turn a remembered limit into ordinary warm capacity.
        return concurrency.Store.CouldApplyTo(concurrency.Host, Name, cap.ModelRoster) ? 0 : ordinary;
    }

    internal ServingProfile? FindConcurrencyProfile(string model, long window, long floor, int physical, int desired,
        out bool ambiguous)
    {
        ambiguous = false;
        if (desired <= physical || _lifecycle?.NativeProvider is null) return null;
        ServingProfile? selected = null;
        foreach (var profile in ProfilesForModel(model))
        {
            if (profile.MaxContext < floor || profile.MaxContext > window || profile.MaxSlots <= physical ||
                !SupportsNamedProfile(model, profile))
                continue;
            if (selected is not null && profile.MaxSlots == selected.MaxSlots)
            {
                if (profile.MaxContext <= selected.MaxContext)
                {
                    ambiguous |= profile.MaxContext == selected.MaxContext;
                    continue;
                }
            }
            if (selected is not null && (selected.MaxSlots >= desired
                ? profile.MaxSlots < desired || profile.MaxSlots > selected.MaxSlots
                : profile.MaxSlots < selected.MaxSlots)) continue;
            selected = profile;
            ambiguous = false;
        }
        return ambiguous ? null : selected;
    }

    internal bool HasConfiguredConcurrencyResident(EngineCapability cap, string model) =>
        _lifecycle?.NativeProvider is not null &&
        cap.NativeWatch is { Health: NativeLaunchHealth.Eligible, Baseline: not null } watch && watch.Launch.Model == model &&
        GetProfile(model, watch.Launch.Profile) is { } profile && cap.Serving.MatchesExactly(model, profile);

    internal bool CanExpandConcurrency(string model, long window, int physical)
    {
        if (_lifecycle?.NativeProvider is null) return false;
        foreach (var profile in ProfilesForModel(model))
            if (profile.MaxSlots > physical && profile.MaxContext <= window && SupportsNamedProfile(model, profile))
                return true;
        return false;
    }
}
