using System.Text.Json;

namespace Arboreal.InferenceRouter;

internal readonly record struct InferenceWorkEvidence(bool SeenSemantic, long? FirstSemanticAt, long? FirstPrefillAt, long? UpstreamEndedAt, TimeSpan? Prefill,
    long? ProcessedPromptTokens, long? ReusedPromptTokens, long? OutputTokens)
{
    internal static InferenceWorkEvidence ReadBuffered(ReadOnlyMemory<byte> body, string expectedModel)
    {
        if (body.Length > 1024 * 1024) return default;
        try
        {
            using var json = JsonDocument.Parse(body, new JsonDocumentOptions { MaxDepth = 32, AllowDuplicateProperties = false });
            var root = json.RootElement;
            if (root.ValueKind != JsonValueKind.Object ||
                root.TryGetProperty("error", out var error) && error.ValueKind != JsonValueKind.Null ||
                root.TryGetProperty("model", out var model) && (model.ValueKind != JsonValueKind.String ||
                    !model.ValueEquals(expectedModel))) return default;
            var counters = new InferenceWorkCounters();
            if (root.TryGetProperty("timings", out var timings) && timings.ValueKind == JsonValueKind.Object)
                counters.RecordNative(Milliseconds(timings, "prompt_ms"), Count(timings, "prompt_n"), Count(timings, "cache_n"));
            if (root.TryGetProperty("usage", out var usage) && usage.ValueKind == JsonValueKind.Object)
            {
                var prompt = Count(usage, "prompt_tokens");
                var output = Count(usage, "completion_tokens");
                var total = Count(usage, "total_tokens");
                if (total is null || prompt is { } input && total >= input && output == total - input)
                {
                    var cached = usage.TryGetProperty("prompt_tokens_details", out var details) &&
                        details.ValueKind == JsonValueKind.Object ? Count(details, "cached_tokens") : null;
                    counters.RecordUsage(prompt, output, cached);
                }
            }
            var semantic = root.TryGetProperty("choices", out var choices) && choices.ValueKind == JsonValueKind.Array &&
                choices.EnumerateArray().Any(HasSemanticChoice);
            return counters.Snapshot(semantic, null, null, null);
        }
        catch (JsonException) { return default; }
    }

    private static bool HasSemanticChoice(JsonElement choice)
    {
        if (choice.ValueKind != JsonValueKind.Object) return false;
        if (HasText(choice, "text")) return true;
        if (!choice.TryGetProperty("message", out var message) || message.ValueKind != JsonValueKind.Object) return false;
        if (HasText(message, "content") || HasText(message, "reasoning_content") ||
            HasText(message, "reasoning") || HasText(message, "refusal")) return true;
        if (message.TryGetProperty("function_call", out var call) && HasFunctionOutput(call)) return true;
        return message.TryGetProperty("tool_calls", out var calls) && calls.ValueKind == JsonValueKind.Array &&
            calls.EnumerateArray().Any(static item => item.ValueKind == JsonValueKind.Object &&
                item.TryGetProperty("function", out var function) && HasFunctionOutput(function));
    }

    private static bool HasFunctionOutput(JsonElement value) => value.ValueKind == JsonValueKind.Object &&
        (HasText(value, "name") || HasText(value, "arguments"));

    private static bool HasText(JsonElement value, string name) => value.TryGetProperty(name, out var field) &&
        field.ValueKind == JsonValueKind.String && !field.ValueEquals("");

    private static long? Count(JsonElement value, string name) => value.TryGetProperty(name, out var field) &&
        field.ValueKind == JsonValueKind.Number && field.TryGetInt64(out var count) && count >= 0 ? count : null;

    private static TimeSpan? Milliseconds(JsonElement value, string name) => value.TryGetProperty(name, out var field) &&
        field.ValueKind == JsonValueKind.Number && field.TryGetDouble(out var number) ? FromMilliseconds(number) : null;

    internal static TimeSpan? FromMilliseconds(double milliseconds) =>
        milliseconds >= 0 && milliseconds <= PhysicalTimingHistory.Freshness.TotalMilliseconds
            ? TimeSpan.FromMilliseconds(milliseconds) : null;
}

internal struct InferenceWorkCounters
{
    private ObservedNumber<long> _prompt;
    private ObservedNumber<long> _output;
    private ObservedNumber<long> _cached;
    private ObservedNumber<long> _processed;
    private ObservedNumber<long> _nativeCached;
    private ObservedNumber<TimeSpan> _prefill;

    internal void RecordUsage(long? prompt, long? output, long? cached)
    {
        _prompt.Observe(prompt);
        _output.Observe(output);
        _cached.Observe(cached);
    }

    internal void RecordNative(TimeSpan? prefill, long? processed, long? cached)
    {
        _prefill.Observe(prefill);
        _processed.Observe(processed);
        _nativeCached.Observe(cached);
    }

    internal InferenceWorkEvidence Snapshot(bool semantic, long? firstSemantic, long? firstPrefill, long? endedAt)
    {
        var reused = _cached.Value ?? _nativeCached.Value;
        if (_cached.Conflicting || _nativeCached.Conflicting || _cached.Value is { } usageCached &&
            _nativeCached.Value is { } nativeCached && usageCached != nativeCached) reused = null;
        var processed = _processed.Value;
        if (_prompt.Value is { } prompt)
        {
            if (reused > prompt) reused = null;
            if (processed > prompt) processed = null;
            if (reused is { } known)
            {
                var net = prompt - known;
                if (processed is { } reported && reported != net) (processed, reused) = (null, null);
                else if (!_processed.Conflicting) processed = net;
            }
        }
        else reused = _nativeCached.Value == reused ? reused : null;
        return new(semantic, firstSemantic, firstPrefill, endedAt, _prefill.Value, processed, reused, _output.Value);
    }

    private struct ObservedNumber<T> where T : struct, IEquatable<T>
    {
        private T? _value;
        internal bool Conflicting { get; private set; }
        internal readonly T? Value => Conflicting ? null : _value;

        internal void Observe(T? value)
        {
            if (value is not { } observed) return;
            if (_value is { } prior) Conflicting |= !prior.Equals(observed);
            else _value = observed;
        }
    }
}
