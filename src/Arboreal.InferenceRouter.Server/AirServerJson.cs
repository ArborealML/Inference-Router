using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using System.Text;
using System.IO.Pipelines;

namespace Arboreal.InferenceRouter.Server;

/// <summary>Server-side JSON source generation (Native AOT): events, stats, admin acks, errors.
/// Wire DTOs (OpenAI bodies/responses) are passed through as raw bytes — see ServerApp.</summary>
[JsonSourceGenerationOptions(GenerationMode = JsonSourceGenerationMode.Metadata)]
internal static partial class AirServerJson
{
    [JsonSerializable(typeof(ThreadPreviewSnapshot))]
    [JsonSerializable(typeof(RouterEvent))]
    [JsonSerializable(typeof(RouterStats))]
    [JsonSerializable(typeof(ScopedRouterStats))]
    [JsonSerializable(typeof(OwnedSensitivityOutcome))]
    [JsonSerializable(typeof(OwnedLoweringIntent))]
    [JsonSerializable(typeof(OwnedRootBinding))]
    [JsonSerializable(typeof(TicketSnapshot))]
    [JsonSerializable(typeof(SwitchAck))]
    [JsonSerializable(typeof(SwitchOperationSnapshot))]
    [JsonSerializable(typeof(CatalogSnapshot))]
    [JsonSerializable(typeof(ReloadAck))]
    [JsonSerializable(typeof(AdmissionConcurrencySnapshot))]
    [JsonSerializable(typeof(ErrorBody))]
    [JsonSerializable(typeof(string))]
    internal sealed partial class AirServerContext : JsonSerializerContext;
}

internal sealed record CatalogSnapshot(string Instance, long Generation, string DefaultModel, CatalogEngine[] Engines);
internal sealed record CatalogEngine(string Name, CatalogModel[] Models);
internal sealed record CatalogModel(string Id, string[] Aliases, string? DefaultProfile, IReadOnlyList<ServingProfile> Profiles,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? ContextProtocol = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] long? ObservedContextWindow = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] long? ConfiguredContextWindow = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string[]? LogicalSelectors = null);

internal sealed record ReloadAck(long Generation);

/// <summary>AOT-safe JSON write helpers over the source-generated context.</summary>
internal static class AirJson
{
    public static byte[] ToBytes<T>(T value, JsonTypeInfo<T> typeInfo)
    {
        var buffer = JsonSerializer.SerializeToUtf8Bytes(value, typeInfo);
        return buffer;
    }

    public static async Task WriteAsync<T>(HttpResponse response, T value, JsonTypeInfo<T> typeInfo,
        CancellationToken ct = default)
    {
        response.Headers.ContentType = "application/json";
        await response.Body.WriteAsync(ToBytes(value, typeInfo), ct).ConfigureAwait(false);
    }

    public static Task WriteSseFrameAsync<T>(PipeWriter writer, T value, JsonTypeInfo<T> typeInfo,
        CancellationToken ct = default)
        => WriteFrameAsync(writer, Frame(JsonSerializer.Serialize(value, typeInfo), null), ct);

    public static async Task WriteFrameAsync(PipeWriter writer, ReadOnlyMemory<byte> frame,
        CancellationToken ct = default)
    {
        await writer.WriteAsync(frame, ct).ConfigureAwait(false);
        await writer.FlushAsync(ct).ConfigureAwait(false);
    }

    /// <summary>SSE data frame: "data: {payload}\n\n" plus optional trailing "data: [DONE]" frame.</summary>
    public static ReadOnlyMemory<byte> Frame(string payload, string? donePayload = null)
        => Encoding.UTF8.GetBytes(donePayload is null
            ? $"data: {payload}\n\n"
            : $"data: {payload}\n\ndata: {donePayload}\n\n");
}


/// <summary>Admin + error DTOs. Top-level (not nested) so source-gen metadata resolves cleanly.</summary>
/// <remarks>Error bodies are lowercase on every surface — SPEC §12 promises the OpenAI shape
/// (`{"error":{"type","code","message"}}`), so the property names are pinned explicitly rather
/// than inheriting the PascalCase default of the other admin DTOs.</remarks>
internal sealed record ErrorBody
{
    [JsonPropertyName("error")] public required ErrorDetail Error { get; init; }
}

internal sealed record ErrorDetail
{
    [JsonPropertyName("message")] public required string Message { get; init; }
    [JsonPropertyName("code")] public string Code { get; init; } = "internal";
    [JsonPropertyName("type")] public string Type { get; init; } = "air_error";
}

internal sealed record SwitchOperationSnapshot(string OperationId, string Status, string? Reason);

internal sealed record SwitchAck
{
    public required string OperationId { get; init; }
    public required string Engine { get; init; }
    public required string Model { get; init; }
    public bool Switching { get; init; }
    /// <summary>Serving profile the switch targets (context-window tier), when requested.</summary>
    public string? Profile { get; init; }
}
