using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Arboreal.InferenceRouter.Cli;

internal sealed class AirTuneRecord
{
    internal const int MaxBytes = 65_536;
    private const int MaxDepth = 10;
    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    public required int SchemaVersion { get; init; }
    public required string RunId { get; init; }
    public required TuneFact<string> InstanceId { get; init; }
    public required TuneHardware Hardware { get; init; }
    public required TuneTarget Target { get; init; }
    public required TuneWorkload Workload { get; init; }
    public required int Cap { get; init; }
    public required TuneLevel[] Levels { get; init; }

    [JsonIgnore]
    internal JsonElement Evidence { get; private set; }

    internal static AirTuneRecord? Parse(ReadOnlyMemory<byte> bytes)
    {
        if (bytes.Length > MaxBytes || bytes.Span is [0xef, 0xbb, 0xbf, ..])
            return null;

        try
        {
            _ = StrictUtf8.GetCharCount(bytes.Span);
            using var document = JsonDocument.Parse(bytes, new JsonDocumentOptions
            {
                MaxDepth = MaxDepth,
                AllowDuplicateProperties = false,
            });
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !ValidTokens(root))
                return null;

            var record = root.Deserialize(AirTuneJsonContext.Default.AirTuneRecord);
            if (record is null || !record.IsValid())
                return null;

            record.Evidence = root.Clone();
            return record;
        }
        catch (Exception error) when (error is JsonException or DecoderFallbackException or InvalidOperationException)
        {
            return null;
        }
    }

    private bool IsValid()
    {
        if (SchemaVersion != 1 || !IsHex(RunId, 32) || !InstanceId.IsValid(value => IsHex(value, 32)) ||
            !Hardware.IsValid() || !Target.IsValid() || !Workload.IsValid() ||
            Cap is < 1 or > 8 || Levels.Length != Cap ||
            Target.ConfiguredSlots.Value is int configured && Cap > configured ||
            Target.ObservedSlots.Value is int observed && observed > 0 && Cap > observed)
        {
            return false;
        }

        var previousDidNotPass = false;
        for (var index = 0; index < Levels.Length; index++)
        {
            var level = Levels[index];
            if (level.Concurrency != index + 1 || !level.IsValid() ||
                (previousDidNotPass || Target.ObservedSlots.Value == 0) && level.Status != "untested" ||
                level.Reason == "prior_level_did_not_pass" && (!previousDidNotPass || level.Status != "untested"))
            {
                return false;
            }

            previousDidNotPass = level.Status != "passed";
        }

        return true;
    }

    // Generated metadata owns object member names and required members. This pass also
    // checks decoded strings, absent-vs-null semantics, and the raw numeric grammar.
    internal static bool ValidTokens(JsonElement element, bool rates = false)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                foreach (var property in element.EnumerateObject())
                {
                    if (property.Name.Length > 128 ||
                        !ValidTokens(property.Value, property.NameEquals("wave_output_tokens_per_second")))
                    {
                        return false;
                    }
                }
                return true;
            case JsonValueKind.Array:
                if (element.GetArrayLength() > 16)
                    return false;
                foreach (var value in element.EnumerateArray())
                {
                    if (!ValidTokens(value, rates))
                        return false;
                }
                return true;
            case JsonValueKind.String:
                return IsToken(element.GetString()!);
            case JsonValueKind.Number:
                return ValidNumber(element.GetRawText(), rates);
            default:
                return false;
        }
    }

    private static bool ValidNumber(string raw, bool rate)
    {
        var integral = raw.AsSpan();
        if (rate)
        {
            var point = integral.IndexOf('.');
            if (point >= 0)
            {
                var fractional = integral[(point + 1)..];
                if (fractional.Length is < 1 or > 9 || !IsDigits(fractional))
                    return false;
                integral = integral[..point];
            }
        }

        return integral.Length >= 1 && integral.Length <= (rate ? 9 : 19) && IsDigits(integral);
    }

    private static bool IsDigits(ReadOnlySpan<char> value)
    {
        foreach (var c in value)
        {
            if (!char.IsAsciiDigit(c))
                return false;
        }
        return true;
    }

    private static bool IsToken(string value)
    {
        if (value.Length is < 1 or > 128 || !char.IsAsciiLetterOrDigit(value[0]))
            return false;
        foreach (var c in value)
        {
            if (!char.IsAsciiLetterOrDigit(c) && c is not ('.' or '_' or ':' or '@' or '/' or '+' or '-'))
                return false;
        }
        return true;
    }

    private static bool IsHex(string value, int length)
    {
        if (value.Length != length)
            return false;
        foreach (var c in value)
        {
            if (!char.IsAsciiDigit(c) && c is not (>= 'a' and <= 'f'))
                return false;
        }
        return true;
    }

    internal static bool IsDigest(string value) => TuningEvidenceFacts.IsDigest(value);
    internal static bool IsRedactedId(string value) => IsHex(value, 32);
}

internal sealed class TuneWorkload
{
    public required string Id { get; init; }
    public required TuneFact<string> Generator { get; init; }
    public required TuneFact<string> GeneratorSha256 { get; init; }
    public required TuneFact<string> Seed { get; init; }
    public required TuneFact<string> WarmupCorpusSha256 { get; init; }
    public required TuneFact<string> WarmupBodySha256 { get; init; }

    internal bool IsValid() =>
        Id == "near-window-text-v1" && Generator.IsValid() && GeneratorSha256.IsValid(AirTuneRecord.IsDigest) &&
        Seed.IsValid(AirTuneRecord.IsDigest) && WarmupCorpusSha256.IsValid(AirTuneRecord.IsDigest) &&
        WarmupBodySha256.IsValid(AirTuneRecord.IsDigest);
}

internal sealed class TuneLevel
{
    public required int Concurrency { get; init; }
    public required string Status { get; init; }
    public required TuneFact<string> CorpusSha256 { get; init; }
    public required TuneFact<string> BodySha256 { get; init; }
    public decimal[]? WaveOutputTokensPerSecond { get; init; }
    public string? Reason { get; init; }

    internal bool IsValid()
    {
        if (!CorpusSha256.IsValid(AirTuneRecord.IsDigest) || !BodySha256.IsValid(AirTuneRecord.IsDigest))
            return false;
        if (Status == "passed")
            return Reason is null && WaveOutputTokensPerSecond is [> 0, > 0, > 0];

        return Status is "failed" or "inconclusive" or "untested" &&
            Reason is "preflight_refusal" or "prior_level_did_not_pass" or "budget_exhausted" or
                "workload_failure" or "insufficient_evidence" or "other" &&
            WaveOutputTokensPerSecond is null &&
            (Status != "untested" || CorpusSha256.Kind == "unknown" && BodySha256.Kind == "unknown");
    }

    internal decimal? Median()
    {
        if (WaveOutputTokensPerSecond is not [var a, var b, var c])
            return null;

        return Math.Max(Math.Min(a, b), Math.Min(Math.Max(a, b), c));
    }
}

[JsonSourceGenerationOptions(
    GenerationMode = JsonSourceGenerationMode.Metadata,
    PropertyNamingPolicy = JsonKnownNamingPolicy.SnakeCaseLower,
    UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
    AllowDuplicateProperties = false)]
[JsonSerializable(typeof(AirTuneRecord))]
internal sealed partial class AirTuneJsonContext : JsonSerializerContext;
