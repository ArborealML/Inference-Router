using System.Runtime.InteropServices;
using System.Text.Json;

namespace Arboreal.InferenceRouter;

// This shape qualifies private text rendering. Function schemas and history are
// still caller data. The router neither resolves references nor invokes tools.
internal static class PrivatePiTextChat
{
    private const int MaxMessages = 4096;
    private const int MaxTools = 64;
    private const int MaxSchemaFields = 128;
    private const int MaxSchemaDepth = 12;
    private const int MaxTextBytes = 4 * 1024 * 1024;
    private const int MaxReasoningBytes = 1024 * 1024;
    private const int MaxArgumentBytes = 256 * 1024;
    private const int MaxDescriptionBytes = 8192;
    private const int MaxContextWarningBytes = 256;
    private static readonly JsonDocumentOptions s_arguments = new() { MaxDepth = 32, AllowDuplicateProperties = false };

    internal static bool IsDialectField(JsonProperty field) =>
        field.Name is "tools" or "chat_template_kwargs" or "return_progress" or "timings_per_token" ||
        field.NameEquals("stream_options"u8) && field.Value.ValueKind == JsonValueKind.Object &&
        field.Value.TryGetProperty("continuous_usage_stats", out _);

    internal static bool IsSupported(JsonElement root, JsonElement messages) =>
        root.TryGetProperty("model", out var model) && IsText(model, 128) && !model.ValueEquals(""u8) &&
        root.TryGetProperty("stream", out var stream) && stream.ValueKind == JsonValueKind.True &&
        root.TryGetProperty("max_tokens", out var max) && max.ValueKind == JsonValueKind.Number &&
        max.TryGetInt32(out var output) && output is > 0 and <= 1_048_576 &&
        root.EnumerateObject().All(IsControl) && IsHistory(messages);

    private static bool IsControl(JsonProperty field) => field.Name switch
    {
        "model" or "messages" or "stream" or "max_tokens" => true,
        "stream_options" => IsUsageOptions(field.Value),
        "chat_template_kwargs" => IsTemplate(field.Value),
        "tools" => IsTools(field.Value),
        "return_progress" or "timings_per_token" => IsBoolean(field.Value),
        _ => false,
    };

    private static bool IsUsageOptions(JsonElement value) => value.ValueKind == JsonValueKind.Object &&
        value.TryGetProperty("include_usage", out var usage) && IsBoolean(usage) &&
        value.EnumerateObject().All(option => option.NameEquals("include_usage"u8) ||
            option.NameEquals("continuous_usage_stats"u8) && option.Value.ValueKind == JsonValueKind.True &&
            usage.ValueKind == JsonValueKind.True);

    private static bool IsTemplate(JsonElement value) => value.ValueKind == JsonValueKind.Object &&
        value.TryGetProperty("enable_thinking", out var thinking) && IsBoolean(thinking) &&
        value.TryGetProperty("preserve_thinking", out var preserve) && IsBoolean(preserve) &&
        value.EnumerateObject().All(field => field.Name switch
        {
            "enable_thinking" or "preserve_thinking" => true,
            "reasoning_effort" => thinking.ValueKind == JsonValueKind.True && field.Value.ValueKind == JsonValueKind.String &&
                field.Value.GetString() is "low" or "medium" or "high" or "xhigh" or "max",
            "air_context_warning" => IsText(field.Value, MaxContextWarningBytes) && !field.Value.ValueEquals(""u8),
            _ => false,
        });

