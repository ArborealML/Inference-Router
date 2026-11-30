using System.Buffers;
using System.Text;
using System.Text.Json;

namespace Arboreal.InferenceRouter;

// The upstream SSE producer owns this evidence until the response is complete. Keep token
// fragments in UTF-8 and interpret the assembled text only for a qualifying tool finish.
internal sealed class ToolContinuationStream
{
    private readonly List<CallDelta?> _calls = [];
    private ArrayBufferWriter<byte>? _content;
    private int _bytes;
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
                if (sawTools || !ObserveCalls(ref reader)) Invalidate();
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
            calls[index] = new(id, Decode(name), Decode(arguments));
        }
        return ToolContinuationTranscript.Fingerprint(_content is { } content ? Decode(content) : "", calls);
    }

    private static string Decode(ArrayBufferWriter<byte> bytes) => Encoding.UTF8.GetString(bytes.WrittenSpan);

    private bool ObserveCalls(ref Utf8JsonReader reader)
    {
        if (reader.TokenType == JsonTokenType.Null) return true;
        if (reader.TokenType != JsonTokenType.StartArray) return false;

        uint seen = 0;
        while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
        {
            if (reader.TokenType != JsonTokenType.StartObject) return false;
            // An index can occur anywhere in the tool object, including after its function.
            var index = ReadCallIndex(reader);
            if (index is < 0 or >= ToolContinuationTranscript.MaxCalls || (seen & (1U << index)) != 0) return false;
            seen |= 1U << index;
            while (_calls.Count <= index) _calls.Add(null);
            if (!ObserveCall(ref reader, _calls[index] ??= new())) return false;
        }
        return reader.TokenType == JsonTokenType.EndArray;
    }

    private static int ReadCallIndex(Utf8JsonReader reader)
    {
        int index = -1;
        bool seen = false;
        while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
        {
            if (reader.ValueTextEquals("index"u8))
            {
                if (seen || !reader.Read() || reader.TokenType != JsonTokenType.Number || !reader.TryGetInt32(out index))
                    return -1;
                seen = true;
            }
            else reader.Read();
            reader.Skip();
        }
        return index;
    }

    private bool ObserveCall(ref Utf8JsonReader reader, CallDelta call)
    {
        bool sawId = false, sawType = false, sawFunction = false;
        while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
        {
            if (reader.ValueTextEquals("id"u8))
            {
                reader.Read();
                if (sawId) return false;
                sawId = true;
                if (reader.TokenType != JsonTokenType.Null)
                {
                    if (call.Id is not null || reader.TokenType != JsonTokenType.String ||
                        reader.ValueSpan.Length is 0 or > ToolContinuationTranscript.MaxIdLength * 6 ||
                        reader.GetString() is not { } id || Encoding.UTF8.GetByteCount(id) > ToolContinuationTranscript.MaxIdLength)
                        return false;
                    call.Id = id;
                }
            }
            else if (reader.ValueTextEquals("type"u8))
            {
                reader.Read();
                if (sawType) return false;
                sawType = true;
                if (reader.TokenType != JsonTokenType.Null)
                {
                    if (reader.TokenType != JsonTokenType.String || !reader.ValueTextEquals("function"u8)) return false;
                    call.HasType = true;
                }
            }
            else if (reader.ValueTextEquals("function"u8))
            {
                reader.Read();
                if (sawFunction || !ObserveFunction(ref reader, call)) return false;
                sawFunction = true;
            }
            else if (reader.ValueTextEquals("index"u8)) reader.Read();
            else return false;
            reader.Skip();
        }
        return reader.TokenType == JsonTokenType.EndObject;
    }

    private bool ObserveFunction(ref Utf8JsonReader reader, CallDelta call)
    {
        if (reader.TokenType == JsonTokenType.Null) return true;
        if (reader.TokenType != JsonTokenType.StartObject) return false;
        bool sawName = false, sawArguments = false;
        while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
        {
            if (reader.ValueTextEquals("name"u8))
            {
                reader.Read();
                if (sawName || !Append(ref reader, ref call.Name, ToolContinuationTranscript.MaxNameLength)) return false;
                sawName = true;
            }
            else if (reader.ValueTextEquals("arguments"u8))
            {
                reader.Read();
                if (sawArguments || !Append(ref reader, ref call.Arguments, ToolContinuationTranscript.MaxTextLength)) return false;
                sawArguments = true;
            }
            else return false;
            reader.Skip();
        }
        return reader.TokenType == JsonTokenType.EndObject;
    }

    private bool Append(ref Utf8JsonReader reader, ref ArrayBufferWriter<byte>? buffer, int limit)
    {
        if (reader.TokenType == JsonTokenType.Null) return true;
        if (reader.TokenType != JsonTokenType.String) return false;
        int encodedLength = reader.ValueSpan.Length;
        if (encodedLength == 0) return true;
        int remaining = Math.Min(limit - (buffer?.WrittenCount ?? 0), ToolContinuationTranscript.MaxTextLength - _bytes);
        if (encodedLength <= remaining)
        {
            buffer ??= new();
            int copied = reader.CopyString(buffer.GetSpan(encodedLength));
            buffer.Advance(copied);
            _bytes += copied;
            return true;
        }

        if (!reader.ValueIsEscaped || encodedLength > remaining * 6) return false;
        byte[]? rented = null;
        Span<byte> scratch = encodedLength <= 256 ? stackalloc byte[encodedLength] :
            (rented = ArrayPool<byte>.Shared.Rent(encodedLength)).AsSpan(0, encodedLength);
        try
        {
            int copied = reader.CopyString(scratch);
            if (copied > remaining) return false;
            (buffer ??= new()).Write(scratch[..copied]);
            _bytes += copied;
            return true;
        }
        finally
        {
            if (rented is not null) ArrayPool<byte>.Shared.Return(rented, clearArray: true);
        }
    }

    private sealed class CallDelta
    {
        internal string? Id;
        internal bool HasType;
        internal ArrayBufferWriter<byte>? Name;
        internal ArrayBufferWriter<byte>? Arguments;
    }
}
