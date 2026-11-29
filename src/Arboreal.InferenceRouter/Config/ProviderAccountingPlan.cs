using System.Collections.Frozen;
using System.Globalization;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using Tomlyn.Serialization;

namespace Arboreal.InferenceRouter;

public sealed class ProviderChargeDto
{
    [JsonPropertyName("source")][TomlPropertyName("source")] public string? Source { get; set; }
    [JsonPropertyName("name")][TomlPropertyName("name")] public string? Name { get; set; }
    [JsonPropertyName("unit")][TomlPropertyName("unit")] public string? Unit { get; set; }
    [JsonPropertyName("currency")][TomlPropertyName("currency")] public string? Currency { get; set; }
}

public sealed class ProviderAccountingDto
{
    [JsonPropertyName("charge")][TomlPropertyName("charge")] public ProviderChargeDto? Charge { get; set; }
    [JsonPropertyName("usage_prompt")][TomlPropertyName("usage_prompt")] public DirectChatScalarDto? Prompt { get; set; }
    [JsonPropertyName("usage_completion")][TomlPropertyName("usage_completion")] public DirectChatScalarDto? Completion { get; set; }
    [JsonPropertyName("usage_cache_read")][TomlPropertyName("usage_cache_read")] public DirectChatScalarDto? CacheRead { get; set; }
    [JsonPropertyName("model")][TomlPropertyName("model")] public Dictionary<string, ProviderTokenPricesDto>? Models { get; set; }
}

public sealed class ProviderTokenPricesDto
{
    [JsonPropertyName("rates_as_of_utc")][TomlPropertyName("rates_as_of_utc")] public string? RatesAsOf { get; set; }
    [JsonPropertyName("input_price_microusd_per_million")][TomlPropertyName("input_price_microusd_per_million")] public long? InputPrice { get; set; }
    [JsonPropertyName("output_price_microusd_per_million")][TomlPropertyName("output_price_microusd_per_million")] public long? OutputPrice { get; set; }
    [JsonPropertyName("cache_read_price_microusd_per_million")][TomlPropertyName("cache_read_price_microusd_per_million")] public long? CacheReadPrice { get; set; }
}

internal sealed record ProviderChargeMapping(DirectChatScalarSource Source, string Name, string Unit)
{
    internal static ProviderChargeMapping? Parse(ProviderChargeDto? input)
    {
        if (input is null) return null;
        var (source, name) = DirectChatScalar.ParseSource(input.Source, input.Name);
        if (input.Currency != "USD" || input.Unit is not ("usd" or "microusd"))
            throw new RouterConfigException("accounting charge requires USD and unit usd or microusd");
        return new(source, name, input.Unit);
    }
}

internal sealed record ProviderTokenPrices(long Input, long Output, long? CacheRead, DateTimeOffset? RatesAsOf = null);

internal sealed record ProviderAccountingPlan(ProviderChargeMapping? Charge, DirectChatScalar? Prompt,
    DirectChatScalar? Completion, DirectChatScalar? CacheRead, IReadOnlyDictionary<string, ProviderTokenPrices> Models)
{
    internal static ProviderAccountingPlan? Parse(ProviderAccountingDto? input)
    {
        if (input is null) return null;
        if ((input.Prompt is null) != (input.Completion is null) || input.Models is { Count: > 128 } ||
            input.Charge is null && input.Models is not { Count: > 0 })
            throw new RouterConfigException("invalid engine accounting declaration");

        var models = new Dictionary<string, ProviderTokenPrices>(StringComparer.OrdinalIgnoreCase);
        if (input.Models is { } rows)
        {
            foreach (var (model, price) in rows)
            {
                if (!DirectChatProvider.IsModel(model) || price is null || price.InputPrice is not >= 0 ||
                    price.OutputPrice is not >= 0 || price.CacheReadPrice is < 0 ||
                    !DateTimeOffset.TryParseExact(price.RatesAsOf, "yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture,
                        DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var timestamp) ||
                    !models.TryAdd(model, new(price.InputPrice.Value, price.OutputPrice.Value, price.CacheReadPrice, timestamp)))
                    throw new RouterConfigException("invalid model accounting tariff or rates timestamp");
            }
        }
        return new(ProviderChargeMapping.Parse(input.Charge), Tokens(input.Prompt), Tokens(input.Completion), Tokens(input.CacheRead),
            models.ToFrozenDictionary(StringComparer.Ordinal));

        static DirectChatScalar? Tokens(DirectChatScalarDto? scalar) => scalar is null ? null : DirectChatScalar.Parse(scalar, tokens: true);
    }

    internal static ProviderAccountingPlan FromDirectChat(DirectChatProvider provider) => new(provider.Response.Charge,
        provider.Response.Prompt, provider.Response.Completion, provider.Response.CacheRead,
        FrozenDictionary<string, ProviderTokenPrices>.Empty);

    internal static void CheckDeclaration(ConfigDeclaration declaration, string scope)
    {
        var context = ConfigJsonContext.Default;
        Check(declaration, context.ProviderAccountingDto);
        foreach (var field in new[] { "usage_prompt", "usage_completion", "usage_cache_read" })
            if (declaration.Fields!.TryGetValue(field, out var scalar)) Check(scalar, context.DirectChatScalarDto);
        if (declaration.Fields!.TryGetValue("charge", out var charge)) Check(charge, context.ProviderChargeDto);
        if (declaration.Fields!.TryGetValue("model", out var models))
        {
            if (models.Fields is not { } rows) throw new RouterConfigException($"{scope}.accounting.model requires model rows");
            foreach (var row in rows.Values) Check(row, context.ProviderTokenPricesDto);
        }

        void Check(ConfigDeclaration node, JsonTypeInfo type)
        {
            if (node.Fields is not { } fields || fields.Keys.Any(key => type.Properties.All(property => property.Name != key)))
                throw new RouterConfigException($"{scope}.accounting has an invalid field");
        }
    }
}
