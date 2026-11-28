using System.Globalization;
using System.Net.Http.Headers;

namespace Arboreal.InferenceRouter;

internal static class DirectChatRetryAfter
{
    private const long MaxMilliseconds = long.MaxValue / TimeSpan.TicksPerMillisecond;
    private static readonly DirectChatMetric s_missing = new("missing");
    private static readonly DirectChatMetric s_invalid = new("invalid");

    internal static DirectChatMetric ReadHeaders(HttpResponseHeaders headers, DirectChatScalar? mapped, DateTimeOffset observedAt)
    {
        var standard = ReadHeader(headers, "Retry-After", DirectChatScalarUnit.Seconds, observedAt, httpDate: true);
        return mapped is { Source: DirectChatScalarSource.Header } custom
            ? Greatest(standard, ReadHeader(headers, custom.Name, custom.Unit, observedAt, httpDate: false)) : standard;
    }

    internal static DirectChatMetric ReadBody(long value, DirectChatScalarUnit unit, DateTimeOffset observedAt)
    {
        try
        {
            return Available(unit switch
            {
                DirectChatScalarUnit.Seconds => checked(value * 1000),
                DirectChatScalarUnit.UnixSeconds => checked(value * 1000 - observedAt.ToUnixTimeMilliseconds()),
                DirectChatScalarUnit.UnixMilliseconds => checked(value - observedAt.ToUnixTimeMilliseconds()),
                _ => value,
            });
        }
        catch (OverflowException) { return s_invalid; }
    }

    internal static DirectChatMetric Greatest(DirectChatMetric first, DirectChatMetric second)
    {
        if (first.Value is { } earlier)
            return second.Value is { } later && later > earlier ? second : first;
        return second.Value is not null || first.State == "missing" ? second : first;
    }

    internal static TimeSpan Delay(DirectChatMetric evidence, TimeSpan fallback) =>
        evidence is { State: "available", Value: >= 0 and <= MaxMilliseconds }
            ? TimeSpan.FromTicks(evidence.Value.Value * TimeSpan.TicksPerMillisecond) : fallback;

    private static DirectChatMetric ReadHeader(HttpResponseHeaders headers, string name, DirectChatScalarUnit unit,
        DateTimeOffset observedAt, bool httpDate)
    {
        if (!headers.TryGetValues(name, out var values)) return s_missing;
        if (DirectChatMetrics.Single(values) is not { } text) return s_invalid;
        if (httpDate && RetryConditionHeaderValue.TryParse(text, out var parsed) && parsed.Date is { } date)
            return Available((decimal)(date - observedAt).Ticks / TimeSpan.TicksPerMillisecond);
        if (!text.All(char.IsAsciiDigit)) return s_invalid;
        if (!decimal.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var raw) || raw > decimal.MaxValue / 1000)
            return Available(MaxMilliseconds);
        return Available(unit switch
        {
            DirectChatScalarUnit.Seconds => raw * 1000,
            DirectChatScalarUnit.UnixSeconds => raw * 1000 - observedAt.ToUnixTimeMilliseconds(),
            DirectChatScalarUnit.UnixMilliseconds => raw - observedAt.ToUnixTimeMilliseconds(),
            _ => raw,
        });
    }

    private static DirectChatMetric Available(decimal milliseconds) =>
        new("available", (long)Math.Clamp(decimal.Ceiling(milliseconds), 0, MaxMilliseconds));
}
