using System.Buffers;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Unicode;

namespace Arboreal.InferenceRouter;

internal static class ToolContinuationTranscript
{
    internal const int MaxCalls = 32;
    internal const int MaxIdLength = 256;
    internal const int MaxNameLength = 256;
    internal const int MaxTextLength = 64 * 1024;
    private const int MaxBodyBytes = 1024 * 1024;
    private static readonly JsonDocumentOptions s_documentOptions = new() { MaxDepth = 32 };
    private static readonly JsonReaderOptions s_readerOptions = new() { MaxDepth = 32 };
    private readonly record struct MessageSlice(int Start, int End);

    internal readonly record struct Output(string Assistant, string Ids, string Calls);
    internal readonly record struct Call(string Id, string Name, string Arguments);
    internal readonly record struct Candidate(string Prefix, Output Output);

    internal static bool Matches(Candidate? input, Candidate expected, bool samePiRun) =>
        input is { } child && (child == expected || samePiRun && child.Output.Calls == expected.Output.Calls);

    internal static string? ParentPrefix(ReadOnlyMemory<byte> body)
    {
        try
        {
            Span<MessageSlice> tail = stackalloc MessageSlice[1];
            return ReadMessages(body.Span, tail, out int count, out int first)
                ? Hash(body.Span[first..Tail(tail, count - 1).End])
                : null;
        }
        catch (Exception error) when (InvalidJson(error)) { return null; }
    }

    internal static Candidate? Continuation(ReadOnlyMemory<byte> body)
    {
        try
        {
            Span<MessageSlice> tail = stackalloc MessageSlice[MaxCalls + 2];
            if (!ReadMessages(body.Span, tail, out int count, out int first)) return null;

            var ids = new List<string>();
            int assistant = count - 1;
            int tailStart = Math.Max(1, count - tail.Length + 1);
            for (; assistant >= tailStart; assistant--)
            {
                var message = Tail(tail, assistant);
                if (!ReadToolResult(body.Span[message.Start..message.End], out var id)) break;
                if (id is null || ids.Count == MaxCalls) return null;
                ids.Add(id);
            }
            if (assistant < tailStart || ids.Count == 0) return null;

            var original = Tail(tail, assistant - 1);
            var next = Tail(tail, assistant);
            if (next.End - next.Start > MaxBodyBytes) return null;
            using var messageDocument = JsonDocument.Parse(body[next.Start..next.End], s_documentOptions);
            if (ReadAssistant(messageDocument.RootElement) is not { } output ||
                IdsFingerprint(ids.ToArray()) != output.Ids) return null;
            return new Candidate(Hash(body.Span[first..original.End]), output);
        }
        catch (Exception error) when (InvalidJson(error)) { return null; }
    }

    internal static bool HasToolTail(ReadOnlyMemory<byte> body)
    {
        if (body.Length is 0 or > MaxBodyBytes) return false;
        try
        {
            Span<MessageSlice> tail = stackalloc MessageSlice[1];
            if (!ReadMessages(body.Span, tail, out _, out _)) return false;
            var reader = new Utf8JsonReader(body.Span[tail[0].Start..tail[0].End], s_readerOptions);
            reader.Read();
            bool tool = false, assistant = false, call = false, result = false;
            while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
            {
                if (reader.ValueTextEquals("role"u8))
                {
                    reader.Read();
                    tool = IsText(ref reader, "tool"u8);
                    assistant = IsText(ref reader, "assistant"u8);
                }
                else if (reader.ValueTextEquals("tool_call_id"u8))
                {
                    reader.Read();
                    result = reader.TokenType == JsonTokenType.String && !reader.ValueSpan.IsEmpty;
                }
                else if (reader.ValueTextEquals("tool_calls"u8))
                {
                    reader.Read();
                    if (reader.TokenType == JsonTokenType.StartArray)
                    {
                        var first = reader;
                        call = first.Read() && first.TokenType == JsonTokenType.StartObject;
                    }
                }
                else reader.Read();
                reader.Skip();
            }
            return tool && result || assistant && call;
        }
        catch (Exception error) when (InvalidJson(error)) { return false; }
    }

    private static bool IsText(ref Utf8JsonReader reader, ReadOnlySpan<byte> text) =>
        reader.TokenType == JsonTokenType.String && reader.ValueTextEquals(text);

