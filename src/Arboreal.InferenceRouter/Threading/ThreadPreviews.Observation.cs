using System.Buffers;
using System.Diagnostics.CodeAnalysis;
using System.Text;
using System.Text.Json;
using System.Text.Unicode;

namespace Arboreal.InferenceRouter;

internal sealed partial class ThreadPreviews
{
    internal const int MaxObservationBytes = 64 * 1024;
    private const int MaxToolIdBytes = 128;

    private static void ObserveBatch(Entry entry, ReadOnlySpan<byte> batch)
    {
        lock (entry)
        {
            // Keep a single data line borrowed. Both scratch buffers grow only
            // as needed and remain within the observation ceiling.
            ReadOnlySpan<byte> first = default;
            byte[]? joined = null;
            byte[]? scratch = null;
            int length = 0;
            bool hasData = false, oversized = false;
            try
            {
                while (!batch.IsEmpty && !entry.Closed)
                {
                    int end = batch.IndexOfAny((byte)'\n', (byte)'\r');
                    if (end < 0) break;
                    var line = batch[..end];
                    batch = batch[(end + (batch[end..].StartsWith("\r\n"u8) ? 2 : 1))..];
                    if (line.IsEmpty)
                    {
                        if (oversized) entry.Omitted = true;
                        else if (hasData) ObserveEvent(entry, length == 0 ? first : joined.AsSpan(0, length), ref scratch);
                        hasData = oversized = false;
                        length = 0;
                    }
                    else if (!oversized && (line.StartsWith("data:"u8) || line.SequenceEqual("data"u8)))
                    {
                        var value = line.Length > 4 ? line[5..] : default;
                        if (!value.IsEmpty && value[0] == (byte)' ') value = value[1..];
                        int previous = !hasData ? 0 : 1 + (length == 0 ? first.Length : length);
                        if (value.Length > MaxObservationBytes - previous) oversized = true;
                        else if (!hasData) first = value;
                        else
                        {
                            EnsureScratch(ref joined, previous + value.Length, length);
                            if (length == 0)
                            {
                                first.CopyTo(joined);
                                length = first.Length;
                            }
                            joined[length++] = (byte)'\n';
                            value.CopyTo(joined.AsSpan(length));
                            length += value.Length;
                        }
                        hasData = true;
                    }
                }
            }
            finally
            {
                if (joined is not null) ArrayPool<byte>.Shared.Return(joined, clearArray: true);
                if (scratch is not null) ArrayPool<byte>.Shared.Return(scratch, clearArray: true);
            }
        }
    }

    private static void ObserveEvent(Entry entry, ReadOnlySpan<byte> data, ref byte[]? scratch)
    {
        if (data.SequenceEqual("[DONE]"u8))
        {
            entry.Closed = true;
            return;
        }
        try
        {
            var reader = new Utf8JsonReader(data);
            if (!Utf8.IsValid(data) || !reader.Read() || reader.TokenType != JsonTokenType.StartObject) return;
            var validation = reader;
            // Validate the suffix and escaped scalars before any fragment from this event is committed.
            while (validation.Read())
                if (validation.TokenType is JsonTokenType.PropertyName or JsonTokenType.String && validation.ValueIsEscaped)
                    _ = Decode(validation, ref scratch);
            if (!FindProperty(ref reader, "choices"u8) || reader.TokenType != JsonTokenType.StartArray) return;

            var afterFirst = reader;
            if (!afterFirst.Read() || afterFirst.TokenType == JsonTokenType.EndArray) return;
            afterFirst.Skip();
            bool singleton = afterFirst.Read() && afterFirst.TokenType == JsonTokenType.EndArray;
            ulong seen = 0;
            while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
            {
                var choice = reader;
                reader.Skip();
                if (choice.TokenType != JsonTokenType.StartObject) continue;
                var indexField = choice;
                bool hasIndex = FindProperty(ref indexField, "index"u8);
                int index = 0;
                if (hasIndex
                    ? indexField.TokenType != JsonTokenType.Number || !indexField.TryGetInt32(out index) || index is < 0 or >= 64
                    : !singleton)
                {
                    entry.Omitted = true;
                    continue;
                }
                ulong bit = 1UL << index;
                if ((seen & bit) != 0)
                {
                    entry.Omitted = true;
                    continue;
                }
                seen |= bit;
                if (FindProperty(ref choice, "delta"u8) && choice.TokenType == JsonTokenType.StartObject)
                    ObserveDelta(entry, index, choice, ref scratch);
            }
        }
        catch (Exception error) when (error is JsonException or InvalidOperationException)
        {
            // The preview cannot fault or modify the relay, including on malformed upstream data.
        }
    }

