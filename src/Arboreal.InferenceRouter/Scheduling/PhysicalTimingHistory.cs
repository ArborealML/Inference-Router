using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.Channels;

namespace Arboreal.InferenceRouter;

internal enum PhysicalTimingOutcome : byte { Unknown, Complete, Incomplete, Failed, Cancelled }
internal enum ToolReturnOutcome : byte { Returned, Censored, ArrivedBeforeSettlement }
internal enum UsefulWorkMode : byte { Streaming, Buffered }

internal readonly record struct PhysicalTimingRoute(string Group, string Engine, string Model, string? Profile,
    long? ContextWindow = null, int? PhysicalLanes = null, int? AdmissionLanes = null)
{
    internal PhysicalTimingRoute WithCapacity(EngineRuntime.DispatchObservation observation)
    {
        var window = observation.Capability.Serving.WindowFor(Model);
        var slots = observation.Capability.Serving.TotalSlots;
        return this with
        {
            ContextWindow = window > 0 ? window : null,
            PhysicalLanes = slots > 0 ? slots : null,
            AdmissionLanes = observation.SlotLimit > 0 ? observation.SlotLimit : null,
        };
    }
}
internal readonly record struct PhysicalTimingPhase(TimeSpan Elapsed, PhysicalTimingOutcome Outcome);

internal sealed record GroupTransitionTiming(Guid Id, PhysicalTimingRoute? Source, PhysicalTimingRoute Target,
    DateTimeOffset ObservedAt, PhysicalTimingOutcome Outcome, PhysicalTimingPhase? Drain,
    PhysicalTimingPhase? SiblingTeardown, int SiblingStops, PhysicalTimingPhase? TargetLaunchReady, bool VerifiedFresh,
    int ReleasedUses = 0, int ReleasedProbeUses = 0, long? ReadinessVersion = null, PhysicalTimingPhase? GroupToReady = null,
    PhysicalTimingPhase? ActivationToReady = null);

internal sealed record UsefulWorkTiming(Guid? Transition, PhysicalTimingRoute Route, DateTimeOffset ObservedAt,
    UsefulWorkMode Mode, PhysicalTimingOutcome Outcome, TimeSpan? ReadyToForward, TimeSpan? FirstPrefillProgress, TimeSpan? FirstSemanticOutput,
    TimeSpan? ForwardToEnd, TimeSpan? Prefill, long? ProcessedPromptTokens, long? ReusedPromptTokens, long? OutputTokens,
    bool BufferedSemanticOutput, bool VerifiedResident, long? ReadinessVersion = null, bool? RelayBackpressure = null);

internal sealed record ToolReturnTiming(PhysicalTimingRoute Route, DateTimeOffset ObservedAt,
    ToolReturnOutcome Outcome, TimeSpan Elapsed);

internal readonly record struct PhysicalTimingCoverage(long TransitionEvictions, long UsefulWorkEvictions, long ToolReturnEvictions);

internal sealed record PhysicalTimingSnapshot(GroupTransitionTiming[] Transitions, UsefulWorkTiming[] UsefulWork,
    ToolReturnTiming[] ToolReturns, bool PersistenceError = false, PhysicalTimingCoverage Coverage = default);

internal sealed record PhysicalTimingFile(int Format, string Compatibility, PhysicalTimingSnapshot Snapshot);

[JsonSourceGenerationOptions(AllowDuplicateProperties = false, UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
    RespectRequiredConstructorParameters = true, RespectNullableAnnotations = true)]
[JsonSerializable(typeof(PhysicalTimingFile))]
internal sealed partial class PhysicalTimingJson : JsonSerializerContext;

internal sealed class PhysicalTimingHistory
{
    internal const int Limit = 128;
    internal const int ToolOpportunityLimit = 128;
    internal static readonly TimeSpan Freshness = TimeSpan.FromHours(24);
    internal static readonly TimeSpan ToolReturnWindow = TimeSpan.FromMinutes(10);
    private const int Format = 1;
    private const int MaxFileBytes = 1024 * 1024;
    private static readonly TimeSpan s_flushInterval = TimeSpan.FromMilliseconds(250);
    private readonly object _gate = new();
    private readonly TimeProvider _clock;
    private readonly string _path;
    private string _compatibility;
    private readonly FixedHistory<GroupTransitionTiming> _transitions = new(Limit);
    private readonly FixedHistory<UsefulWorkTiming> _work = new(Limit);
    private readonly FixedHistory<ToolReturnTiming> _toolReturns = new(Limit);
    private readonly Dictionary<SwitchAttemptId, (Guid Id, long ReadyAt)> _proofs = [];
    private readonly Channel<bool> _dirty = Channel.CreateBounded<bool>(new BoundedChannelOptions(1)
    {
        SingleReader = true,
        FullMode = BoundedChannelFullMode.DropWrite,
    });
    private readonly Task _writer;
    private bool _persistenceError;
    private bool _writeEnabled = true;
    private bool _closed;

