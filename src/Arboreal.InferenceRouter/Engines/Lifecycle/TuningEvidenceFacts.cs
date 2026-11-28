namespace Arboreal.InferenceRouter;

internal sealed class TuneFact<T>
{
    public required string Kind { get; init; }
    public T? Value { get; init; }

    internal bool IsValid(Func<T, bool> valid) => Kind switch
    {
        "known" => Value is { } value && valid(value),
        "unknown" => Value is null,
        _ => false,
    };

    internal bool IsValid() => IsValid(static _ => true);
}

internal sealed class TuneLimit<T>
{
    public required string Kind { get; init; }
    public T? Value { get; init; }

    internal bool IsValid(Func<T, bool> valid) => Kind switch
    {
        "finite" => Value is { } value && valid(value),
        "unknown" or "unlimited" => Value is null,
        _ => false,
    };
}

internal sealed class TuneHardware
{
    public required TuneFact<long?> PhysicalRamBytes { get; init; }
    public required TuneFact<long?> PhysicalSwapBytes { get; init; }
    public required TuneLimit<long?> RamLimitBytes { get; init; }
    public required TuneLimit<long?> RamPlusSwapLimitBytes { get; init; }
    public required TuneLimit<long?> SwapOnlyLimitBytes { get; init; }
    public required TuneFact<string> LimitSource { get; init; }
    public required TuneFact<string> CpuModel { get; init; }
    public required TuneFact<string> CpuAffinitySha256 { get; init; }
    public required TuneLimit<TuneCpuQuota> CpuQuota { get; init; }
    public required TuneFact<TuneGpu[]> Gpus { get; init; }
    public required TuneFact<string> Os { get; init; }
    public required TuneFact<string> Driver { get; init; }
    public required TuneFact<string> Power { get; init; }
    public required TuneFact<string> Thermals { get; init; }
    public required TuneFact<string> Background { get; init; }

    internal bool IsValid() =>
        PhysicalRamBytes.IsValid(static value => value > 0) && PhysicalSwapBytes.IsValid() &&
        RamLimitBytes.IsValid(static _ => true) && RamPlusSwapLimitBytes.IsValid(static _ => true) &&
        SwapOnlyLimitBytes.IsValid(static _ => true) && LimitSource.IsValid() && CpuModel.IsValid() &&
        CpuAffinitySha256.IsValid(TuningEvidenceFacts.IsDigest) &&
        CpuQuota.IsValid(static quota => quota is { QuotaUs: > 0, PeriodUs: > 0 }) &&
        Gpus.IsValid(ValidGpus) && Os.IsValid() && Driver.IsValid() && Power.IsValid() &&
        Thermals.IsValid() && Background.IsValid();

    private static bool ValidGpus(TuneGpu[] gpus)
    {
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var gpu in gpus)
        {
            if (!ids.Add(gpu.Id) || !gpu.VramBytes.IsValid(static value => value > 0))
                return false;
        }
        return true;
    }
}

internal sealed class TuneCpuQuota
{
    public required long QuotaUs { get; init; }
    public required long PeriodUs { get; init; }
}

internal sealed class TuneGpu
{
    public required string Id { get; init; }
    public required TuneFact<long?> VramBytes { get; init; }
}

internal sealed record TuneTarget
{
    public required TuneFact<string> Model { get; init; }
    public required TuneFact<string> Tier { get; init; }
    public required TuneFact<string> Quantization { get; init; }
    public required TuneFact<string> RuntimeBuild { get; init; }
    public required TuneFact<string> WeightsSha256 { get; init; }
    public required TuneFact<string> ExecutableSha256 { get; init; }
    public required TuneFact<string> TokenizerSha256 { get; init; }
    public required TuneFact<string> TemplateSha256 { get; init; }
    public required TuneFact<string> RecipeSha256 { get; init; }
    public required TuneFact<string> SharedSettingsSha256 { get; init; }
    public required TuneFact<string> CachePolicySha256 { get; init; }
    public required TuneFact<string> DeadlinePolicySha256 { get; init; }
    public required TuneFact<string> AdapterSha256 { get; init; }
    public required TuneFact<long?> NominalContext { get; init; }
    public required TuneFact<long?> ObservedContext { get; init; }
    public required TuneFact<long?> UsableContext { get; init; }
    public required TuneFact<int?> ConfiguredSlots { get; init; }
    public required TuneFact<int?> ObservedSlots { get; init; }

    internal bool IsValid() =>
        Model.IsValid() && Tier.IsValid() && Quantization.IsValid() && RuntimeBuild.IsValid() &&
        WeightsSha256.IsValid(TuningEvidenceFacts.IsDigest) && ExecutableSha256.IsValid(TuningEvidenceFacts.IsDigest) &&
        TokenizerSha256.IsValid(TuningEvidenceFacts.IsDigest) && TemplateSha256.IsValid(TuningEvidenceFacts.IsDigest) &&
        RecipeSha256.IsValid(TuningEvidenceFacts.IsDigest) && SharedSettingsSha256.IsValid(TuningEvidenceFacts.IsDigest) &&
        CachePolicySha256.IsValid(TuningEvidenceFacts.IsDigest) && DeadlinePolicySha256.IsValid(TuningEvidenceFacts.IsDigest) &&
        AdapterSha256.IsValid(TuningEvidenceFacts.IsDigest) &&
        NominalContext.IsValid(static value => value > 0) &&
        ObservedContext.IsValid(static value => value > 0) &&
        UsableContext.IsValid(static value => value > 0) &&
        !(UsableContext.Value > ObservedContext.Value) &&
        ConfiguredSlots.IsValid(static value => value > 0) && ObservedSlots.IsValid();
}

internal static class TuningEvidenceFacts
{
    internal static bool IsDigest(string value) => value is { Length: 64 } &&
        value.All(static ch => ch is >= '0' and <= '9' or >= 'a' and <= 'f');
}
