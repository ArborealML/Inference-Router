using System.Globalization;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Arboreal.InferenceRouter;

/// <summary>Observations for one completed ticket. The spend journal remains the authority on settlement.</summary>
public sealed record TicketCostEvidence(string Attempt, string Route, string Kind)
{
    public string Currency { get; } = "USD";
    public string Unit { get; } = "microusd";
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public decimal? Amount { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public decimal? ProviderReported { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? ReportedSource { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public long? Estimated { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? EstimateSource { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public DateTimeOffset? RatesAsOf { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public long? PromptTokens { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public long? CompletionTokens { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public long? CachedPromptTokens { get; init; }
}

internal sealed class ProviderCostObservation
{
    // Keep amounts in the range that Pi can consume without losing integer microdollars.
    internal const long MaximumAmount = 9_007_199_254_740_991;
    private readonly ProviderAccountingPlan _plan;
    private Scalar _charge;
    private Scalar _prompt;
    private Scalar _completion;
    private Scalar _cached;
    private bool _sawDone;
    private bool _invalidStream;

    internal ProviderCostObservation(ProviderAccountingPlan plan, HttpResponseHeaders headers)
    {
        _plan = plan;
        _charge = plan.Charge is { Source: DirectChatScalarSource.Header } mapping
            ? ReadHeader(headers, mapping.Name, mapping.Unit) : default;
        _prompt = ReadUsageHeader(headers, plan.Prompt);
        _completion = ReadUsageHeader(headers, plan.Completion);
        _cached = ReadUsageHeader(headers, plan.CacheRead);
    }

    // Billing is opt-in on ordinary routes. Avoid allocating a document for their streamed deltas.
    internal SseBlockDecision ObserveBlock(ReadOnlySpan<byte> data, bool _)
    {
        if (data.IsEmpty) return SseBlockDecision.Allow;
        if (_sawDone)
        {
            _invalidStream = true;
            return SseBlockDecision.Allow;
        }
        if (data.SequenceEqual("[DONE]"u8))
        {
            _sawDone = true;
            return SseBlockDecision.Allow;
        }
        try
        {
            var reader = new Utf8JsonReader(data, new JsonReaderOptions { MaxDepth = 32 });
            if (MayCarryTerminalEvidence(ref reader))
            {
                reader = new Utf8JsonReader(data, new JsonReaderOptions { MaxDepth = 32 });
                using var document = JsonDocument.ParseValue(ref reader);
                Observe(document.RootElement);
            }
        }
        catch (JsonException)
        {
            // The regular relay and its stream observer own malformed-frame handling.
        }
        return SseBlockDecision.Allow;
    }

    private static bool MayCarryTerminalEvidence(ref Utf8JsonReader reader)
    {
        if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject) return false;
        while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
        {
            var choices = reader.ValueTextEquals("choices"u8);
            if (!reader.Read()) return false;
            if (choices) return reader.TokenType == JsonTokenType.StartArray && reader.Read() &&
                (reader.TokenType == JsonTokenType.EndArray || MayContainFinish(ref reader));
            reader.Skip();
        }
        return reader.TokenType == JsonTokenType.EndObject;
    }

    private static bool MayContainFinish(ref Utf8JsonReader reader)
    {
        while (reader.Read() && reader.CurrentDepth > 1)
        {
            if (reader.CurrentDepth != 3 || reader.TokenType != JsonTokenType.PropertyName ||
                !reader.ValueTextEquals("finish_reason"u8)) continue;
            if (reader.Read() && reader.TokenType == JsonTokenType.String) return true;
        }
        return false;
    }

    internal void Observe(JsonElement root, bool buffered = false)
    {
        if (root.ValueKind != JsonValueKind.Object || !buffered && !IsTerminalFrame(root)) return;
        if (_plan.Charge is { Source: DirectChatScalarSource.Json } mapping)
            _charge = _charge.Combine(ReadJson(root, mapping.Name, mapping.Unit));
        _prompt = _prompt.Combine(ReadUsage(root, _plan.Prompt, "usage.prompt_tokens"));
        _completion = _completion.Combine(ReadUsage(root, _plan.Completion, "usage.completion_tokens"));
        _cached = _cached.Combine(ReadUsage(root, _plan.CacheRead, "usage.prompt_tokens_details.cached_tokens"));
    }

    internal TicketCostEvidence Complete(string attempt, string route, string? verifiedModel = null, ProviderTokenPrices? directChatPrices = null)
    {
        if (_invalidStream) return new(attempt, route, "invalid");
        var reported = _charge.Value;
        var prices = directChatPrices ?? (verifiedModel is null ? null : _plan.Models.GetValueOrDefault(verifiedModel));
        var estimated = prices is null ? null : Estimate(prices);
        var providerReported = reported is not null;
        return new(attempt, route, _charge.Invalid ? "invalid" : providerReported ? "provider_reported" :
            estimated is not null ? "estimate" : "unknown")
        {
            Amount = _charge.Invalid ? null : reported ?? estimated,
            ProviderReported = reported,
            Estimated = estimated,
            EstimateSource = estimated is not null ? "configured_provider_rates" : null,
            RatesAsOf = estimated is not null ? prices?.RatesAsOf : null,
            PromptTokens = (long?)_prompt.Value,
            CompletionTokens = (long?)_completion.Value,
            CachedPromptTokens = (long?)_cached.Value,
            ReportedSource = providerReported && _plan.Charge is { } mapping
                ? (mapping.Source == DirectChatScalarSource.Header ? "header" : "json")
                : null,
        };
    }

    private long? Estimate(ProviderTokenPrices prices)
    {
        if (_prompt.Value is not { } prompt || _completion.Value is not { } completion || _cached.Invalid)
            return null;
        var (input, output, cachePrice, _) = prices;
        var cached = _cached.Value;
        if ((cached is null && cachePrice != input) || cached > prompt || (cached > 0 && cachePrice is null)) return null;
        var cacheTokens = (ulong)(cached ?? 0);
        var weighted = (UInt128)((ulong)prompt - cacheTokens) * (ulong)input +
            (UInt128)(ulong)completion * (ulong)output +
            (UInt128)cacheTokens * (ulong)(cachePrice ?? 0);
        var rounded = (weighted + 999_999) / 1_000_000;
        return rounded <= MaximumAmount ? (long)rounded : null;
    }

    private static bool IsTerminalFrame(JsonElement root)
    {
        if (!root.TryGetProperty("choices", out var choices)) return true;
        return choices.ValueKind == JsonValueKind.Array && choices.EnumerateArray().All(static choice =>
            choice.ValueKind == JsonValueKind.Object && choice.TryGetProperty("finish_reason", out var finish) &&
            finish.ValueKind == JsonValueKind.String);
    }

    private static Scalar ReadUsageHeader(HttpResponseHeaders headers, DirectChatScalar? scalar) =>
        scalar is { Source: DirectChatScalarSource.Header } ? ReadHeader(headers, scalar.Name, "tokens") : default;

    private static Scalar ReadUsage(JsonElement root, DirectChatScalar? mapping, string standardPath) => mapping switch
    {
        { Source: DirectChatScalarSource.Header } => default,
        { Name: var path } => ReadJson(root, path, "tokens"),
        _ => ReadJson(root, standardPath, "tokens"),
    };

    private static Scalar ReadHeader(HttpResponseHeaders headers, string name, string unit) =>
        headers.NonValidated.TryGetValues(name, out var values) ? ParseNumber(DirectChatMetrics.Single(values), unit) : default;

    private static Scalar ReadJson(JsonElement root, string path, string unit)
    {
        var segments = path.AsSpan();
        foreach (var range in segments.Split('.'))
        {
            if (root.ValueKind == JsonValueKind.Null) return default;
            if (root.ValueKind != JsonValueKind.Object) return Scalar.Malformed;
            var property = default(JsonElement);
            foreach (var field in root.EnumerateObject())
            {
                if (!field.NameEquals(segments[range])) continue;
                if (property.ValueKind != JsonValueKind.Undefined) return Scalar.Malformed;
                property = field.Value;
            }
            if (property.ValueKind == JsonValueKind.Undefined) return default;
            root = property;
        }
        if (unit == "tokens")
            return root.ValueKind == JsonValueKind.Number && root.TryGetInt64(out var tokens) && tokens >= 0
                ? new(tokens) : Scalar.Malformed;
        return root.ValueKind == JsonValueKind.Number ? ParseNumber(root.GetRawText(), unit) : Scalar.Malformed;
    }

    private static Scalar ParseNumber(string? text, string unit)
    {
        var span = text.AsSpan();
        if (unit == "tokens")
            return long.TryParse(span, NumberStyles.None, CultureInfo.InvariantCulture, out var tokens) && tokens >= 0
                ? new(tokens) : Scalar.Malformed;
        // Disallow signs, exponents, locale-specific forms and precision that decimal would round.
        if (span.IsEmpty || span.Length > 24 || !char.IsAsciiDigit(span[0]) || !char.IsAsciiDigit(span[^1]) ||
            !decimal.TryParse(span, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var amount))
            return Scalar.Malformed;
        var scale = unit == "usd" ? 1_000_000m : 1m;
        return amount <= MaximumAmount / scale ? new(amount * scale) : Scalar.Malformed;
    }

    private readonly record struct Scalar(decimal? Value, bool Invalid = false)
    {
        internal static Scalar Malformed { get; } = new(null, true);
        internal Scalar Combine(Scalar next) => Invalid || next.Invalid || Value is not null && next.Value is not null && Value != next.Value
            ? Malformed : next.Value is not null ? next : this;
    }
}