    internal PhysicalTimingHistory(string path, string compatibility, TimeProvider clock)
    {
        _path = ValidatePath(path);
        _compatibility = compatibility;
        _clock = clock;
        Read();
        _writer = Task.Run(WriteLoopAsync);
    }

    internal static string ValidatePath(string path)
    {
        const string error = "scheduler.measurement_history_path requires a valid file path";
        if (string.IsNullOrWhiteSpace(path)) throw new RouterConfigException(error);
        try
        {
            var full = Path.GetFullPath(path);
            var name = Path.GetFileName(full);
            if (name.Length == 0 || name.AsSpan().IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
                throw new RouterConfigException(error);
            return full;
        }
        catch (Exception invalid) when (invalid is ArgumentException or NotSupportedException or PathTooLongException)
        {
            throw new RouterConfigException(error);
        }
    }

    internal string Compatibility => Volatile.Read(ref _compatibility);

    internal void ChangeCompatibility(string compatibility)
    {
        lock (_gate)
        {
            if (_closed || _compatibility == compatibility) return;
            _transitions.Clear();
            _work.Clear();
            _toolReturns.Clear();
            _proofs.Clear();
            Volatile.Write(ref _compatibility, compatibility);
            _dirty.Writer.TryWrite(true);
        }
    }

    internal void AddTransition(GroupTransitionTiming value, SwitchAttemptId? proof, long? readyAt, string compatibility)
    {
        lock (_gate)
        {
            if (_closed || _compatibility != compatibility || !Valid(value.Target) || value.Source is { } source && !Valid(source)) return;
            if (_transitions.Add(value) is { } old)
            {
                foreach (var (key, association) in _proofs)
                    if (association.Id == old.Id)
                    {
                        _proofs.Remove(key);
                        break;
                    }
            }
            if (proof is { } id && readyAt is { } stamp) _proofs.TryAdd(id, (value.Id, stamp));
            _dirty.Writer.TryWrite(true);
        }
    }

    internal (Guid Id, long ReadyAt)? ClaimFirstForward(SwitchAttemptId proof, string compatibility)
    {
        lock (_gate)
            return _compatibility == compatibility && _proofs.Remove(proof, out var association) ? association : null;
    }

    internal void AddUsefulWork(UsefulWorkTiming value, string compatibility)
    {
        lock (_gate)
        {
            if (_closed || _compatibility != compatibility || !Valid(value.Route)) return;
            _work.Add(value);
            _dirty.Writer.TryWrite(true);
        }
    }

    internal void AddToolReturn(ToolReturnTiming value, string compatibility)
    {
        lock (_gate)
        {
            if (_closed || _compatibility != compatibility || !Valid(value.Route)) return;
            _toolReturns.Add(value);
            _dirty.Writer.TryWrite(true);
        }
    }

    internal PhysicalTimingSnapshot Snapshot()
    {
        lock (_gate)
        {
            var now = _clock.GetUtcNow();
            return new(_transitions.Read(row => Fresh(row.ObservedAt, now)),
                _work.Read(row => Fresh(row.ObservedAt, now)),
                _toolReturns.Read(row => Fresh(row.ObservedAt, now)), _persistenceError,
                new(_transitions.Evictions, _work.Evictions, _toolReturns.Evictions));
        }
    }

    internal Task CloseAsync()
    {
        lock (_gate)
        {
            _closed = true;
            _dirty.Writer.TryComplete();
        }
        return _writer;
    }

    private void Read()
    {
        try
        {
            using var file = File.OpenRead(_path);
            if (file.Length <= 0 || file.Length > MaxFileBytes) throw new JsonException();
            var saved = JsonSerializer.Deserialize(file, PhysicalTimingJson.Default.PhysicalTimingFile);
            if (saved is null || saved.Format != Format || saved.Compatibility != _compatibility) return;
            var now = _clock.GetUtcNow();
            foreach (var row in saved.Snapshot.Transitions.TakeLast(Limit))
                if (row is not null && Fresh(row.ObservedAt, now) && Valid(row.Target) &&
                    (row.Source is not { } source || Valid(source)) && Enum.IsDefined(row.Outcome) &&
                    Valid(row.Drain) && Valid(row.SiblingTeardown) && row.SiblingStops >= 0 && Valid(row.TargetLaunchReady) &&
                    row.ReleasedUses >= 0 && row.ReleasedProbeUses >= 0 && row.ReadinessVersion is not <= 0 && Valid(row.GroupToReady) && Valid(row.ActivationToReady)) _transitions.Add(row);
            foreach (var row in saved.Snapshot.UsefulWork.TakeLast(Limit))
                if (row is not null && Fresh(row.ObservedAt, now) && Valid(row.Route) &&
                    Enum.IsDefined(row.Mode) && Enum.IsDefined(row.Outcome) &&
                    Valid(row.ReadyToForward) && Valid(row.FirstPrefillProgress) && Valid(row.FirstSemanticOutput) && Valid(row.ForwardToEnd) && Valid(row.Prefill) &&
                    row.ProcessedPromptTokens is not < 0 && row.ReusedPromptTokens is not < 0 && row.OutputTokens is not < 0 &&
                    row.ReadinessVersion is not <= 0) _work.Add(row);
            foreach (var row in saved.Snapshot.ToolReturns.TakeLast(Limit))
                if (row is not null && Fresh(row.ObservedAt, now) && Valid(row.Route) && Enum.IsDefined(row.Outcome) &&
                    Valid(row.Elapsed)) _toolReturns.Add(row);
            _transitions.Evictions = Math.Max(0, saved.Snapshot.Coverage.TransitionEvictions);
            _work.Evictions = Math.Max(0, saved.Snapshot.Coverage.UsefulWorkEvictions);
            _toolReturns.Evictions = Math.Max(0, saved.Snapshot.Coverage.ToolReturnEvictions);
        }
        catch (FileNotFoundException) { }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            _persistenceError = true;
            _writeEnabled = false;
        }
    }

