using System.Text.Json.Serialization;

namespace Arboreal.InferenceRouter.Lifecycle;

internal sealed record BrokerAnchorHead(HostReservationScope Scope, long Revision, string Digest)
{
    internal bool IsValidFor(HostReservationScope scope) =>
        Scope == scope && Revision >= 0 && OperationHeadProtocol.IsCanonicalDigest(Digest);
}

internal sealed record BrokerAnchorRequest(int Version, string Purpose, string Operation, HostReservationScope Scope,
    string Nonce, BrokerAnchorHead? Predecessor, BrokerAnchorHead? Next,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] SupervisedLaunchJournalHead? Initial = null)
{
    internal bool IsValidFor(HostReservationScope scope) =>
        Purpose == BrokerAnchorProtocol.Purpose && Scope == scope && OperationHeadProtocol.IsCanonicalDigest(Nonce) &&
        (Version == BrokerAnchorProtocol.FirstResidentVersion ? IsFirstResidentRequest(scope) :
        Version == BrokerAnchorProtocol.Version && Initial is null &&
        (Operation == OperationHeadProtocol.Read
            ? Predecessor is null && Next is null
            : Operation == OperationHeadProtocol.CompareAdvance &&
              Predecessor is { Revision: < long.MaxValue } predecessor && predecessor.IsValidFor(scope) &&
              Next is { } next && next.IsValidFor(scope) && next.Revision == predecessor.Revision + 1));

    private bool IsFirstResidentRequest(HostReservationScope scope) =>
        Predecessor is { Revision: -1 } marker && marker.Scope == scope &&
        OperationHeadProtocol.IsCanonicalDigest(marker.Digest) &&
        (Operation == OperationHeadProtocol.Read ? Initial is null && Next is null :
            Operation == BrokerAnchorProtocol.Install && Initial is { Revision: SupervisedLaunchJournal.LastRevision } initial &&
            OperationHeadProtocol.IsHeadFor(initial, scope, OperationHeadProtocol.SuccessorVersion) &&
            Next is { Revision: 0 } next && next.IsValidFor(scope));
}

internal sealed record BrokerAnchorReply(BrokerAnchorRequest Request, string Outcome, BrokerAnchorHead? Head)
{
    internal bool Matches(BrokerAnchorRequest request) => Request == request &&
        (request.Operation == OperationHeadProtocol.Read
            ? Outcome == OperationHeadProtocol.Current && Head is not null && Head.IsValidFor(request.Scope) ||
              request.Version == BrokerAnchorProtocol.FirstResidentVersion &&
              Outcome == BrokerAnchorProtocol.NeverProvisioned && Head == request.Predecessor
            : Outcome == OperationHeadProtocol.Refused && Head is null ||
              Outcome == OperationHeadProtocol.Applied && Head is not null && Head == request.Next);
}

internal sealed record BrokerAnchorSnapshot(int Version, string Purpose, HostReservationScope Scope, long Revision, string Digest)
{
    internal BrokerAnchorHead Head => new(Scope, Revision, Digest);

    internal bool IsValidFor(HostReservationScope scope) =>
        Version == BrokerAnchorProtocol.Version && Purpose == BrokerAnchorProtocol.Purpose && Head.IsValidFor(scope);

    internal bool IsPristineFor(HostReservationScope scope) => Version == BrokerAnchorProtocol.FirstResidentVersion &&
        Purpose == BrokerAnchorProtocol.Purpose && Scope == scope && Revision == -1 &&
        OperationHeadProtocol.IsCanonicalDigest(Digest);

    internal static BrokerAnchorSnapshot FromHead(BrokerAnchorHead head) =>
        new(BrokerAnchorProtocol.Version, BrokerAnchorProtocol.Purpose, head.Scope, head.Revision, head.Digest);

    internal static BrokerAnchorSnapshot Pristine(HostReservationScope scope, string approvalDigest) =>
        new(BrokerAnchorProtocol.FirstResidentVersion, BrokerAnchorProtocol.Purpose, scope, -1, approvalDigest);
}

[JsonSourceGenerationOptions(IgnoreReadOnlyProperties = true, UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
    AllowDuplicateProperties = false, RespectNullableAnnotations = true, RespectRequiredConstructorParameters = true)]
[JsonSerializable(typeof(BrokerAnchorRequest))]
[JsonSerializable(typeof(BrokerAnchorReply))]
[JsonSerializable(typeof(BrokerAnchorSnapshot))]
internal sealed partial class BrokerAnchorJsonContext : JsonSerializerContext;

internal static class BrokerAnchorProtocol
{
    internal const int Version = 1;
    internal const int FirstResidentVersion = 2;
    internal const string Install = "InstallFirstResident";
    internal const string NeverProvisioned = "NeverProvisioned";
    internal const string Purpose = "ServingBroker";
}
