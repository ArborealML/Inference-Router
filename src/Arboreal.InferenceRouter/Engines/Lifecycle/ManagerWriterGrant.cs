using System.Buffers.Binary;
using System.Security.Cryptography;

namespace Arboreal.InferenceRouter.Lifecycle;

internal sealed record ManagerDelegationAuthority(Guid CommercialDomain, string SigningKeySha256)
{
    internal bool IsValid() => CommercialDomain != Guid.Empty && OperationHeadProtocol.IsCanonicalDigest(SigningKeySha256);
}

internal sealed record ManagerWriterIncarnation(long RecoveryEpoch, Guid Ingress, Guid CommercialDomain,
    Guid CommercialEpoch, string ManifestSha256)
{
    internal bool IsValid(Guid writer) => RecoveryEpoch > 0 && Ingress == IngressFor(writer, RecoveryEpoch) &&
        CommercialDomain != Guid.Empty && CommercialEpoch != Guid.Empty && OperationHeadProtocol.IsCanonicalDigest(ManifestSha256);

    internal static Guid IngressFor(Guid writer, long epoch)
    {
        Span<byte> identity = stackalloc byte[24];
        writer.TryWriteBytes(identity, bigEndian: true, out _);
        BinaryPrimitives.WriteInt64BigEndian(identity[16..], epoch);
        Span<byte> digest = stackalloc byte[SHA256.HashSizeInBytes];
        SHA256.HashData(identity, digest);
        return new Guid(digest[..16], bigEndian: true);
    }
}

internal sealed record ManagerWriterGrant(ManagerAuthorityBinding Authority, ManagerWriterIncarnation Incarnation,
    string RouterLeafSha256, DateTimeOffset ValidFrom, DateTimeOffset ExpiresAt)
{
    internal bool IsValid() => Authority is { } authority && authority.IsValid() && Incarnation is { } incarnation &&
        incarnation.IsValid(authority.Writer) && OperationHeadProtocol.IsCanonicalDigest(RouterLeafSha256) &&
        ValidFrom.Offset == TimeSpan.Zero && ExpiresAt.Offset == TimeSpan.Zero && ExpiresAt > ValidFrom &&
        ExpiresAt - ValidFrom <= TimeSpan.FromMinutes(5);

    internal bool IsCurrent(DateTimeOffset now) => ValidFrom <= now && now < ExpiresAt;

    internal bool Advances(ManagerWriterGrant previous) => Authority == previous.Authority &&
        Incarnation.CommercialDomain == previous.Incarnation.CommercialDomain && RouterLeafSha256 == previous.RouterLeafSha256 &&
        (Incarnation == previous.Incarnation ? ExpiresAt > previous.ExpiresAt :
            Incarnation.RecoveryEpoch > previous.Incarnation.RecoveryEpoch && Incarnation.CommercialEpoch != previous.Incarnation.CommercialEpoch);
}

internal sealed record SignedManagerWriterGrant(ManagerWriterGrant Grant, string Signature);

internal sealed record ManagerOfferAuthorization(ManagerWriterIncarnation Writer, Guid PolicyStore, string Owner,
    string Group, long PolicyRevision, string ScopeSha256)
{
    internal bool IsValidFor(Guid writer) => Writer is { } incarnation && incarnation.IsValid(writer) &&
        PolicyStore != Guid.Empty && OwnedPrivatePolicy.IsIdentifier(Owner) && Guid.TryParseExact(Group, "N", out var group) &&
        group.ToString("N") == Group && PolicyRevision > 0 && OperationHeadProtocol.IsCanonicalDigest(ScopeSha256);
}
