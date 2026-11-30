using System.Text;
using System.Text.Json;

namespace Arboreal.InferenceRouter;

// The upstream SSE producer owns this evidence until the response is complete.
internal sealed class ToolContinuationStream
{
    private readonly List<CallDelta?> _calls = [];
    private StringBuilder? _content;
    private int _characters;
    private bool _finished;
    private bool _invalid;

    internal void Invalidate() => _invalid = true;

    internal void ObserveChoice()
    {
        if (_finished) Invalidate();
    }

    internal void ObserveFinish(ref Utf8JsonReader reader, bool duplicate)
    {
        if (duplicate) Invalidate();
        if (reader.TokenType == JsonTokenType.Null) return;
        if (reader.TokenType != JsonTokenType.String || !reader.ValueTextEquals("tool_calls"u8)) Invalidate();
        _finished = true;
    }

    internal void ObserveDelta(ref Utf8JsonReader reader)
    {
        if (_invalid) return;
        if (reader.TokenType != JsonTokenType.StartObject)
        {
            Invalidate();
            return;
        }
        bool sawContent = false, sawRole = false, sawTools = false;
        while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
        {
            if (reader.ValueTextEquals("content"u8))
            {
                reader.Read();
                if (sawContent || !Append(ref reader, ref _content, ToolContinuationTranscript.MaxTextLength))
                    Invalidate();
                sawContent = true;
            }
            else if (reader.ValueTextEquals("role"u8))
            {
                reader.Read();
                if (sawRole || reader.TokenType != JsonTokenType.String || !reader.ValueTextEquals("assistant"u8))
                    Invalidate();
                sawRole = true;
            }
            else if (reader.ValueTextEquals("tool_calls"u8))
            {
                reader.Read();
                if (sawTools) Invalidate();
                if (!_invalid && reader.TokenType != JsonTokenType.Null)
                {
                    using var document = JsonDocument.ParseValue(ref reader);
                    ObserveCalls(document.RootElement);
                }
                sawTools = true;
            }
            else if (reader.ValueTextEquals("function_call"u8) || reader.ValueTextEquals("refusal"u8))
            {
                bool refusal = reader.ValueTextEquals("refusal"u8);
                reader.Read();
                if (reader.TokenType != JsonTokenType.Null && !(refusal && reader.TokenType == JsonTokenType.String &&
                    reader.ValueTextEquals(""u8))) Invalidate();
            }
            else reader.Read();
            reader.Skip();
            if (_invalid) return;
        }
    }

    internal ToolContinuationTranscript.Output? Finish()
    {
        if (_invalid || !_finished || _calls.Count == 0) return null;
        var calls = new ToolContinuationTranscript.Call[_calls.Count];
        for (int index = 0; index < calls.Length; index++)
        {
            if (_calls[index] is not { Id: { } id, HasType: true, Name: { } name, Arguments: { } arguments })
                return null;
            calls[index] = new(id, name.ToString(), arguments.ToString());
        }
        return ToolContinuationTranscript.Fingerprint(_content?.ToString() ?? "", calls);
    }

    private void ObserveCalls(JsonElement tools)
    {
        if (tools.ValueKind != JsonValueKind.Array || tools.GetArrayLength() > ToolContinuationTranscript.MaxCalls)
        {
            Invalidate();
            return;
        }

        uint seen = 0;
        foreach (var tool in tools.EnumerateArray())
        {
            if (!ToolContinuationTranscript.UniqueObject(tool) || !tool.TryGetProperty("index", out var rawIndex) ||
                rawIndex.ValueKind != JsonValueKind.Number || !rawIndex.TryGetInt32(out int index) ||
                index is < 0 or >= ToolContinuationTranscript.MaxCalls || (seen & (1U << index)) != 0)
            {
                Invalidate();
                return;
            }
            seen |= 1U << index;
            while (_calls.Count <= index) _calls.Add(null);
            var call = _calls[index] ??= new();
            if (tool.TryGetProperty("id", out var id) && id.ValueKind != JsonValueKind.Null)
            {
                if (call.Id is not null || ToolContinuationTranscript.Text(id, ToolContinuationTranscript.MaxIdLength) is not { Length: > 0 } value)
                {
                    Invalidate();
                    return;
                }
                call.Id = value;
            }
            if (tool.TryGetProperty("type", out var type) && type.ValueKind != JsonValueKind.Null)
            {
                if (!ToolContinuationTranscript.IsText(type, "function"u8))
                {
                    Invalidate();
                    return;
                }
                call.HasType = true;
            }
            if (!tool.TryGetProperty("function", out var function) || function.ValueKind == JsonValueKind.Null) continue;
            if (!ToolContinuationTranscript.UniqueObject(function) ||
                function.TryGetProperty("name", out var name) && !Append(name, ref call.Name, ToolContinuationTranscript.MaxNameLength) ||
                function.TryGetProperty("arguments", out var arguments) && !Append(arguments, ref call.Arguments, ToolContinuationTranscript.MaxTextLength))
            {
                Invalidate();
                return;
            }
        }
    }

    private bool Append(ref Utf8JsonReader reader, ref StringBuilder? buffer, int limit)
    {
        if (reader.TokenType == JsonTokenType.Null) return true;
        return reader.TokenType == JsonTokenType.String && reader.ValueSpan.Length <= limit * 6 &&
            Append(reader.GetString(), ref buffer, limit);
    }

    private bool Append(JsonElement value, ref StringBuilder? buffer, int limit) =>
        value.ValueKind == JsonValueKind.Null || Append(ToolContinuationTranscript.Text(value, limit), ref buffer, limit);

    private bool Append(string? value, ref StringBuilder? buffer, int limit)
    {
        if (value is null || value.Length > limit - (buffer?.Length ?? 0) ||
            value.Length > ToolContinuationTranscript.MaxTextLength - _characters) return false;
        _characters += value.Length;
        if (value.Length != 0) (buffer ??= new()).Append(value);
        return true;
    }

    private sealed class CallDelta
    {
        internal string? Id;
        internal bool HasType;
        internal StringBuilder? Name;
        internal StringBuilder? Arguments;
    }
}
