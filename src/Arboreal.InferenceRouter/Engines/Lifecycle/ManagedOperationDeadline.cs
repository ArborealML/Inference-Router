namespace Arboreal.InferenceRouter.Lifecycle;

// Optional on the wire for a legacy peer. The leaf still applies its own configured limit.
internal sealed record ManagedOperationDeadline(DateTimeOffset IssuedAt, int TimeoutMs)
{
    internal const int DefaultMilliseconds = 300_000;
    internal const int LegacyMilliseconds = 120_000;
    private static readonly TimeSpan ClockSkew = TimeSpan.FromSeconds(1);

    internal bool IsValidFor(DateTimeOffset deadline) => IssuedAt.Offset == TimeSpan.Zero && TimeoutMs > 0 &&
        deadline > IssuedAt && deadline - IssuedAt <= TimeSpan.FromMilliseconds(TimeoutMs);

    internal static DateTimeOffset? Resolve(DateTimeOffset now, int timeoutMs, DateTimeOffset? earlier = null)
    {
        var duration = TimeSpan.FromMilliseconds(timeoutMs);
        if (timeoutMs <= 0 || now > DateTimeOffset.MaxValue - duration || earlier <= now) return null;
        var host = now + duration;
        return earlier is { } cutoff && cutoff < host ? cutoff.ToUniversalTime() : host;
    }

    internal static bool MatchesTuningPolicy(int? lease, int? current) => lease is { } duration
        ? duration == current
        : current is null or >= LegacyMilliseconds;

    internal static bool AllowsNew(ManagerOffer offer, DateTimeOffset now, int configuredTimeoutMs)
    {
        if (configuredTimeoutMs <= 0 || offer.Deadline <= now) return false;
        var limit = TimeSpan.FromMilliseconds(configuredTimeoutMs);
        if (offer.HostDeadline is { } policy)
            return policy.IsValidFor(offer.Deadline) && policy.IssuedAt - now <= ClockSkew &&
                offer.Deadline - policy.IssuedAt <= limit && offer.Deadline - now <= limit + ClockSkew;

        // A legacy offer does not attest its starting time. A host configured below the
        // old writer's issuance window requires the negotiated deadline for a new effect.
        return configuredTimeoutMs >= LegacyMilliseconds && offer.Deadline - now <=
            TimeSpan.FromMilliseconds(Math.Min(configuredTimeoutMs, DefaultMilliseconds));
    }
}
