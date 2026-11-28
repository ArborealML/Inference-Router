using System.Buffers.Binary;
using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text.Json.Serialization;

namespace Arboreal.InferenceRouter.Lifecycle;

internal enum ManagerOfferKind { Activate = 1, Dispatch }
internal enum ManagerReplyKind { Accepted = 1, Known, Conflict, Refused, Fenced, Unknown, AdoptionCompacted }
internal enum ManagerEffect { Pending = 1, Possible, Ready, NoEffect, Failed, Ended }
internal enum ManagerDelivery { Pending = 1, Delivered, Departed }
internal enum ManagerRetirement { Pending = 1, NoUse, Retired }

internal sealed record ManagerAuthorityBinding(Guid Manager, string Domain, long Generation, Guid Writer)
{
    internal bool IsValid() => Manager != Guid.Empty && HeadReadScope.IsName(Domain) && Generation > 0 && Writer != Guid.Empty;

    internal bool Covers(HostReservationScope scope) => IsValid() && scope.Enrollment is { } enrollment &&
        enrollment.Group == Domain && enrollment.Generation == Generation;
}

internal sealed record ManagerOffer(ManagerAuthorityBinding Authority, Guid Operation, long Sequence, string Ticket,
    ManagerOfferKind Kind, VerifiedDispatchTarget Recipe, VerifiedInstanceRoute? Route, long CredentialEpoch,
    int BodyLength, string BodyDigest, DateTimeOffset Deadline,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool RetainProofUntilAdopted = false,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] ManagerOfferAuthorization? Authorization = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] TuningSampleBinding? Tuning = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] ManagedOperationDeadline? HostDeadline = null)
{
    internal bool IsValid() => Authority is { } authority && authority.IsValid() && Sequence is > 0 and < long.MaxValue &&
        Operation == RemoteManagerProtocol.OperationFor(authority, Sequence) &&
        Ticket is { Length: > 0 and <= 80 } && Ticket.All(static value => char.IsAsciiLetterOrDigit(value) || value is '-' or '_') &&
        Enum.IsDefined(Kind) && (Tuning is null || Kind == ManagerOfferKind.Dispatch && Tuning.IsValid()) && Recipe is { } recipe && HeadReadScope.IsName(recipe.Engine) &&
        HeadReadScope.IsName(recipe.Model) && HeadReadScope.IsName(recipe.Tier) && OperationHeadProtocol.IsCanonicalDigest(recipe.PlanDigest) &&
        VerifiedDispatchEnvelope.IsHttpEndpoint(recipe.Endpoint) && recipe.Endpoint.AbsoluteUri.Length <= 512 &&
        CredentialEpoch > 0 && BodyLength is > 0 and <= RemoteManagerProtocol.MaximumBody &&
        OperationHeadProtocol.IsCanonicalDigest(BodyDigest) && Deadline.Offset == TimeSpan.Zero &&
        (HostDeadline is null || HostDeadline.IsValidFor(Deadline)) &&
        (Authorization is null || RetainProofUntilAdopted && Authorization.IsValidFor(authority.Writer)) &&
        (Kind == ManagerOfferKind.Activate ? Route is null : Route is { } route && Fits(route));

    internal bool Fits(VerifiedInstanceRoute route) => Recipe.Matches(route) && route.HostGroup == Authority.Domain &&
        route.EnrollmentGeneration == Authority.Generation && route.ContainerId.Length <= 128 &&
        route.ServingIncarnation.Length <= 128;

    internal bool BindsDispatchBody(ReadOnlySpan<byte> body) => Kind == ManagerOfferKind.Dispatch && body.Length == BodyLength &&
        Convert.ToHexString(SHA256.HashData(body)).Equals(BodyDigest, StringComparison.Ordinal);
}

internal sealed record ManagerDisposition(ManagerOffer Offer, ManagerEffect Effect, ManagerDelivery Delivery,
    ManagerRetirement Retirement, bool CancelRequested, VerifiedInstanceRoute? ReadyRoute, DateTimeOffset? SettledAt,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool ProofAdopted = false,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] ManagerProofSeal? Seal = null)
{
    internal bool IsSettled => SettledAt is not null;
}

