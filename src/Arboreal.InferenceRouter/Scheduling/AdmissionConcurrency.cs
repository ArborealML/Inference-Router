using System.Text.Json;
using System.Text.Json.Serialization;
using Arboreal.InferenceRouter.Lifecycle;

namespace Arboreal.InferenceRouter;

internal readonly record struct AdmissionConcurrencyScope(string Host, string Engine, string Model);

internal sealed record AdmissionConcurrencySnapshot(string Host, string Engine, string Model, long ContextWindow,
    int? Desired, int Effective, int? PhysicalLanes, int AttainableLanes, string State);

internal sealed record AdmissionConcurrencyEntry(AdmissionConcurrencyScope Scope, int Target);

internal sealed record ConcurrencyIdleResident(AdmissionConcurrencyScope Scope, NativeLaunch Launch,
    NativeContainerStamp Baseline, VllmProcessStamp? Process);

[JsonSourceGenerationOptions(AllowDuplicateProperties = false, UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
    RespectRequiredConstructorParameters = true, RespectNullableAnnotations = true)]
[JsonSerializable(typeof(AdmissionConcurrencyEntry[]))]
[JsonSerializable(typeof(ConcurrencyIdleResident[]))]
internal sealed partial class AdmissionConcurrencyJson : JsonSerializerContext;

internal sealed class AdmissionConcurrency(string path, Dictionary<AdmissionConcurrencyScope, int> entries)
{
    // Published dictionaries are immutable. Only the router's serialized operator edit can replace one.
    private Dictionary<AdmissionConcurrencyScope, int> _entries = entries;
    private readonly Dictionary<AdmissionConcurrencyScope, int> _startupEntries = entries;

    internal bool HasTargets => Volatile.Read(ref _entries).Count != 0;

    internal int? Desired(AdmissionConcurrencyScope scope) =>
        Volatile.Read(ref _entries).TryGetValue(scope, out var value) ? value : null;

    internal bool HasTargetForEngine(string host, string engine) =>
        Volatile.Read(ref _entries).Keys.Any(scope => scope.Host == host && scope.Engine == engine);

    internal bool WasRememberedAtStartup(AdmissionConcurrencyScope scope) => _startupEntries.ContainsKey(scope);

    internal bool CouldApplyTo(string host, string engine, IReadOnlyList<string> models)
    {
        foreach (var scope in Volatile.Read(ref _entries).Keys)
        {
            if (scope.Host != host || scope.Engine != engine) continue;
            for (var i = 0; i < models.Count; i++)
                if (string.Equals(models[i], scope.Model, StringComparison.OrdinalIgnoreCase)) return true;
        }
        return false;
    }

    internal static AdmissionConcurrency Open(string path)
    {
        var fullPath = Path.GetFullPath(path);
        Dictionary<AdmissionConcurrencyScope, int> entries = [];
        try
        {
            using var input = File.OpenRead(fullPath);
            var rows = JsonSerializer.Deserialize(input, AdmissionConcurrencyJson.Default.AdmissionConcurrencyEntryArray);
            if (rows is null) throw new JsonException();
            foreach (var row in rows)
                if (row is null || row.Target <= 0 ||
                    string.IsNullOrWhiteSpace(row.Scope.Host) || string.IsNullOrWhiteSpace(row.Scope.Engine) ||
                    string.IsNullOrWhiteSpace(row.Scope.Model) || !entries.TryAdd(row.Scope, row.Target))
                    throw new JsonException();
        }
        catch (FileNotFoundException) { }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            throw new RouterConfigException("The saved admission concurrency targets could not be read.");
        }
        return new(fullPath, entries);
    }

    internal Edit Stage(AdmissionConcurrencyScope scope, int? target)
    {
        var next = new Dictionary<AdmissionConcurrencyScope, int>(Volatile.Read(ref _entries));
        if (target is { } value) next[scope] = value;
        else next.Remove(scope);
        var rows = next.Select(static pair => new AdmissionConcurrencyEntry(pair.Key, pair.Value)).ToArray();
        var scratch = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using var file = new FileStream(scratch, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            JsonSerializer.Serialize(file, rows, AdmissionConcurrencyJson.Default.AdmissionConcurrencyEntryArray);
            file.Flush(flushToDisk: true);
            return new(scratch, next);
        }
        catch
        {
            TryDelete(scratch);
            throw;
        }
    }

    internal void Commit(Edit edit)
    {
        File.Move(edit.Path, path, overwrite: true);
        Volatile.Write(ref _entries, edit.Entries);
    }

    internal ConcurrencyIdleResident[] ConsumeIdleResidents()
    {
        try
        {
            using var file = new FileStream(path + ".idle", FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            ConcurrencyIdleResident[]? residents = null;
            try
            {
                if (file.Length > 0)
                    residents = JsonSerializer.Deserialize(file, AdmissionConcurrencyJson.Default.ConcurrencyIdleResidentArray);
            }
            catch (JsonException) { /* An incomplete or invalid receipt cannot establish retirement. */ }
            // The original inode is made durably empty before this process can admit anything.
            file.SetLength(0);
            file.Flush(flushToDisk: true);
            return residents ?? [];
        }
        catch (FileNotFoundException) { return []; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            throw new RouterConfigException("The saved concurrency idle proof could not be consumed.");
        }
    }

    internal void SaveIdleResidents(ConcurrencyIdleResident[] residents)
    {
        if (residents.Length == 0) return;
        var receipt = path + ".idle";
        var scratch = receipt + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var file = new FileStream(scratch, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(file, residents, AdmissionConcurrencyJson.Default.ConcurrencyIdleResidentArray);
                file.Flush(flushToDisk: true);
            }
            File.Move(scratch, receipt, overwrite: true);
        }
        finally { TryDelete(scratch); }
    }

    internal sealed class Edit(string path, Dictionary<AdmissionConcurrencyScope, int> entries) : IDisposable
    {
        internal string Path { get; } = path;
        internal Dictionary<AdmissionConcurrencyScope, int> Entries { get; } = entries;
        public void Dispose() => TryDelete(Path);
    }

    private static void TryDelete(string scratch)
    {
        try { File.Delete(scratch); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // An unsuccessful cleanup does not replace the result of the edit.
        }
    }
}
