using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Arboreal.InferenceRouter;

// File durability is independent of external head confirmation. The caller owns
// the predecessor check, writer fence, record validation and recovery decision.
internal static partial class AnchoredSnapshotFile
{
    internal static async Task WriteAsync(string path, byte[] bytes, bool overwrite, CancellationToken cancellationToken)
    {
        var scratch = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await using (var file = new FileStream(scratch, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                await file.WriteAsync(bytes, cancellationToken).ConfigureAwait(false);
                file.Flush(flushToDisk: true);
            }
            File.Move(scratch, path, overwrite);
            SyncParent(path);
        }
        finally { File.Delete(scratch); }
    }

    internal static void Promote(string proposed, string confirmed)
    {
        File.Move(proposed, confirmed, overwrite: true);
        SyncParent(confirmed);
    }

    private static void SyncParent(string path)
    {
        using var directory = new SafeFileHandle((nint)OpenDirectory(Path.GetDirectoryName(path)!, 0x90000), ownsHandle: true);
        if (directory.IsInvalid || SyncDirectory(directory) != 0)
            throw new IOException("The journal directory could not be synchronized.");
    }

    [LibraryImport("libc", EntryPoint = "open", StringMarshalling = StringMarshalling.Utf8)]
    private static partial int OpenDirectory(string path, int flags);

    [LibraryImport("libc", EntryPoint = "fsync")]
    private static partial int SyncDirectory(SafeFileHandle directory);
}
