using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Microsoft.Win32.SafeHandles;

namespace Arboreal.InferenceRouter.Lifecycle;

internal sealed record AnchoredSnapshot<T>(T Record, ServingBrokerHead Head) where T : class;

// Both authorities anchor the exact bytes under distinct commissioned scopes. The
// anchor format commits scope, revision and digest independently of the record type.
internal sealed class AnchoredSnapshotFile<T>(HostReservationScope scope, string recordsPath, IServingBrokerAnchor anchor,
    Func<IDisposable> enterFence, JsonTypeInfo<T> json, Func<T, long, bool> validates, Func<T, string?> predecessor,
    bool readOnly = false) where T : class
{
    private const int MaximumPayload = 1024 * 1024;
    private const UnixFileMode SnapshotMode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead;
    private readonly Lock _access = new();

    internal AnchoredSnapshot<T>? Read(bool followNewerHead = false)
    {
        lock (_access)
        {
            try
            {
                // A reader authenticates the pointer before and after reading its slot.
                using var fence = readOnly ? null : enterFence();
                return readOnly && followNewerHead ? ReadFollowingAdvance() : ReadAnchored();
            }
            catch (Exception error) when (OperationHeadTransport.IsUnavailable(error)) { return null; }
        }
    }

    internal AnchoredSnapshot<T>? Advance(ServingBrokerHead prior, T next)
    {
        if (readOnly || prior.Scope != scope || prior.Revision is < 0 or long.MaxValue ||
            !validates(next, prior.Revision + 1) || predecessor(next) != prior.Digest) return null;
        var payload = JsonSerializer.SerializeToUtf8Bytes(next, json);
        if (payload.Length > MaximumPayload) return null;
        var nextHead = new ServingBrokerHead(scope, prior.Revision + 1, Convert.ToHexString(SHA256.HashData(payload)));
        lock (_access)
        {
            try
            {
                using var fence = enterFence();
                if (ReadAnchored()?.Head != prior) return null;
                WriteAlternate(nextHead, payload);

                // The preceding slot remains authoritative until the external CAS. An
                // unavailable or lost receipt needs fresh corroboration of the exact head.
                try { _ = anchor.TryAdvance(prior, nextHead); }
                catch (Exception error) when (OperationHeadTransport.IsUnavailable(error)) { }
                return ReadAnchored() is { } accepted && accepted.Head == nextHead ? accepted : null;
            }
            catch (Exception error) when (OperationHeadTransport.IsUnavailable(error)) { return null; }
        }
    }

    internal bool InstallFirst(T record, Func<bool> isPristine, Func<ServingBrokerHead, bool> install)
    {
        if (readOnly || !validates(record, 0) || predecessor(record) is not null) return false;
        var payload = JsonSerializer.SerializeToUtf8Bytes(record, json);
        if (payload.Length > MaximumPayload) return false;
        var candidate = new ServingBrokerHead(scope, 0, Convert.ToHexString(SHA256.HashData(payload)));
        lock (_access)
        {
            using var fence = enterFence();
            if (!isPristine()) return ReadAnchored()?.Head == candidate;
            using (var pristine = new FileStream(recordsPath, FileMode.Open, FileAccess.Read, FileShare.Read))
                if (pristine.Length != 0) return false;
            if (ReadSlot(candidate) is null) WriteAlternate(candidate, payload, FileMode.CreateNew);

            // A lost reply is resolved only by the same candidate. Existing unanchored
            // bytes can be completed if they are exact; crossed bytes are never replaced.
            try { _ = install(candidate); }
            catch (Exception error) when (OperationHeadTransport.IsUnavailable(error)) { }
            return ReadAnchored()?.Head == candidate;
        }
    }

    private void WriteAlternate(ServingBrokerHead next, byte[] payload, FileMode mode = FileMode.Create)
    {
        var path = SlotPath(next.Revision);
        var options = new FileStreamOptions { Mode = mode, Access = FileAccess.Write, Share = FileShare.None };
        if (OperatingSystem.IsLinux()) options.UnixCreateMode = File.GetUnixFileMode(recordsPath) & SnapshotMode;
        using (var slot = new FileStream(path, options))
        {
            if (OperatingSystem.IsLinux()) File.SetUnixFileMode(slot.SafeFileHandle, options.UnixCreateMode!.Value);
            Span<byte> length = stackalloc byte[sizeof(int)];
            BinaryPrimitives.WriteInt32BigEndian(length, payload.Length);
            slot.Write(length);
            slot.Write(payload);
            slot.Flush(flushToDisk: true);
        }
        if (OperatingSystem.IsLinux()) AnchoredSnapshotDisk.SyncDirectory(Path.GetDirectoryName(path)!);
        if (ReadSlot(next) is null) throw new IOException("The snapshot could not be read before anchoring.");
    }

    private AnchoredSnapshot<T>? ReadAnchored() =>
        ReadValidHead() is { } current ? ReadConfirmed(current) : null;

    private AnchoredSnapshot<T>? ReadFollowingAdvance()
    {
        if (ReadValidHead() is not { } current) return null;
        AnchoredSnapshot<T>? snapshot;
        try { snapshot = ReadAt(current); }
        catch (Exception error) when (OperationHeadTransport.IsUnavailable(error)) { snapshot = null; }

        // A concurrent writer can publish a new head or rotate the old slot. Follow
        // one positively observed advance in this scope, with fresh confirmation.
        if (ReadValidHead() is not { } observed) return null;
        if (observed == current) return snapshot;
        return observed.Revision > current.Revision ? ReadConfirmed(observed) : null;
    }

    private ServingBrokerHead? ReadValidHead() =>
        anchor.Read(scope) is { Revision: >= 0 } head && head.Scope == scope &&
            OperationHeadProtocol.IsCanonicalDigest(head.Digest) ? head : null;

    private AnchoredSnapshot<T>? ReadConfirmed(ServingBrokerHead current)
    {
        var snapshot = ReadAt(current);
        return snapshot is not null && anchor.Read(scope) == current ? snapshot : null;
    }

    private AnchoredSnapshot<T>? ReadAt(ServingBrokerHead head) => ReadSlot(head) ?? ReadInstalledPrefix(head);

    private string SlotPath(long revision) => recordsPath + (revision % 2 == 0 ? ".0" : ".1");

    private AnchoredSnapshot<T>? ReadSlot(ServingBrokerHead head)
    {
        try
        {
            using var slot = new FileStream(SlotPath(head.Revision), FileMode.Open, FileAccess.Read, FileShare.Read);
            var read = ReadFrame(slot, head.Revision);
            return read?.Head == head && slot.Position == slot.Length ? read : null;
        }
        catch (FileNotFoundException) { return null; }
    }

    // Commissioning installs a framed genesis or an older append-only prefix.
    // The external head never gives an unanchored suffix authority.
    private AnchoredSnapshot<T>? ReadInstalledPrefix(ServingBrokerHead head)
    {
        using var records = new FileStream(recordsPath, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (head.Revision >= records.Length / (sizeof(int) + 1)) return null;
        AnchoredSnapshot<T>? latest = null;
        for (long revision = 0; revision <= head.Revision; revision++)
        {
            var current = ReadFrame(records, revision);
            if (current is null || predecessor(current.Record) != latest?.Head.Digest) return null;
            latest = current;
        }
        return latest?.Head == head ? latest : null;
    }

    private AnchoredSnapshot<T>? ReadFrame(FileStream source, long revision)
    {
        Span<byte> header = stackalloc byte[sizeof(int)];
        if (source.ReadAtLeast(header, header.Length, throwOnEndOfStream: false) != header.Length) return null;
        var size = BinaryPrimitives.ReadInt32BigEndian(header);
        if (size is <= 0 or > MaximumPayload || size > source.Length - source.Position) return null;
        var payload = new byte[size];
        source.ReadExactly(payload);
        var record = JsonSerializer.Deserialize(payload, json);
        return record is not null && validates(record, revision)
            ? new(record, new(scope, revision, Convert.ToHexString(SHA256.HashData(payload)))) : null;
    }
}

internal static class AnchoredSnapshotDisk
{
    internal static void SyncDirectory(string directory)
    {
        const int directoryOnlyCloseOnExec = 0x90000;
        using var descriptor = OpenDirectory(Encoding.UTF8.GetBytes(directory + "\0"), directoryOnlyCloseOnExec);
        if (descriptor.IsInvalid || Sync(descriptor) != 0)
            throw new IOException("The snapshot directory could not be synchronized.");
    }

    // The fixed Linux ABI uses only the UTF-8 path and a descriptor.
#pragma warning disable SYSLIB1054
    [DllImport("libc.so.6", EntryPoint = "open", ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
    private static extern SafeFileHandle OpenDirectory([In] byte[] path, int flags);

    [DllImport("libc.so.6", EntryPoint = "fsync", ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
    private static extern int Sync(SafeFileHandle descriptor);
#pragma warning restore SYSLIB1054
}