internal sealed record ManagerProofSeal(Guid IssuerEpoch, string SignerSha256, string Signature);

internal sealed record ManagerOfferReply(ManagerReplyKind Outcome, ManagerDisposition? Disposition = null);
internal sealed record ManagerSignal(ManagerOffer Offer, ManagerDelivery? Delivery,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] ManagerDisposition? AdoptedProof = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] ManagerWriterIncarnation? CurrentWriter = null);
internal sealed record ManagerRouteInventory(ManagerAuthorityBinding Authority, long SequenceFloor, long HighestSequence,
    VerifiedInstanceRoute? Route, VerifiedDispatchTarget? ResidentRecipe, int AvailableSlots, int TotalSlots, long Context,
    long CredentialEpoch, bool AcceptingOperations = true,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? AvailableAdoptionSignerSha256 = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] ManagerWriterIncarnation? CurrentWriter = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? TuningCapabilitySha256 = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? ManagedOperationTimeoutMs = null);

internal sealed record ManagerOperationWindow(ManagerAuthorityBinding Authority, long SequenceFloor, long HighestSequence,
    ImmutableArray<ManagerDisposition> Records,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? AdoptionSignerSha256 = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] ManagerWriterGrant? WriterGrant = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] ManagerDelegationAuthority? DelegationAuthority = null)
{
    internal bool IsValidFor(HostReservationScope scope) => Authority is { } authority && authority.Covers(scope) &&
        SequenceFloor >= 0 && HighestSequence >= SequenceFloor && !Records.IsDefault && Records.Length <= RemoteManagerProtocol.RecordLimit &&
        (AdoptionSignerSha256 is null || OperationHeadProtocol.IsCanonicalDigest(AdoptionSignerSha256)) &&
        (DelegationAuthority is null || DelegationAuthority.IsValid() && AdoptionSignerSha256 is not null) &&
        (WriterGrant is null || WriterGrant.Authority == authority && WriterGrant.IsValid() &&
            WriterGrant.Incarnation.CommercialDomain == DelegationAuthority?.CommercialDomain);
}

internal static class RemoteManagerProtocol
{
    internal const int MaximumMetadata = 16 * 1024;
    internal const int MaximumBody = 2 * 1024 * 1024;
    internal const int RecordLimit = 128;
    internal static readonly TimeSpan Retention = TimeSpan.FromMinutes(10);

    // Bind operation identity to the durable sequence. An evicted UUID cannot be
    // presented again with a different sequence to get through the replay floor.
    internal static Guid OperationFor(ManagerAuthorityBinding authority, long sequence)
    {
        Span<byte> input = stackalloc byte[48];
        authority.Manager.TryWriteBytes(input);
        authority.Writer.TryWriteBytes(input[16..]);
        BinaryPrimitives.WriteInt64BigEndian(input[32..], authority.Generation);
        BinaryPrimitives.WriteInt64BigEndian(input[40..], sequence);
        Span<byte> digest = stackalloc byte[32];
        SHA256.HashData(input, digest);
        return new Guid(digest[..16]);
    }
}

[JsonSourceGenerationOptions(IgnoreReadOnlyProperties = true,
    UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow, AllowDuplicateProperties = false,
    RespectNullableAnnotations = true, RespectRequiredConstructorParameters = true)]
[JsonSerializable(typeof(ManagerOffer))]
[JsonSerializable(typeof(ManagerOfferReply))]
[JsonSerializable(typeof(ManagerSignal))]
[JsonSerializable(typeof(ManagerDisposition))]
[JsonSerializable(typeof(ManagerRouteInventory))]
[JsonSerializable(typeof(SignedManagerWriterGrant))]
[JsonSerializable(typeof(ManagerWriterGrant))]
internal sealed partial class RemoteManagerJson : JsonSerializerContext;
