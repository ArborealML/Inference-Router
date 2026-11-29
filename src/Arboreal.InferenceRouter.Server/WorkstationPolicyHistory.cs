using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace Arboreal.InferenceRouter.Server;

internal sealed record WorkstationPolicyHistory(int Version, int Count, string Sha256)
{
    private const int CurrentVersion = 1;

    internal bool IsValid(long sequence) => Version == CurrentVersion &&
        Count is >= 0 and <= OwnedPolicyStore.MaxGroupOperations && Count < sequence &&
        Sha256 is { Length: 64 } && Sha256.All(static ch => ch is >= 'a' and <= 'f' or >= '0' and <= '9');

    internal static WorkstationPolicyHistory Capture(ReadOnlySpan<OwnedPolicyStore.MutationRecord> operations)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData("AIR workstation group operation history\0v1\0"u8);
        Span<byte> name = stackalloc byte[97]; // One length byte followed by the ASCII identifier.
        Span<byte> fields = stackalloc byte[37];
        foreach (var record in operations)
        {
            name[0] = (byte)Encoding.ASCII.GetBytes(record.Operation, name[1..]);
            hash.AppendData(name[..(name[0] + 1)]);
            BinaryPrimitives.WriteInt64BigEndian(fields, record.ExpectedRevision);
            BinaryPrimitives.WriteInt64BigEndian(fields[8..], record.Revision);
            BinaryPrimitives.WriteInt32BigEndian(fields[16..], record.PossibleExposures);
            fields[20] = record.Lowered ? (byte)1 : (byte)0;
            _ = record.Grant.TryWriteBytes(fields[21..], bigEndian: true, out _);
            hash.AppendData(fields);
        }
        return new(CurrentVersion, operations.Length, Convert.ToHexStringLower(hash.GetHashAndReset()));
    }

    internal static OwnedConfirmedGroupPolicy? Apply(OwnedConfirmedGroupPolicy prior, OwnedPolicyStore.MutationRecord record, Guid loweringGrant)
    {
        bool sensitive = !record.Lowered;
        bool changed = sensitive != prior.Sensitive;
        if (!sensitive && !changed || record.ExpectedRevision != prior.Revision ||
            (changed ? prior.Revision == long.MaxValue || record.Revision != prior.Revision + 1 : record.Revision != prior.Revision) ||
            record.Grant != (sensitive ? Guid.Empty : loweringGrant) ||
            (sensitive && changed ? record.PossibleExposures is < 0 or > OwnedPolicyStore.MaxGroupIntents : record.PossibleExposures != 0))
            return null;
        return new(record.Revision, sensitive);
    }
}