    private static bool IsTools(JsonElement tools)
    {
        if (!IsBoundedArray(tools, MaxTools)) return false;
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var tool in tools.EnumerateArray())
        {
            if (!IsFunction(tool, out var function, out var name) || !names.Add(name) ||
                !tool.EnumerateObject().All(static field => field.Name is "type" or "function") ||
                !function.TryGetProperty("description", out var description) || !IsText(description, MaxDescriptionBytes) ||
                !function.TryGetProperty("parameters", out var parameters) || !HasString(parameters, "type", "object"u8) ||
                !IsSchema(parameters, depth: 1) ||
                !function.EnumerateObject().All(static field => field.Name is "name" or "description" or "parameters"))
                return false;
        }
        return true;
    }

    private static bool IsSchema(JsonElement schema, int depth)
    {
        if (depth > MaxSchemaDepth || schema.ValueKind != JsonValueKind.Object ||
            !schema.TryGetProperty("type", out var type) || type.ValueKind != JsonValueKind.String ||
            type.GetString() is not ("object" or "array" or "string" or "number" or "integer" or "boolean"))
            return false;
        var map = type.ValueEquals("object"u8);
        var array = type.ValueEquals("array"u8);
        var properties = default(JsonElement);
        if (map && (!schema.TryGetProperty("properties", out properties) || properties.ValueKind != JsonValueKind.Object) ||
            array && !schema.TryGetProperty("items", out _)) return false;

        foreach (var field in schema.EnumerateObject())
        {
            var valid = field.Name switch
            {
                "type" => true,
                "description" => IsText(field.Value, MaxDescriptionBytes),
                "properties" when map => IsProperties(properties, depth + 1),
                "required" when map => IsRequired(field.Value, properties),
                "additionalProperties" when map => IsBoolean(field.Value),
                "items" when array => IsSchema(field.Value, depth + 1),
                "enum" when !map && !array => IsArray(field.Value, MaxSchemaFields) &&
                    field.Value.EnumerateArray().All(item => IsScalar(item, type)),
                _ => false,
            };
            if (!valid) return false;
        }
        return true;
    }

    private static bool IsProperties(JsonElement properties, int depth)
    {
        var count = 0;
        foreach (var property in properties.EnumerateObject())
            if (++count > MaxSchemaFields || !OwnedPrivatePolicy.IsIdentifier(property.Name) || !IsSchema(property.Value, depth))
                return false;
        return true;
    }

    private static bool IsRequired(JsonElement required, JsonElement properties)
    {
        if (!IsBoundedArray(required, MaxSchemaFields)) return false;
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in required.EnumerateArray())
            if (!IsIdentifier(item, out var name) || !names.Add(name) || !properties.TryGetProperty(name, out _))
                return false;
        return true;
    }

    private static bool IsScalar(JsonElement value, JsonElement type) => value.ValueKind switch
    {
        JsonValueKind.String => type.ValueEquals("string"u8) && IsText(value, MaxDescriptionBytes),
        JsonValueKind.Number => type.ValueEquals("integer"u8) ? value.TryGetInt64(out _) :
            type.ValueEquals("number"u8) && value.TryGetDouble(out var number) && double.IsFinite(number),
        JsonValueKind.True or JsonValueKind.False => type.ValueEquals("boolean"u8),
        _ => false,
    };

    private static bool IsHistory(JsonElement messages)
    {
        if (!IsArray(messages, MaxMessages)) return false;
        HashSet<string>? seen = null;
        HashSet<string>? outstanding = null;
        foreach (var message in messages.EnumerateArray())
        {
            if (message.ValueKind != JsonValueKind.Object || !message.TryGetProperty("role", out var role) ||
                role.ValueKind != JsonValueKind.String || !message.TryGetProperty("content", out var content))
                return false;
            if (role.ValueEquals("tool"u8))
            {
                if (!IsToolReply(message, content, outstanding)) return false;
                continue;
            }
            if (outstanding is { Count: > 0 }) return false;
            switch (role.GetString())
            {
                case "system" when IsText(content, MaxTextBytes) && HasOnlyRoleAndContent(message):
                case "user" when IsUserContent(content) && HasOnlyRoleAndContent(message):
                    break;
                case "assistant" when IsAssistant(message, content):
                    if (message.TryGetProperty("tool_calls", out var calls))
                    {
                        seen ??= new(StringComparer.Ordinal);
                        outstanding ??= new(StringComparer.Ordinal);
                        if (!AddToolCalls(calls, seen, outstanding)) return false;
                    }
                    break;
                default:
                    return false;
            }
        }
        return outstanding is null or { Count: 0 };
    }

    private static bool IsUserContent(JsonElement content) => IsText(content, MaxTextBytes) ||
        IsArray(content, 256) && content.EnumerateArray().All(static part => HasString(part, "type", "text"u8) &&
            part.TryGetProperty("text", out var value) && IsText(value, MaxTextBytes) &&
            part.EnumerateObject().All(static field => field.Name is "type" or "text"));

    private static bool HasOnlyRoleAndContent(JsonElement message) =>
        message.EnumerateObject().All(static field => field.Name is "role" or "content");

    private static bool IsAssistant(JsonElement message, JsonElement content) =>
        (IsText(content, MaxTextBytes) || content.ValueKind == JsonValueKind.Null && message.TryGetProperty("tool_calls", out _)) &&
        message.EnumerateObject().All(static field => field.Name is "role" or "content" or "tool_calls" ||
            field.Name == "reasoning_content" && IsText(field.Value, MaxReasoningBytes));

    private static bool IsToolReply(JsonElement message, JsonElement content, HashSet<string>? outstanding) =>
        outstanding is not null && IsText(content, MaxTextBytes) &&
        message.TryGetProperty("tool_call_id", out var value) && IsIdentifier(value, out var id) &&
        message.EnumerateObject().All(static field => field.Name is "role" or "content" or "tool_call_id") &&
        outstanding.Remove(id);

    private static bool AddToolCalls(JsonElement calls, HashSet<string> seen, HashSet<string> outstanding)
    {
        if (!IsArray(calls, MaxTools)) return false;
        foreach (var call in calls.EnumerateArray())
        {
            if (!IsFunction(call, out var function, out _) ||
                !call.TryGetProperty("id", out var value) || !IsIdentifier(value, out var id) || !seen.Add(id) ||
                !call.EnumerateObject().All(static field => field.Name is "id" or "type" or "function") ||
                !function.TryGetProperty("arguments", out var arguments) || !IsObjectArguments(arguments) ||
                !function.EnumerateObject().All(static field => field.Name is "name" or "arguments"))
                return false;
            outstanding.Add(id);
        }
        return true;
    }

    private static bool IsObjectArguments(JsonElement value)
    {
        if (!IsText(value, MaxArgumentBytes)) return false;
        try
        {
            using var arguments = JsonDocument.Parse(value.GetString()!, s_arguments);
            return arguments.RootElement.ValueKind == JsonValueKind.Object;
        }
        catch (JsonException) { return false; }
    }

    private static bool IsFunction(JsonElement value, out JsonElement function, out string name)
    {
        function = default;
        name = "";
        return HasString(value, "type", "function"u8) &&
            value.TryGetProperty("function", out function) && function.ValueKind == JsonValueKind.Object &&
            function.TryGetProperty("name", out var identifier) && IsIdentifier(identifier, out name);
    }

    private static bool HasString(JsonElement element, string name, ReadOnlySpan<byte> value) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var field) &&
        field.ValueKind == JsonValueKind.String && field.ValueEquals(value);

    private static bool IsIdentifier(JsonElement value, out string identifier)
    {
        identifier = IsText(value, 96) ? value.GetString()! : "";
        return OwnedPrivatePolicy.IsIdentifier(identifier);
    }

    private static bool IsText(JsonElement value, int maximum) =>
        value.ValueKind == JsonValueKind.String && JsonMarshal.GetRawUtf8Value(value).Length <= maximum + 2;

    private static bool IsArray(JsonElement value, int maximum) =>
        IsBoundedArray(value, maximum) && value.GetArrayLength() > 0;

    private static bool IsBoundedArray(JsonElement value, int maximum) =>
        value.ValueKind == JsonValueKind.Array && value.GetArrayLength() <= maximum;

    private static bool IsBoolean(JsonElement value) => value.ValueKind is JsonValueKind.True or JsonValueKind.False;
}