    private static void ObserveDelta(Entry entry, int index, Utf8JsonReader delta, ref byte[]? scratch)
    {
        var content = delta;
        if (FindProperty(ref content, "content"u8) && HasText(content))
            entry.AppendChoice(index, Decode(content, ref scratch), reasoning: false);

        var reasoning = delta;
        if (!FindProperty(ref reasoning, "reasoning_content"u8) || !HasText(reasoning))
        {
            reasoning = delta;
            _ = FindProperty(ref reasoning, "reasoning"u8);
        }
        if (HasText(reasoning))
            entry.AppendChoice(index, Decode(reasoning, ref scratch), reasoning: true);

        var modern = delta;
        if (FindProperty(ref modern, "tool_calls"u8) && modern.TokenType == JsonTokenType.StartArray)
            while (modern.Read() && modern.TokenType != JsonTokenType.EndArray)
            {
                var item = modern;
                modern.Skip();
                if (item.TokenType == JsonTokenType.StartObject) ObserveTool(entry, index, item, ref scratch);
            }

        if (FindProperty(ref delta, "function_call"u8) && delta.TokenType == JsonTokenType.StartObject)
            ObserveFunction(entry, index, delta, null, null, legacy: true, ref scratch);
    }

    private static void ObserveTool(Entry entry, int choice, Utf8JsonReader item, ref byte[]? scratch)
    {
        int? index = null;
        string? id = null;
        var function = default(Utf8JsonReader);
        bool sawIndex = false, sawId = false;
        while (item.Read() && item.TokenType == JsonTokenType.PropertyName)
        {
            bool indexField = item.ValueTextEquals("index"u8);
            bool idField = item.ValueTextEquals("id"u8);
            bool functionField = item.ValueTextEquals("function"u8);
            item.Read();
            if (indexField)
            {
                if (sawIndex || item.TokenType != JsonTokenType.Null &&
                    (item.TokenType != JsonTokenType.Number || !item.TryGetInt32(out int callIndex) || callIndex < 0))
                {
                    entry.Omitted = true;
                    return;
                }
                sawIndex = true;
                if (item.TokenType == JsonTokenType.Number) index = item.GetInt32();
            }
            else if (idField)
            {
                if (sawId || item.TokenType is not (JsonTokenType.String or JsonTokenType.Null))
                {
                    entry.Omitted = true;
                    return;
                }
                sawId = true;
                if (HasText(item))
                {
                    if (item.ValueSpan.Length > 6 * MaxToolIdBytes)
                    {
                        entry.Omitted = true;
                        return;
                    }
                    var bytes = Decode(item, ref scratch);
                    if (bytes.Length > MaxToolIdBytes)
                    {
                        entry.Omitted = true;
                        return;
                    }
                    id = Encoding.UTF8.GetString(bytes);
                }
            }
            else if (functionField && function.TokenType == JsonTokenType.None) function = item;
            item.Skip();
        }
        if (index is null && id is null)
        {
            if (function.TokenType == JsonTokenType.StartObject) entry.Omitted = true;
            return;
        }
        ObserveFunction(entry, choice, function, index, id, legacy: false, ref scratch);
    }

    private static void ObserveFunction(Entry entry, int choice, Utf8JsonReader function, int? index, string? id,
        bool legacy, ref byte[]? scratch)
    {
        var name = function;
        var arguments = function;
        bool hasName = FindProperty(ref name, "name"u8) && HasText(name);
        bool hasArguments = FindProperty(ref arguments, "arguments"u8) && HasText(arguments);
        // Identity-only deltas can bind both aliases for later output. Empty calls without
        // that evidence should not take a slot in the shared preview.
        if (!hasName && !hasArguments && (index is null || id is null)) return;
        if (entry.ResolveCall(choice, index, id, legacy, hasName || hasArguments) is not { } call) return;
        if (hasName) call.Name.Append(Decode(name, ref scratch));
        if (hasArguments) call.Arguments.Append(Decode(arguments, ref scratch));
    }

    private static bool FindProperty(ref Utf8JsonReader reader, ReadOnlySpan<byte> name)
    {
        if (reader.TokenType != JsonTokenType.StartObject) return false;
        while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
        {
            bool match = reader.ValueTextEquals(name);
            if (!reader.Read()) return false;
            if (match) return true;
            reader.Skip();
        }
        return false;
    }

    private static bool HasText(Utf8JsonReader reader) =>
        reader.TokenType == JsonTokenType.String && !reader.ValueSpan.IsEmpty;

    private static ReadOnlySpan<byte> Decode(Utf8JsonReader reader, scoped ref byte[]? scratch)
    {
        if (!reader.ValueIsEscaped) return reader.ValueSpan;
        EnsureScratch(ref scratch, reader.ValueSpan.Length);
        int count = reader.CopyString(scratch);
        return scratch.AsSpan(0, count);
    }

    private static void EnsureScratch([NotNull] ref byte[]? buffer, int required, int preserve = 0)
    {
        if (buffer is not null && buffer.Length >= required) return;
        var resized = ArrayPool<byte>.Shared.Rent(required);
        if (buffer is not null)
        {
            buffer.AsSpan(0, preserve).CopyTo(resized);
            ArrayPool<byte>.Shared.Return(buffer, clearArray: true);
        }
        buffer = resized;
    }
}