    // Retain the offsets of just the tail. Large context bodies and tool results are scanned in place.
    // Both parent and child hash the same complete message slice, including inter-message framing.
    private static bool ReadMessages(ReadOnlySpan<byte> body, Span<MessageSlice> tail, out int count, out int first)
    {
        count = 0;
        first = 0;
        if (!Utf8.IsValid(body)) return false;
        var reader = new Utf8JsonReader(body, s_readerOptions);
        if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject) return false;
        bool sawMessages = false, sawCount = false;
        while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
        {
            if (reader.ValueTextEquals("messages"u8))
            {
                if (sawMessages || !reader.Read() || reader.TokenType != JsonTokenType.StartArray) return false;
                sawMessages = true;
                while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
                {
                    if (reader.TokenType != JsonTokenType.StartObject) return false;
                    int start = (int)reader.TokenStartIndex;
                    if (count == 0) first = start;
                    reader.Skip();
                    tail[count++ % tail.Length] = new(start, (int)reader.BytesConsumed);
                }
            }
            else if (reader.ValueTextEquals("n"u8))
            {
                if (sawCount || !reader.Read() || reader.TokenType != JsonTokenType.Number ||
                    !reader.TryGetInt32(out int number) || number != 1) return false;
                sawCount = true;
            }
            else
            {
                if (reader.ValueTextEquals("prompt"u8) || !reader.Read()) return false;
                reader.Skip();
            }
        }
        return count > 0 && reader.TokenType == JsonTokenType.EndObject && !reader.Read();
    }

    private static MessageSlice Tail(ReadOnlySpan<MessageSlice> messages, int index) => messages[index % messages.Length];

    private static bool ReadToolResult(ReadOnlySpan<byte> message, out string? id)
    {
        id = null;
        var reader = new Utf8JsonReader(message, s_readerOptions);
        reader.Read();
        bool tool = false, sawRole = false, sawId = false, ambiguous = false;
        while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
        {
            if (reader.ValueTextEquals("role"u8))
            {
                reader.Read();
                ambiguous |= sawRole;
                sawRole = true;
                tool |= reader.TokenType == JsonTokenType.String && reader.ValueTextEquals("tool"u8);
            }
            else if (reader.ValueTextEquals("tool_call_id"u8))
            {
                reader.Read();
                ambiguous |= sawId;
                sawId = true;
                if (reader.TokenType == JsonTokenType.String && reader.ValueSpan.Length is > 0 and <= MaxIdLength * 6)
                    id = reader.GetString();
            }
            else reader.Read();
            reader.Skip();
        }
        if (ambiguous || id is null || Encoding.UTF8.GetByteCount(id) is not (> 0 and <= MaxIdLength)) id = null;
        return tool;
    }

    internal static Output? Buffered(ReadOnlyMemory<byte> body, string expectedModel) => Buffered(body, expectedModel, out _);

    internal static Output? Buffered(ReadOnlyMemory<byte> body, string expectedModel, out bool reportedToolFinish)
    {
        reportedToolFinish = false;
        if (body.Length > MaxBodyBytes) return null;
        try
        {
            using var response = JsonDocument.Parse(body, s_documentOptions);
            var root = response.RootElement;
            if (!UniqueObject(root) || root.TryGetProperty("error", out var error) && error.ValueKind != JsonValueKind.Null ||
                root.TryGetProperty("model", out var model) && !IsText(model, expectedModel.AsSpan()) ||
                !root.TryGetProperty("choices", out var choices) || choices.ValueKind != JsonValueKind.Array ||
                choices.GetArrayLength() != 1) return null;
            var choice = choices[0];
            if (!UniqueObject(choice) || !choice.TryGetProperty("index", out var index) ||
                index.ValueKind != JsonValueKind.Number || !index.TryGetInt32(out int number) || number != 0 ||
                !choice.TryGetProperty("finish_reason", out var finish) || !IsText(finish, "tool_calls"u8) ||
                !choice.TryGetProperty("message", out var message) || message.ValueKind != JsonValueKind.Object) return null;

            // A verified run needs the explicit finish even when the bounded transcript proof fails.
            reportedToolFinish = true;
            return ReadAssistant(message);
        }
        catch (Exception error) when (InvalidJson(error)) { return null; }
    }

    internal static Output? Fingerprint(string content, Call[] calls)
    {
        var ids = new string[calls.Length];
        int outputBytes = Encoding.UTF8.GetByteCount(content);
        if (outputBytes > MaxTextLength) return null;
        var buffer = new ArrayBufferWriter<byte>();
        using var writer = new Utf8JsonWriter(buffer);
        writer.WriteStartArray();
        writer.WriteStringValue(content);
        int callOffset = checked((int)writer.BytesCommitted + writer.BytesPending);
        for (int index = 0; index < calls.Length; index++)
        {
            var (id, name, arguments) = calls[index];
            int nameBytes = Encoding.UTF8.GetByteCount(name);
            int argumentBytes = Encoding.UTF8.GetByteCount(arguments);
            if (Encoding.UTF8.GetByteCount(id) is 0 or > MaxIdLength || nameBytes is 0 or > MaxNameLength ||
                argumentBytes == 0 || nameBytes + argumentBytes > MaxTextLength - outputBytes) return null;
            outputBytes += nameBytes + argumentBytes;
            ids[index] = id;
            writer.WriteStartArray();
            writer.WriteStringValue(id);
            writer.WriteStringValue(name);
            try
            {
                using var document = JsonDocument.Parse(arguments, s_documentOptions);
                if (document.RootElement.ValueKind != JsonValueKind.Object || !WriteCanonical(writer, document.RootElement)) return null;
            }
            catch (Exception error) when (InvalidJson(error)) { return null; }
            writer.WriteEndArray();
        }
        writer.WriteEndArray();
        writer.Flush();
        return IdsFingerprint(ids) is { } idHash
            ? new Output(Hash(buffer.WrittenSpan), idHash, Hash(buffer.WrittenSpan[callOffset..]))
            : null;
    }

    internal static bool IsText(JsonElement value, ReadOnlySpan<byte> text) => value.ValueKind == JsonValueKind.String &&
        value.ValueEquals(text);

    private static bool IsText(JsonElement value, ReadOnlySpan<char> text) => value.ValueKind == JsonValueKind.String &&
        value.ValueEquals(text);

    internal static string? Text(JsonElement value, int maxLength)
    {
        if (value.ValueKind != JsonValueKind.String) return null;
        var text = value.GetString();
        return text is not null && Encoding.UTF8.GetByteCount(text) <= maxLength ? text : null;
    }

    internal static bool UniqueObject(JsonElement element)
    {
        if (element.ValueKind != JsonValueKind.Object) return false;
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var property in element.EnumerateObject())
            if (!names.Add(property.Name)) return false;
        return true;
    }

    internal static bool InvalidJson(Exception error) => error is JsonException or InvalidOperationException or ArgumentException;

    private static Output? ReadAssistant(JsonElement message)
    {
        if (!UniqueObject(message) || !HasRole(message, "assistant"u8) ||
            !message.TryGetProperty("tool_calls", out var tools) || tools.ValueKind != JsonValueKind.Array ||
            tools.GetArrayLength() is < 1 or > MaxCalls) return null;

        string content = "";
        if (message.TryGetProperty("content", out var body) && body.ValueKind != JsonValueKind.Null)
        {
            if (Text(body, MaxTextLength) is not { } text) return null;
            content = text;
        }
        if (message.TryGetProperty("function_call", out var legacy) && legacy.ValueKind != JsonValueKind.Null ||
            message.TryGetProperty("refusal", out var refusal) && refusal.ValueKind is not JsonValueKind.Null &&
            !IsText(refusal, ""u8)) return null;

        var calls = new Call[tools.GetArrayLength()];
        int index = 0;
        foreach (var tool in tools.EnumerateArray())
        {
            if (!UniqueObject(tool) || !tool.TryGetProperty("id", out var callId) ||
                Text(callId, MaxIdLength) is not { Length: > 0 } id ||
                !tool.TryGetProperty("type", out var type) || !IsText(type, "function"u8) ||
                !tool.TryGetProperty("function", out var function) || !UniqueObject(function) ||
                tool.EnumerateObject().Any(static property => !property.NameEquals("id"u8) && !property.NameEquals("type"u8) &&
                    !property.NameEquals("index"u8) && !property.NameEquals("function"u8)) ||
                function.EnumerateObject().Any(static property => !property.NameEquals("name"u8) && !property.NameEquals("arguments"u8)) ||
                !function.TryGetProperty("name", out var functionName) ||
                Text(functionName, MaxNameLength) is not { Length: > 0 } name ||
                !function.TryGetProperty("arguments", out var functionArguments) ||
                Text(functionArguments, MaxTextLength) is not { Length: > 0 } arguments) return null;
            calls[index++] = new Call(id, name, arguments);
        }
        return Fingerprint(content, calls);
    }

    private static bool HasRole(JsonElement message, ReadOnlySpan<byte> role) =>
        message.ValueKind == JsonValueKind.Object && message.TryGetProperty("role", out var value) && IsText(value, role);

    private static bool WriteCanonical(Utf8JsonWriter writer, JsonElement value)
    {
        switch (value.ValueKind)
        {
            case JsonValueKind.Object:
                writer.WriteStartObject();
                string? last = null;
                foreach (var property in value.EnumerateObject().OrderBy(static property => property.Name, StringComparer.Ordinal))
                {
                    if (last == property.Name) return false;
                    last = property.Name;
                    writer.WritePropertyName(last);
                    if (!WriteCanonical(writer, property.Value)) return false;
                }
                writer.WriteEndObject();
                return true;
            case JsonValueKind.Array:
                writer.WriteStartArray();
                foreach (var element in value.EnumerateArray())
                    if (!WriteCanonical(writer, element)) return false;
                writer.WriteEndArray();
                return true;
            case JsonValueKind.String:
                writer.WriteStringValue(value.GetString());
                return true;
            case JsonValueKind.Number:
                WriteCanonicalNumber(writer, value.GetRawText());
                return true;
            default:
                value.WriteTo(writer);
                return true;
        }
    }

    // The validated token becomes an integer coefficient and an optional decimal exponent.
    // Both remain proportional to the input spelling, even when the exponent is enormous.
    private static void WriteCanonicalNumber(Utf8JsonWriter writer, ReadOnlySpan<char> number)
    {
        int marker = number.IndexOfAny('e', 'E');
        var coefficient = marker < 0 ? number : number[..marker];
        var exponent = marker < 0 ? ReadOnlySpan<char>.Empty : number[(marker + 1)..];
        bool negative = coefficient[0] == '-';
        if (negative) coefficient = coefficient[1..];
        int point = coefficient.IndexOf('.');
        int fractionalDigits = point < 0 ? 0 : coefficient.Length - point - 1;

        // Space for an exponent and sign introduced by removing the decimal point.
        int capacity = number.Length + 16;
        char[]? rented = null;
        Span<char> normalized = capacity <= 128 ? stackalloc char[capacity] :
            (rented = ArrayPool<char>.Shared.Rent(capacity));
        try
        {
            int start = negative ? 1 : 0;
            if (negative) normalized[0] = '-';
            int length = start;
            foreach (char digit in coefficient)
                if (digit != '.' && (digit != '0' || length > start)) normalized[length++] = digit;
            if (length == start)
            {
                writer.WriteRawValue(negative ? "-0"u8 : "0"u8, skipInputValidation: true);
                return;
            }
            int end = length;
            while (normalized[end - 1] == '0') end--;
            int exponentLength = WriteCanonicalExponent(normalized[end..], exponent, length - end - fractionalDigits);
            writer.WriteRawValue(normalized[..(end + exponentLength)], skipInputValidation: true);
        }
        finally
        {
            if (rented is not null) ArrayPool<char>.Shared.Return(rented);
        }
    }

    private static int WriteCanonicalExponent(Span<char> output, ReadOnlySpan<char> exponent, int adjustment)
    {
        bool negative = !exponent.IsEmpty && exponent[0] == '-';
        if (!exponent.IsEmpty && exponent[0] is '+' or '-') exponent = exponent[1..];
        exponent = exponent.TrimStart('0');
        output[0] = 'e';
        if (exponent.Length <= 9)
        {
            int magnitude = exponent.IsEmpty ? 0 : int.Parse(exponent, CultureInfo.InvariantCulture);
            int adjusted = (negative ? -magnitude : magnitude) + adjustment;
            if (adjusted == 0) return 0;
            if (!adjusted.TryFormat(output[1..], out int written, provider: CultureInfo.InvariantCulture))
                throw new InvalidOperationException("Canonical decimal exponent exceeds its buffer.");
            return written + 1;
        }

        // The argument byte limit bounds the adjustment. A ten-digit magnitude cannot cross
        // zero, so apply the signed adjustment using a single carry or borrow through its digits.
        int start = 1;
        if (negative) output[start++] = '-';
        var digits = output.Slice(start, exponent.Length + 1);
        digits[0] = '0';
        exponent.CopyTo(digits[1..]);
        int carry = negative ? -adjustment : adjustment;
        for (int index = digits.Length - 1; carry != 0; index--)
        {
            int total = digits[index] - '0' + carry;
            int digit = (total % 10 + 10) % 10;
            digits[index] = (char)('0' + digit);
            carry = (total - digit) / 10;
        }
        ReadOnlySpan<char> magnitudeText = digits;
        magnitudeText = magnitudeText.TrimStart('0');
        magnitudeText.CopyTo(digits);
        return start + magnitudeText.Length;
    }

    private static string? IdsFingerprint(string[] ids)
    {
        Array.Sort(ids, StringComparer.Ordinal);
        var buffer = new ArrayBufferWriter<byte>();
        using var writer = new Utf8JsonWriter(buffer);
        writer.WriteStartArray();
        string? last = null;
        foreach (var id in ids)
        {
            if (last == id) return null;
            writer.WriteStringValue(id);
            last = id;
        }
        writer.WriteEndArray();
        writer.Flush();
        return Hash(buffer.WrittenSpan);
    }

    private static string Hash(ReadOnlySpan<byte> bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));
}
