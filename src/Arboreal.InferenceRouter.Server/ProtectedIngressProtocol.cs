using System.Globalization;
using System.Net;

namespace Arboreal.InferenceRouter.Server;

internal sealed record ProtectedIngressListener(string Address, int Port)
{
    internal bool IsValid() => IPAddress.TryParse(Address, out _) && Port is > 0 and <= 65535;
}

internal static class ProtectedIngressProtocol
{
    internal const string Forward = "X-Air-Forwarded-Ingress";
    internal const string Accepted = "X-Air-Accepted-Ticket";
    internal const string Refused = "X-Air-Admission-Refused";
    internal const string RefusalVersion = "1";
    internal const string Group = "X-Inference-Policy-Group";
    internal const string Ticket = "X-Inference-Ticket";
    internal const string NumericContext = "X-Inference-Context";
    internal const string ContextProtocol = "X-Air-Context-Protocol";
    internal const string ContextVersion = "numeric-floor-v1";
    internal const string CostProtocol = "X-Air-Cost-Protocol";
    internal const string CostVersion = "usd-micro-v1";
    internal const string AutomaticContextVersion = "numeric-fit-v2";
    internal const string AutomaticContextPrefix = "v2:";
    internal static readonly string[] RequestHeaders = [Group, "X-Inference-Thread", "X-Inference-Priority",
        "X-Inference-Profile", "X-Inference-Required-Context", NumericContext, "Last-Event-ID"];
    internal static readonly string[] ResponseHeaders = [Group, Ticket, ContextProtocol, CostProtocol, "Cache-Control"];

    internal static bool IsInference(HttpRequest request) => HttpMethods.IsPost(request.Method) &&
        request.Path.Value is "/v1/chat/completions" or "/v1/completions" && !request.QueryString.HasValue;

    internal static bool IsSensitivityControl(HttpRequest request) => HttpMethods.IsPost(request.Method) &&
        request.Path.Value is "/admin/policy/sensitivity" or "/admin/policy/sensitivity/intent" or "/admin/policy/sensitivity/lower" && !request.QueryString.HasValue;

    internal static bool IsRootBinding(HttpRequest request) => HttpMethods.IsPost(request.Method) &&
        request.Path.Value == "/admin/policy/root" && !request.QueryString.HasValue &&
        request.ContentLength is not > 0 && !request.Headers.ContainsKey("Transfer-Encoding");

    internal static bool Allows(HttpRequest request)
    {
        if (IsInference(request) || IsSensitivityControl(request) || IsRootBinding(request)) return true;
        var get = HttpMethods.IsGet(request.Method);
        if (get && request.Path.Value is "/v1/models" or "/admin/catalog" or "/admin/status")
            return !request.QueryString.HasValue;
        if (get && request.Path == "/admin/events") return request.QueryString.Value is not { Length: > 1024 };
        if (!request.Path.StartsWithSegments("/admin/tickets", StringComparison.Ordinal, out var rest) ||
            rest.Value is not { } suffix || suffix.Length is < 2 or > 41) return false;
        var ticket = suffix.AsSpan(1);
        var events = ticket.EndsWith("/events", StringComparison.Ordinal);
        if (events) ticket = ticket[..^7];
        return IsTicket(ticket) && (events ? get && request.QueryString.Value is not { Length: > 1024 }
            : (get || HttpMethods.IsDelete(request.Method)) && !request.QueryString.HasValue);
    }

    internal static string Stamp(Guid writer, Guid ingress, DateTimeOffset deadline) =>
        FormattableString.Invariant($"{writer:N}:{ingress:N}:{deadline.ToUnixTimeMilliseconds()}");

    internal static TimeSpan? Remaining(string stamp, Guid writer, Guid ingress, DateTimeOffset now, TimeSpan skew)
    {
        var value = stamp.AsSpan();
        if (value.Length is < 67 or > 81 || value[32] != ':' || value[65] != ':' ||
            !Guid.TryParseExact(value[..32], "N", out var boundWriter) || boundWriter != writer ||
            !Guid.TryParseExact(value[33..65], "N", out var boundIngress) || boundIngress != ingress ||
            !long.TryParse(value[66..], NumberStyles.None, CultureInfo.InvariantCulture, out var deadline) ||
            deadline > DateTimeOffset.MaxValue.ToUnixTimeMilliseconds()) return null;
        return DateTimeOffset.FromUnixTimeMilliseconds(deadline) - now - skew;
    }

    internal static bool IsTicket(ReadOnlySpan<char> value)
    {
        if (value.Length is < 14 or > 27 || value[0] != 't' || value[^5] != '-') return false;
        for (var index = 1; index < value.Length; index++)
            if (index != value.Length - 5 && value[index] is not (>= '0' and <= '9' or >= 'a' and <= 'f')) return false;
        return true;
    }
}
