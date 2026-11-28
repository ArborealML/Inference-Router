using System.Text.Json.Serialization;

namespace Arboreal.InferenceRouter.Cli;

// The collector observes admitted occupancy during the wave and can attest it after all exchanges
// drain. Entries name the exact owned requests present at one instant, independent of task start.
internal interface ITuneProgressiveResident : ITuneResident
{
    ValueTask<TuneWaveWitness?> ObserveWaveAsync(Guid challenge, IReadOnlyList<Guid> requests,
        CancellationToken cancellationToken);
}

internal sealed record TuneWaveWitness(TuneWitness Idle, Guid[]? OverlappedRequests,
    TuneNativeSample[] Samples, TuneRunResources? Resources = null,
    long? LoadMicroseconds = null, string? CacheCondition = null);

internal sealed record TuneRunResources(long? DiskReadBytes, long? PageFaults, long? PeakMemoryBytes, long? PeakGpuMemoryBytes)
{
    internal bool Valid => DiskReadBytes is not < 0 && PageFaults is not < 0 && PeakMemoryBytes is not < 0 && PeakGpuMemoryBytes is not < 0;
    internal static TuneRunResources Unavailable { get; } = new(null, null, null, null);
}

internal sealed record TuneProgressiveHost(int SchemaVersion, string Kind, TuneSearchFloors Floors, TuneRecipeEnrollment[] Recipes)
{
    internal bool Valid => SchemaVersion == 1 && Kind == "air_tune_progressive_host" && Floors is { Valid: true } &&
        Recipes is { Length: > 0 and <= AirTuneProgressive.MaxRecipes } &&
        Recipes.All(static row => row is not null && row.Profile is { } profile && AirTuneTextGenerator.IsIdentity(profile) &&
            row.RecipeSha256 is { } digest && AirTuneRecord.IsDigest(digest)) &&
        Recipes.Select(static row => row.RecipeSha256).Distinct(StringComparer.Ordinal).Count() == Recipes.Length &&
        Recipes.Select(static row => row.Profile).Distinct(StringComparer.Ordinal).Count() == Recipes.Length;
}

internal sealed record TuneRecipeEnrollment(string Profile, string RecipeSha256);

internal sealed record TuneSearchFloors(decimal MinimumOutputTokensPerSecond, int MaximumP95TtftMs)
{
    internal bool Valid => MinimumOutputTokensPerSecond is > 0 and <= 1_000_000_000 &&
        MaximumP95TtftMs is > 0 and <= 600_000;
}

internal sealed record TuneProgressiveEvidence(string RunId, string Engine, string Model, string Seed,
    int OperatorCap, bool Exhaustive, TuneSearchFloors Floors, TuneSearchTier[] Tiers,
    TuneFrozenRequest[] Workload, string CorpusSha256)
{
    public string Kind { get; } = "air_tune_progressive_run";
    public int SchemaVersion { get; } = 1;
    public string Objective { get; } = "matched-work-median-aggregate-output-v1";
    public string WorkloadPolicy { get; } = "matched-grid-256-record-v1";
    public string Generator { get; } = AirTuneTextGenerator.Id;
    public string GeneratorSha256 { get; } = AirTuneTextGenerator.DefinitionSha256;
    public int OutputAllowance { get; } = AirTuneProgressive.OutputAllowance;
    public int RateDecimalPlaces { get; } = AirTuneProgressive.RateDecimalPlaces;
    public string[] SweptFields { get; } = ["nominal_context", "physical_lanes", "exact_recipe", "occupied_concurrency"];
    public string NearWindowStress { get; } = "separate_singleton_run";
    public string LongDecode { get; } = "untested";
    [JsonPropertyName("singleton_262144_ttft")]
    public string Singleton262144Ttft { get; } = "untested";
    public string Status { get; set; } = "refused";
    public string? Reason { get; set; }
    public TuneSearchWinner? Recommendation { get; set; }
}

internal sealed record TuneFrozenRequest(WorkloadRequest Coordinate, string BodySha256, string CorpusSha256);

internal sealed record TuneSearchTier(long NominalContext, TuneSearchRecipe[] Recipes)
{
    public string Status { get; set; } = "untested";
    public string? Reason { get; set; }
    public int? IncomingCap { get; set; }
    public TuneSearchWinner? Winner { get; set; }
}

internal sealed record TuneSearchRecipe(string Profile, string? RecipeSha256, int PhysicalLanes, TuneSearchPoint[] Points)
{
    public string Status { get; set; } = "untested";
    public string? Reason { get; set; }
    public int? TestedCap { get; set; }
    public long? AcquisitionTicks { get; set; }
    public TuneWitness? Resident { get; set; }
    public bool? LeaseReleased { get; set; }
    public TuneSearchWave? Warmup { get; set; }
    public int[]? RenderedCounts { get; set; }
}

internal sealed record TuneSearchPoint(int Occupancy)
{
    public string Status { get; set; } = "untested";
    public string? Reason { get; set; }
    public bool? Eligible { get; set; }
    public decimal? MedianOutputTokensPerSecond { get; set; }
    public long? P95TtftTicks { get; set; }
    public List<TuneSearchWave> Waves { get; } = [];
}

internal sealed record TuneSearchWave(int Wave, int RequestedOccupancy, string Status, string? Reason,
    bool SettlementProved, Guid[]? OverlappedRequests, long? FirstDispatchToLastTerminalTicks,
    decimal? OutputTokensPerSecond, TuneSampleEvidence[] Samples, TuneRunResources Resources,
    long? LoadMicroseconds, string? CacheCondition);

internal sealed record TuneSearchWinner(long NominalContext, string Profile, string RecipeSha256, int PhysicalLanes,
    int Occupancy, decimal MedianOutputTokensPerSecond, long P95TtftTicks);

[JsonSourceGenerationOptions(GenerationMode = JsonSourceGenerationMode.Metadata,
    PropertyNamingPolicy = JsonKnownNamingPolicy.SnakeCaseLower,
    UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
    AllowDuplicateProperties = false)]
[JsonSerializable(typeof(TuneProgressiveHost))]
[JsonSerializable(typeof(TuneProgressiveEvidence))]
internal sealed partial class AirTuneProgressiveJsonContext : JsonSerializerContext;
