using System.Collections.Frozen;
using System.Security.Cryptography;
using System.Text.Json.Serialization;

namespace Arboreal.InferenceRouter;

internal enum SubscriptionMeter { WeeklyInput = 1, WeeklyOutput, MonthlyInput, MonthlyOutput, ListPriceBackstop }
internal enum SubscriptionAvailability { Unknown, Measured, Inapplicable }
internal enum SubscriptionMode { PreferIncluded = 1, IncludedOnly }
internal enum SubscriptionDisposition { Unknown, Included, Metered, IncludedPlusFees }
internal enum SubscriptionPrediction { NotEnrolled, Included, PaidOverflow }

// A factor can be omitted only when the verified provider catalog documents its default.
internal sealed record SubscriptionRoute(string Provider, string Model, int? FactorMilli, bool DocumentedOmission = false)
{
    internal int? Factor => FactorMilli is > 0 and <= 1_000_000 && !DocumentedOmission ? FactorMilli :
        FactorMilli is null && DocumentedOmission ? 1000 : null;
}

internal sealed record SubscriptionPlan(string Account, SubscriptionMode Mode, bool VerifiedNoOverage, SubscriptionRoute[] Routes);

internal sealed record SubscriptionWindow(SubscriptionMeter Meter, string Epoch, DateTimeOffset StartsAt,
    DateTimeOffset ResetsAt, SubscriptionAvailability Availability, long? Remaining)
{
    internal bool Valid => Enum.IsDefined(Meter) && OwnedPrivatePolicy.IsIdentifier(Epoch) &&
        StartsAt.Offset == TimeSpan.Zero && ResetsAt.Offset == TimeSpan.Zero && StartsAt < ResetsAt &&
        (ResetsAt - StartsAt).TotalDays <= 45 && (Availability switch
        {
            SubscriptionAvailability.Measured => Remaining is >= 0,
            SubscriptionAvailability.Unknown or SubscriptionAvailability.Inapplicable => Remaining is null,
            _ => false,
        });

    internal bool Current(DateTimeOffset now) => StartsAt <= now && now < ResetsAt;
}

// Coverage is explicit and per meter. For a request-start reading its reporter is excluded
// even if a later receipt says it physically retired or was financially settled.
internal sealed record SubscriptionObservation(long Revision, SubscriptionWindow Window, Guid? ReportingAttempt,
    Guid[] CoveredAttempts)
{
    private readonly FrozenSet<Guid> _coverage = (CoveredAttempts ?? []).ToFrozenSet();
    internal bool Valid => Revision > 0 && Window is { Valid: true } && ReportingAttempt != Guid.Empty &&
        CoveredAttempts is { Length: <= 1024 } && CoveredAttempts.All(attempt => attempt != Guid.Empty && attempt != ReportingAttempt) &&
        CoveredAttempts.Distinct().Count() == CoveredAttempts.Length;
    internal bool Covers(Guid attempt) => _coverage.Contains(attempt);
}

// A partial observation is evidence of a component. Only complete attribution can
// narrow the total charged to its epoch or exclude every other epoch for this meter.
internal sealed record SubscriptionUsage(SubscriptionMeter Meter, string Epoch, long Consumed,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool CompleteExclusive = false)
{
    internal bool Valid => Enum.IsDefined(Meter) && OwnedPrivatePolicy.IsIdentifier(Epoch) && Consumed >= 0;
}

// The external authority verifies the individual provider log and the original binding.
// Missing fee/cache/reasoning data is distinct from a reported zero.
internal sealed record SubscriptionSettlement(Guid Attempt, string BindingStamp, SubscriptionDisposition Disposition,
    SubscriptionUsage[] Usage, long? CachedInputTokens = null, long? ReasoningTokens = null, long? FeesMicroUsd = null)
{
    internal bool Valid => Attempt != Guid.Empty && CommercialSubscription.IsDigest(BindingStamp) && Enum.IsDefined(Disposition) &&
        Usage is { Length: <= 10 } && Usage.All(static row => row is { Valid: true }) &&
        Usage.GroupBy(static row => row.Meter).All(meter => meter.Count() <= 2 &&
            (meter.Count() == 1 || meter.All(static row => !row.CompleteExclusive) &&
                meter.Select(static row => row.Epoch).Distinct(StringComparer.Ordinal).Count() == meter.Count())) &&
        CachedInputTokens is not < 0 &&
        ReasoningTokens is not < 0 && FeesMicroUsd is not < 0 &&
        (Disposition switch
        {
            SubscriptionDisposition.Included => FeesMicroUsd == 0,
            SubscriptionDisposition.IncludedPlusFees => FeesMicroUsd is > 0,
            _ => true,
        });
}

