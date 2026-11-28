using Arboreal.InferenceRouter.Server.Commissioning;
using Microsoft.Win32.SafeHandles;

namespace Arboreal.InferenceRouter.Server;

internal static class ProtectedServingFiles
{
    private const int FileLimit = 2 * 1024 * 1024;

    internal static SafeFileHandle HoldRouter(string path) => Open(path, (directory, identity, descriptors) =>
    {
        using var name = OperationHeadLinux.Pin(directory, "router.lock");
        var entry = OperationHeadLinux.CheckRegular(name, identity);
#pragma warning disable CA2000 // The successful return transfers the pinned lock to the router lifetime.
        var handle = OperationHeadLinux.ReopenRegular(descriptors, name, identity, entry, write: true);
#pragma warning restore CA2000
        try
        {
            OperationHeadLinux.Lock(handle);
            using var current = OperationHeadLinux.Pin(directory, "router.lock");
            if (OperationHeadLinux.CheckRegular(current, identity) != entry)
                throw new InvalidOperationException("The protected router lock changed while opening.");
            return handle;
        }
        catch
        {
            handle.Dispose();
            throw;
        }
    });

    internal static T Read<T>(string path, Func<Func<string, byte[]>, T> load)
        => Open(path, (directory, identity, descriptors) =>
        {
            return load(ReadFixed);

            byte[] ReadFixed(string name)
            {
                using var pinned = OperationHeadLinux.Pin(directory, name);
                var entry = OperationHeadLinux.CheckRegular(pinned, identity);
                using var data = OperationHeadLinux.ReopenRegular(descriptors, pinned, identity, entry);
                using var stream = new FileStream(data, FileAccess.Read);
                var bytes = new byte[FileLimit + 1];
                var length = stream.ReadAtLeast(bytes, bytes.Length, throwOnEndOfStream: false);
                using var current = OperationHeadLinux.Pin(directory, name);
                if (length == 0 || length > FileLimit || OperationHeadLinux.CheckRegular(data, identity) != entry ||
                    OperationHeadLinux.CheckRegular(current, identity) != entry)
                    throw new InvalidOperationException("The protected serving configuration changed while opening.");
                return bytes[..length];
            }
        });

    private static T Open<T>(string path, Func<SafeFileHandle, OperationHeadLinux.Entry, SafeFileHandle, T> open)
    {
        if (!OperationHeadLinux.Supported || !Path.IsPathFullyQualified(path) ||
            path.Contains('\0', StringComparison.Ordinal) || Path.GetFullPath(path) != path)
            throw new InvalidOperationException("A protected serving directory is required.");
        using var directory = OperationHeadLinux.OpenDirectory(path);
        var identity = OperationHeadLinux.DirectoryEntry(directory, OperationHeadLinux.EffectiveUid(), runtime: false);
        using var descriptors = OperationHeadLinux.OpenDescriptors();
        return open(directory, identity, descriptors);
    }
}