    private async Task WriteLoopAsync()
    {
        while (await _dirty.Reader.WaitToReadAsync().ConfigureAwait(false))
        {
            await Task.Delay(s_flushInterval).ConfigureAwait(false);
            while (_dirty.Reader.TryRead(out _)) { }
            if (_writeEnabled) Write();
        }
    }

    private void Write()
    {
        var scratch = _path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            PhysicalTimingFile value;
            lock (_gate) value = new(Format, _compatibility, Snapshot() with { PersistenceError = false });
            using (var file = new FileStream(scratch, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(file, value, PhysicalTimingJson.Default.PhysicalTimingFile);
                if (file.Length > MaxFileBytes) throw new IOException("physical timing history exceeds its file limit");
                file.Flush(flushToDisk: true);
            }
            File.Move(scratch, _path, overwrite: true);
            lock (_gate) _persistenceError = false;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            lock (_gate) _persistenceError = true;
        }
        finally
        {
            try { File.Delete(scratch); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }
    }

    private static bool Fresh(DateTimeOffset at, DateTimeOffset now) => at <= now && now - at <= Freshness;
    private static bool Valid(PhysicalTimingRoute route) =>
        route.Group is { Length: > 0 and <= 256 } && route.Engine is { Length: > 0 and <= 256 } &&
        route.Model is { Length: > 0 and <= 256 } && route.Profile is null or { Length: <= 256 } &&
        route.ContextWindow is not <= 0 && route.PhysicalLanes is not <= 0 && route.AdmissionLanes is not <= 0;
    private static bool Valid(PhysicalTimingPhase? value) =>
        value is not { } phase || Enum.IsDefined(phase.Outcome) && Valid(phase.Elapsed);
    private static bool Valid(TimeSpan? value) => value is not { } elapsed || elapsed >= TimeSpan.Zero && elapsed <= Freshness;

    private sealed class FixedHistory<T>(int capacity) where T : class
    {
        private readonly Queue<T> _rows = new(capacity);
        internal long Evictions { get; set; }

        internal T? Add(T value)
        {
            var evicted = _rows.Count == capacity ? _rows.Dequeue() : null;
            if (evicted is not null && Evictions < long.MaxValue) Evictions++;
            _rows.Enqueue(value);
            return evicted;
        }

        internal void Clear()
        {
            _rows.Clear();
            Evictions = 0;
        }

        internal T[] Read(Func<T, bool> match) => [.. _rows.Where(match)];
    }
}
