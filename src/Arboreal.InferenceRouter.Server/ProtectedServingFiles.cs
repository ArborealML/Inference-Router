using Arboreal.InferenceRouter.Server.Commissioning;

namespace Arboreal.InferenceRouter.Server;

internal static class ProtectedServingFiles
{
    private const int FileLimit = 2 * 1024 * 1024;

    internal static T Read<T>(string path, Func<Func<string, byte[]>, T> load, int limit = FileLimit)
    {
        if (!OperationHeadLinux.Supported || !Path.IsPathFullyQualified(path) ||
            path.Contains('\0', StringComparison.Ordinal) || Path.GetFullPath(path) != path)
            throw new InvalidOperationException("A protected serving directory is required.");
        using var directory = OperationHeadLinux.OpenDirectory(path);
        var identity = OperationHeadLinux.DirectoryEntry(directory, OperationHeadLinux.EffectiveUid(), runtime: false);
        using var descriptors = OperationHeadLinux.OpenDescriptors();
        return load(ReadFixed);

        byte[] ReadFixed(string name)
        {
            using var pinned = OperationHeadLinux.Pin(directory, name);
            var entry = OperationHeadLinux.CheckRegular(pinned, identity);
            using var data = OperationHeadLinux.ReopenRegular(descriptors, pinned, identity, entry);
            using var stream = new FileStream(data, FileAccess.Read);
            var bytes = new byte[limit + 1];
            var length = stream.ReadAtLeast(bytes, bytes.Length, throwOnEndOfStream: false);
            using var current = OperationHeadLinux.Pin(directory, name);
            if (length == 0 || length > limit || OperationHeadLinux.CheckRegular(data, identity) != entry ||
                OperationHeadLinux.CheckRegular(current, identity) != entry)
                throw new InvalidOperationException("The protected serving configuration changed while opening.");
            return bytes[..length];
        }
    }
}
