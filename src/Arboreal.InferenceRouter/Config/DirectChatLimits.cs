using System.Text.Json.Serialization;
using Tomlyn.Serialization;

namespace Arboreal.InferenceRouter;

public sealed class DirectChatLimitsDto
{
    [JsonPropertyName("provider_scope")][TomlPropertyName("provider_scope")] public string? ProviderScope { get; set; }
    [JsonPropertyName("key_scope")][TomlPropertyName("key_scope")] public string? KeyScope { get; set; }
    [JsonPropertyName("provider_limit")][TomlPropertyName("provider_limit")] public int? ProviderLimit { get; set; }
    [JsonPropertyName("account_limit")][TomlPropertyName("account_limit")] public int? AccountLimit { get; set; }
    [JsonPropertyName("model_limit")][TomlPropertyName("model_limit")] public int? ModelLimit { get; set; }
    [JsonPropertyName("key_limit")][TomlPropertyName("key_limit")] public int? KeyLimit { get; set; }
    [JsonPropertyName("rate_scope")][TomlPropertyName("rate_scope")] public string? RateScope { get; set; }
    [JsonPropertyName("requests_per_window")][TomlPropertyName("requests_per_window")] public int? RequestsPerWindow { get; set; }
    [JsonPropertyName("window_ms")][TomlPropertyName("window_ms")] public int? WindowMs { get; set; }
    [JsonPropertyName("remaining_after_attempt_header")][TomlPropertyName("remaining_after_attempt_header")]
    public string? RemainingAfterAttemptHeader { get; set; }
    [JsonPropertyName("missing_retry_ms")][TomlPropertyName("missing_retry_ms")] public int? MissingRetryMs { get; set; }
    [JsonPropertyName("preference")][TomlPropertyName("preference")] public int? Preference { get; set; }
}

internal enum CommercialScopeKind { Provider, Account, Model, Key }

internal sealed record DirectChatLimits(string? ProviderScope, string? KeyScope, int? ProviderLimit, int? AccountLimit,
    int? ModelLimit, int? KeyLimit, CommercialScopeKind RateScope, int? RequestsPerWindow, TimeSpan RateWindow,
    string? RemainingAfterAttemptHeader, TimeSpan MissingRetry, int Preference)
{
    internal const int DefaultProviderLimit = 64;
    internal static readonly DirectChatLimits Default = new(null, null, null, null, null, null,
        CommercialScopeKind.Account, null, TimeSpan.Zero, null, TimeSpan.FromSeconds(30), 0);

    internal static DirectChatLimits Parse(DirectChatLimitsDto? dto)
    {
        if (dto is null) return Default;
        if ((dto.ProviderScope is not null && !OwnedPrivatePolicy.IsIdentifier(dto.ProviderScope)) ||
            (dto.KeyScope is not null && !OwnedPrivatePolicy.IsIdentifier(dto.KeyScope)) ||
            dto.ProviderLimit is < 1 or > 4096 || dto.AccountLimit is < 1 or > 4096 ||
            dto.ModelLimit is < 1 or > 4096 || dto.KeyLimit is < 1 or > 4096 ||
            dto.RequestsPerWindow is < 1 or > 4096 || dto.WindowMs is < 1 or > 86_400_000 ||
            (dto.RequestsPerWindow is null) != (dto.WindowMs is null) || dto.MissingRetryMs is < 1 or > 86_400_000 ||
            dto.Preference is < -1000 or > 1000 || dto.RemainingAfterAttemptHeader is { } header &&
                (dto.RequestsPerWindow is null || !DirectChatProvider.IsField(header)))
            throw DirectChatProvider.Invalid();
        var scope = dto.RateScope switch
        {
            null or "account" => CommercialScopeKind.Account,
            "provider" => CommercialScopeKind.Provider,
            "model" => CommercialScopeKind.Model,
            "key" => CommercialScopeKind.Key,
            _ => throw DirectChatProvider.Invalid(),
        };
        return new(dto.ProviderScope, dto.KeyScope, dto.ProviderLimit, dto.AccountLimit, dto.ModelLimit, dto.KeyLimit,
            scope, dto.RequestsPerWindow, TimeSpan.FromMilliseconds(dto.WindowMs ?? 0), dto.RemainingAfterAttemptHeader,
            TimeSpan.FromMilliseconds(dto.MissingRetryMs ?? 30_000), dto.Preference ?? 0);
    }
}
