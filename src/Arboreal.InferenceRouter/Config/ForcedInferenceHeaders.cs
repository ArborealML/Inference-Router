using System.Collections.Frozen;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;

namespace Arboreal.InferenceRouter;

internal sealed class ForcedInferenceHeaders(FrozenDictionary<string, string> fields, string? stamp)
{
    internal static readonly ForcedInferenceHeaders Empty = new(FrozenDictionary<string, string>.Empty, null);

    internal string? Stamp { get; } = stamp;
    internal bool Enabled => Stamp is not null;

    internal static void CheckDeclaration(ConfigDeclaration declaration, string scope)
    {
        if (declaration.Fields is not { } fields ||
            fields.Count != fields.Keys.Distinct(StringComparer.OrdinalIgnoreCase).Count() ||
            fields.Values.Any(static field => field.Scalar is not string)) throw Invalid(scope);
    }

    internal static ForcedInferenceHeaders Parse(Dictionary<string, string>? configured, string scope)
    {
        if (configured is null or { Count: 0 }) return Empty;
        if (configured.Count > 32) throw Invalid(scope);
        var valid = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        using var request = new HttpRequestMessage();
        foreach (var (name, value) in configured)
        {
            if (name.Length is < 1 or > 128 || !name.All(IsToken) || Reserved(name) ||
                value is null || value.Length > 1024 || value.Any(static ch => ch is < ' ' or > '~') ||
                (value.Length > 0 && (value[0] == ' ' || value[^1] == ' ')) || IsCredentialValue(value) || !valid.TryAdd(name, value) ||
                !request.Headers.TryAddWithoutValidation(name, value)) throw Invalid(scope);
        }

        // Names are case-insensitive. Valid names contain no colon, and valid values contain no newline.
        var manifest = new StringBuilder("AIR forced inference headers v1\n");
        foreach (var (name, value) in valid.OrderBy(static pair => pair.Key, StringComparer.OrdinalIgnoreCase))
            manifest.Append(name.ToLowerInvariant()).Append(':').Append(value).Append('\n');
        return new(valid.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase),
            Convert.ToHexStringLower(SHA256.HashData(Encoding.ASCII.GetBytes(manifest.ToString()))));
    }

    internal void Apply(HttpRequestHeaders headers)
    {
        foreach (var (name, value) in fields)
        {
            headers.Remove(name);
            if (!headers.TryAddWithoutValidation(name, value))
                throw new InvalidOperationException("Could not project the configured inference header.");
        }
    }

    private static bool IsToken(char ch) => char.IsAsciiLetterOrDigit(ch) ||
        ch is '!' or '#' or '$' or '%' or '&' or '\'' or '*' or '+' or '-' or '.' or '^' or '_' or '`' or '|' or '~';

    private static bool Reserved(string name)
    {
        var lower = name.ToLowerInvariant();
        if (lower is "host" or "connection" or "keep-alive" or "te" or "trailer" or "transfer-encoding" or
            "upgrade" or "expect" or "forwarded" or "via" or "dpop" or
            "x-forwarded" or "x-original-url" or "x-rewrite-url" or "x-real-ip" ||
            lower.StartsWith("proxy-", StringComparison.Ordinal) || lower.StartsWith("content-", StringComparison.Ordinal) ||
            lower.StartsWith("x-forwarded-", StringComparison.Ordinal) || lower.StartsWith("x-air-", StringComparison.Ordinal) ||
            lower.StartsWith("x-inference-", StringComparison.Ordinal) || lower.StartsWith("x-arboreal-", StringComparison.Ordinal) ||
            lower.StartsWith("x-maya-", StringComparison.Ordinal)) return true;

        var normalized = string.Concat(lower.Where(char.IsAsciiLetterOrDigit));
        return normalized.Contains("authoriz", StringComparison.Ordinal) || normalized.Contains("authenticat", StringComparison.Ordinal) ||
            normalized.Contains("apikey", StringComparison.Ordinal) || normalized.Contains("accesskey", StringComparison.Ordinal) ||
            normalized.Contains("privatekey", StringComparison.Ordinal) || normalized.Contains("cookie", StringComparison.Ordinal) ||
            normalized.Contains("password", StringComparison.Ordinal) || normalized.Contains("secret", StringComparison.Ordinal) ||
            normalized.Contains("credential", StringComparison.Ordinal) || normalized.Contains("signature", StringComparison.Ordinal) ||
            normalized.Contains("token", StringComparison.Ordinal) ||
            lower.Split(['-', '_', '.']).Any(static part => part is "key" or "auth");
    }

    private static bool IsCredentialValue(string value) => value.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) ||
        value.StartsWith("Basic ", StringComparison.OrdinalIgnoreCase) || value.StartsWith("Digest ", StringComparison.OrdinalIgnoreCase) ||
        value.StartsWith("Negotiate ", StringComparison.OrdinalIgnoreCase) || value.StartsWith("NTLM ", StringComparison.OrdinalIgnoreCase) ||
        value.StartsWith("AWS4-HMAC-SHA256 ", StringComparison.OrdinalIgnoreCase);

    private static RouterConfigException Invalid(string scope) =>
        new($"{scope}.inference_headers requires distinct nonreserved HTTP field names and short, printable literal values.");
}