internal sealed record SubscriptionUpdate(string Account, string EvidenceId, SubscriptionObservation? Observation = null,
    SubscriptionSettlement? Settlement = null)
{
    internal bool Valid => OwnedPrivatePolicy.IsIdentifier(Account) && OwnedPrivatePolicy.IsIdentifier(EvidenceId) &&
        (Observation is { Valid: true } && Settlement is null || Observation is null && Settlement is { Valid: true });
}

internal sealed record SubscriptionIngress(string Account, string Stamp);
internal interface ICommercialSubscriptionWriter
{
    // The protected session publishes restrictive ingress before accepting another write.
    // TryConsumeForCredential also checks it atomically under the authority's credential gate.
    bool IsSubscriptionCurrent(string account);
    ValueTask<IReadOnlyList<SubscriptionIngress>> ReadPendingSubscriptionsAsync(CancellationToken cancellationToken);
    ValueTask<bool> VerifySubscriptionAsync(SubscriptionUpdate update, CancellationToken cancellationToken);
    ValueTask<bool> AcknowledgeSubscriptionAsync(SubscriptionIngress ingress, CommercialSpendHead confirmed,
        CancellationToken cancellationToken);
}

internal sealed record SubscriptionObservationRecord(SubscriptionObservation Observation, string Stamp);
internal sealed record SubscriptionAccountState(string PlanStamp, SubscriptionObservationRecord[] Windows);
internal sealed record SubscriptionCommitment(SubscriptionMeter Meter, string Epoch, long Maximum);
internal sealed record SubscriptionAttemptRecord(SubscriptionQuote Quote, SubscriptionPrediction Prediction, SubscriptionCommitment[] Commitments,
    SubscriptionSettlement? Settlement = null, string? SettlementStamp = null, bool ProviderStartObserved = false);

internal sealed record SubscriptionQuote(string PlanStamp, string BodySha256, int InputTokens, int OutputTokens, int FactorMilli,
    long WeightedInput, long WeightedOutput, long ListPriceMicroUsd, long MaximumFeesMicroUsd)
{
    internal long MaximumFor(SubscriptionMeter meter) => meter switch
    {
        SubscriptionMeter.WeeklyInput or SubscriptionMeter.MonthlyInput => WeightedInput,
        SubscriptionMeter.WeeklyOutput or SubscriptionMeter.MonthlyOutput => WeightedOutput,
        _ => ListPriceMicroUsd,
    };
}

internal static class CommercialSubscription
{
    internal static readonly SubscriptionMeter[] Meters = Enum.GetValues<SubscriptionMeter>();

    internal static bool IsDigest(string? value) => value is { Length: 64 } && value.All(static ch => ch is >= '0' and <= '9' or >= 'a' and <= 'f');

    internal static SubscriptionIngress Ingress(SubscriptionUpdate update) => new(update.Account,
        Convert.ToHexStringLower(SHA256.HashData(System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(update,
            CommercialSpendJson.Default.SubscriptionUpdate))));

    internal static string PlanManifest(SubscriptionPlan plan) => "commercial-subscription-v1\n" +
        System.Text.Json.JsonSerializer.Serialize(plan with
        {
            Routes = plan.Routes.OrderBy(static row => row.Provider, StringComparer.Ordinal)
                .ThenBy(static row => row.Model, StringComparer.Ordinal).ToArray(),
        }, CommercialSpendJson.Default.SubscriptionPlan);

    internal static long? RoundUp(UInt128 value, uint denominator)
    {
        var amount = value / denominator + (value % denominator == 0 ? 0u : 1u);
        return amount <= long.MaxValue ? (long)amount : null;
    }
}
