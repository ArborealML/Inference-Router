using System.Text.Json;
using System.Text.Unicode;

namespace Arboreal.InferenceRouter;

public enum SemanticStreamOutcome : byte { Unknown, Complete, Incomplete, Failed }

public enum SemanticStreamEndReason : byte { Unknown, Complete, UpstreamClosedWithoutTerminator, StreamIncomplete, Failed }

public enum StreamModelIdentity : byte { Unknown, Matched, Mismatch, Conflicting }

public enum StreamUsageAvailability : byte { Unavailable, Available, Invalid }

/// <summary>Bounded upstream evidence for one streaming attempt. Timing starts when the SSE pump begins.
/// This is independent of the ticket's delivery state and carries no physical or financial settlement.</summary>
public sealed record SemanticStreamObservation
{
    public TimeSpan? FirstRawByte { get; init; }
    public TimeSpan? FirstSemanticOutput { get; init; }
    public string? ObservedModel { get; init; }
    public StreamModelIdentity ModelIdentity { get; init; }
    public StreamUsageAvailability UsageAvailability { get; init; }
    public long? PromptTokens { get; init; }
    public long? CompletionTokens { get; init; }
    public SemanticStreamOutcome Outcome { get; init; }
    public SemanticStreamEndReason EndReason { get; init; }
    /// <summary>The upstream choice finish reason, merged over the valid choices of the response: "stop",
    /// "tool_calls", "length" or "content_filter", or null when none was recognized. An open ending (a tool
    /// call or a length cut) outranks a closed one. Only the choice field counts, never the stream
    /// terminator, and it says whether the thread still owes a turn.</summary>
    public string? FinishReason { get; init; }

    internal static SemanticStreamObservation Unknown { get; } = new();
    internal static SemanticStreamObservation Failed { get; } = new()
    {
        Outcome = SemanticStreamOutcome.Failed,
        EndReason = SemanticStreamEndReason.Failed,
    };

    internal string OutcomeName => Outcome switch
    {
        SemanticStreamOutcome.Complete => "complete",
        SemanticStreamOutcome.Incomplete => "incomplete",
        SemanticStreamOutcome.Failed => "failed",
        _ => "unknown",
    };

    internal string EndReasonName => EndReason switch
    {
        SemanticStreamEndReason.Complete => "complete",
        SemanticStreamEndReason.UpstreamClosedWithoutTerminator => "upstream_closed_without_terminator",
        SemanticStreamEndReason.StreamIncomplete => "stream_incomplete",
        SemanticStreamEndReason.Failed => "failed",
        _ => "unknown",
    };
}

internal enum StreamInputEnd : byte { Unobserved, Eof, Torn, Fault, UpstreamCancelledRead }

internal readonly record struct ExactLengthStreamEvidence(
    bool Complete, TimeSpan? LastSemanticOutput, TimeSpan? Terminator);

/// <summary>Observes fully framed SSE data on the upstream producer. Parsing is synchronous and commits
/// only scalars. The ticket's terminal owner can take a consistent snapshot while the producer unwinds.</summary>
internal sealed class SemanticStreamObserver(TimeProvider clock, string expectedModel, ulong expectedChoices,
    bool requireExactLength = false, long? startedTimestamp = null, bool observeToolContinuation = false,
    bool observeUsefulWork = false)
{
    internal const int MaxModelUtf8Bytes = 512;
    private const int MaxChoices = sizeof(ulong) * 8;
    private static readonly JsonReaderOptions s_json = new() { MaxDepth = 32 };

    private readonly object _gate = new();
    private readonly ToolContinuationStream? _toolContinuation = observeToolContinuation && expectedChoices == 1 ? new() : null;
    private readonly long _started = startedTimestamp ?? clock.GetTimestamp();
    private readonly ExactLengthEvidence? _exact = requireExactLength ? new() : null;
    private TimeSpan? _firstRawByte;
    private string? _finishReason;
    private TimeSpan? _firstSemanticOutput;
    private readonly UsefulWorkObservation? _useful = observeUsefulWork ? new() : null;
    private string? _model;
    private StreamModelIdentity _identity;
    private bool _invalidModel;
    private StreamUsageAvailability _usage;
    private long _promptTokens;
    private long _completionTokens;
    private ulong _seenChoices;
    private ulong _finishedChoices;
    private bool _unverifiedChoice;
    private bool _invalidPayload;
    private bool _sawDone;
    private bool _sawError;
    private StreamInputEnd _end;

    // These two flags are read only by the upstream producer. Snapshot accesses them under _gate.
    internal bool SawDone => _sawDone;
    internal bool SawError => _sawError;
    internal bool HasInvalidPayload => _invalidPayload || _invalidModel;
    internal bool HasSemanticOutput => _firstSemanticOutput is not null;
    internal StreamModelIdentity ModelIdentity => _identity;
    internal const string ReportedError = "upstream stream reported an error";

    internal TimeSpan ObserveRawByte()
    {
        lock (_gate) return _firstRawByte ??= clock.GetElapsedTime(_started);
    }

    internal void End(StreamInputEnd end)
    {
        lock (_gate)
        {
            _end = end;
            if (_useful is { } observation) observation.EndedAt = clock.GetTimestamp();
        }
    }

    internal bool ObserveData(ReadOnlySpan<byte> payload)
    {
        if (payload.IsEmpty)
        {
            _toolContinuation?.Invalidate();
            if (_exact is { } exact)
            {
                lock (_gate) exact.Invalid = true;
            }
            return false;
        }
        if (_sawDone) _toolContinuation?.Invalidate();
        if (payload.SequenceEqual("[DONE]"u8))
        {
            lock (_gate)
            {
                if (_exact is { } exact)
                {
                    exact.Invalid |= _sawDone || !exact.Finished || !exact.HasTerminalUsage;
                    exact.Terminator ??= clock.GetElapsedTime(_started);
                }
                _sawDone = true;
            }
            return false;
        }

        var chunk = new Chunk();
        try
        {
            if (Utf8.IsValid(payload)) Parse(payload, ref chunk);
            else chunk.InvalidPayload = true;
        }
        catch (JsonException)
        {
            chunk.InvalidPayload = true;
        }
        catch (InvalidOperationException)
        {
            // Utf8JsonReader.GetString also rejects invalid UTF-16 escapes in a model identifier.
            chunk.InvalidPayload = true;
        }

        lock (_gate)
        {
            _sawError |= chunk.Error;
            _invalidPayload |= chunk.InvalidPayload;
            if (chunk.Error || chunk.InvalidPayload) return false;
            if (!chunk.UnverifiedChoice) _finishReason = MergeFinishReason(_finishReason, chunk.FinishReason);
            if (_useful is { FirstPrefillAt: null, FirstSemanticAt: null } prefill && chunk.PromptProgress)
                prefill.FirstPrefillAt = clock.GetTimestamp();
            if (chunk.SemanticOutput && (_firstSemanticOutput is null || _exact is not null))
            {
                var stamp = clock.GetTimestamp();
                var at = clock.GetElapsedTime(_started, stamp);
                if (_useful is { } measurement) measurement.FirstSemanticAt ??= stamp;
                _firstSemanticOutput ??= at;
                if (_exact is { } exact) exact.LastSemanticOutput = at;
            }
            _exact?.Observe(chunk, _sawDone, expectedChoices, expectedModel);
            _seenChoices |= chunk.SeenChoices;
            _finishedChoices = (_finishedChoices & ~chunk.SeenChoices) | chunk.FinishedChoices;
            _unverifiedChoice |= chunk.UnverifiedChoice;
            RecordModel(chunk.Model, chunk.InvalidModel);
            RecordUsage(chunk);
            if (_useful is { } useful)
            {
                if (chunk.Usage == StreamUsageAvailability.Available)
                    useful.Counters.RecordUsage(chunk.PromptTokens, chunk.CompletionTokens, chunk.CachedPromptTokens);
                if (_finishedChoices != 0 || chunk.Usage == StreamUsageAvailability.Available)
                    useful.Counters.RecordNative(chunk.Prefill, chunk.ProcessedPromptTokens, chunk.NativeCachedTokens);
            }
            return chunk.SemanticOutput;
        }
    }

    // The upstream producer calls this after the final framed read.
    private bool CompletedSingleChoice =>
        _end == StreamInputEnd.Eof && !_sawError && !_invalidPayload && !_invalidModel && !_unverifiedChoice &&
        _identity is not (StreamModelIdentity.Mismatch or StreamModelIdentity.Conflicting) &&
        _seenChoices == 1 && _finishedChoices == 1;

    internal ToolContinuationTranscript.Output? GetToolContinuationOutput() =>
        CompletedSingleChoice ? _toolContinuation?.Finish() : null;

    internal bool ReportedToolFinish => CompletedSingleChoice && _toolContinuation?.ReportedToolFinish == true;

    internal ExactLengthStreamEvidence GetExactLengthEvidence()
    {
        lock (_gate)
        {
            if (_exact is not { } exact) return default;
            return new ExactLengthStreamEvidence(_end == StreamInputEnd.Eof && _sawDone &&
                !_sawError && !_invalidPayload && !exact.Invalid && exact.LastSemanticOutput is not null,
                exact.LastSemanticOutput, exact.Terminator);
        }
    }

    internal SemanticStreamObservation Snapshot()
    {
        lock (_gate)
        {
            var (outcome, reason) = Classify();
            return new SemanticStreamObservation
            {
                FirstRawByte = _firstRawByte,
                FirstSemanticOutput = _firstSemanticOutput,
                ObservedModel = _model,
                ModelIdentity = _identity,
                UsageAvailability = _usage,
                PromptTokens = _usage == StreamUsageAvailability.Available ? _promptTokens : null,
                CompletionTokens = _usage == StreamUsageAvailability.Available ? _completionTokens : null,
                Outcome = outcome,
                EndReason = reason,
                FinishReason = _finishReason,
            };
        }
    }

    internal (InferenceWorkEvidence Evidence, PhysicalTimingOutcome Outcome) ReadUsefulWork()
    {
        lock (_gate)
        {
            var outcome = Classify().Item1 switch
            {
                SemanticStreamOutcome.Complete => PhysicalTimingOutcome.Complete,
                SemanticStreamOutcome.Incomplete => PhysicalTimingOutcome.Incomplete,
                SemanticStreamOutcome.Failed => PhysicalTimingOutcome.Failed,
                _ => PhysicalTimingOutcome.Unknown,
            };
            if (_invalidModel || _invalidPayload || _identity is StreamModelIdentity.Mismatch or StreamModelIdentity.Conflicting)
                return (default, PhysicalTimingOutcome.Unknown);
            var evidence = _useful is { } useful
                ? useful.Counters.Snapshot(useful.FirstSemanticAt is not null, useful.FirstSemanticAt, useful.FirstPrefillAt, useful.EndedAt)
                : default;
            if (_usage == StreamUsageAvailability.Invalid) evidence = evidence with
            {
                ProcessedPromptTokens = null,
                ReusedPromptTokens = null,
                OutputTokens = null,
            };
            return (evidence, outcome);
        }
    }

    private (SemanticStreamOutcome, SemanticStreamEndReason) Classify()
    {
        if (_sawError || _end == StreamInputEnd.Fault)
            return (SemanticStreamOutcome.Failed, SemanticStreamEndReason.Failed);
        if (_end == StreamInputEnd.Torn)
            return (SemanticStreamOutcome.Incomplete, SemanticStreamEndReason.StreamIncomplete);
        if (_end == StreamInputEnd.Unobserved || _invalidPayload)
            return (SemanticStreamOutcome.Unknown, SemanticStreamEndReason.Unknown);
        if (_sawDone || (_end == StreamInputEnd.Eof && !_unverifiedChoice && expectedChoices != 0 &&
            (_finishedChoices & expectedChoices) == expectedChoices && _finishedChoices == _seenChoices))
            return (SemanticStreamOutcome.Complete, SemanticStreamEndReason.Complete);
        return _end == StreamInputEnd.Eof
            ? (SemanticStreamOutcome.Incomplete, SemanticStreamEndReason.UpstreamClosedWithoutTerminator)
            : (SemanticStreamOutcome.Unknown, SemanticStreamEndReason.Unknown);
    }

    private void RecordModel(string? model, bool invalid)
    {
        _invalidModel |= invalid;
        if (_identity == StreamModelIdentity.Conflicting) return;
        if (model is not null)
        {
            if (_model is not null && !string.Equals(_model, model, StringComparison.Ordinal))
            {
                _identity = StreamModelIdentity.Conflicting;
                return;
            }
            _model = model;
        }
        _identity = _invalidModel || _model is null ? StreamModelIdentity.Unknown
            : string.Equals(_model, expectedModel, StringComparison.Ordinal) ? StreamModelIdentity.Matched
            : StreamModelIdentity.Mismatch;
    }

    private void RecordUsage(Chunk chunk)
    {
        if (chunk.Usage == StreamUsageAvailability.Unavailable || _usage == StreamUsageAvailability.Invalid) return;
        if (chunk.Usage == StreamUsageAvailability.Invalid ||
            (_usage == StreamUsageAvailability.Available &&
            (_promptTokens != chunk.PromptTokens || _completionTokens != chunk.CompletionTokens)))
        {
            _usage = StreamUsageAvailability.Invalid;
            return;
        }
        _usage = StreamUsageAvailability.Available;
        _promptTokens = chunk.PromptTokens;
        _completionTokens = chunk.CompletionTokens;
    }

    private void Parse(ReadOnlySpan<byte> payload, ref Chunk chunk)
    {
        var reader = new Utf8JsonReader(payload, s_json);
        if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject)
        {
            chunk.InvalidPayload = true;
            return;
        }

        var sawChoices = false;
        var sawModel = false;
        var sawUsage = false;
        var sawProgress = false;
        var sawTimings = false;
        Span<ulong> toolProperties = _toolContinuation is null ? [] : stackalloc ulong[ToolContinuationStream.MaxProperties];
        int toolPropertyCount = 0;
        while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
        {
            _toolContinuation?.ObserveProperty(reader, toolProperties, ref toolPropertyCount);
            if (reader.ValueTextEquals("error"u8))
            {
                reader.Read();
                var isError = reader.TokenType == JsonTokenType.StartObject;
                if (reader.TokenType != JsonTokenType.Null) _toolContinuation?.Invalidate();
                reader.Skip();
                // Only a fully consumed error object outlives a later parse failure in this event.
                chunk.Error |= isError;
            }
            else if (reader.ValueTextEquals("choices"u8))
            {
                reader.Read();
                chunk.InvalidPayload |= sawChoices || reader.TokenType != JsonTokenType.StartArray;
                if (reader.TokenType == JsonTokenType.StartArray) ReadChoices(ref reader, ref chunk);
                else reader.Skip();
                sawChoices = true;
            }
            else if (reader.ValueTextEquals("model"u8))
            {
                reader.Read();
                if (sawModel || reader.TokenType != JsonTokenType.String ||
                    reader.ValueSpan.Length is 0 or > MaxModelUtf8Bytes)
                    chunk.InvalidModel = true;
                else
                    chunk.Model = _model is not null && reader.ValueTextEquals(_model.AsSpan()) ? _model : reader.GetString();
                reader.Skip();
                sawModel = true;
            }
            else if (reader.ValueTextEquals("usage"u8))
            {
                reader.Read();
                if (sawUsage) chunk.Usage = StreamUsageAvailability.Invalid;
                else if (reader.TokenType != JsonTokenType.Null) ReadUsage(ref reader, ref chunk, _useful is not null);
                reader.Skip();
                sawUsage = true;
            }
            else if (_useful is not null && reader.ValueTextEquals("timings"u8))
            {
                reader.Read();
                if (!sawTimings) ReadNativeTimings(ref reader, ref chunk);
                else (chunk.Prefill, chunk.ProcessedPromptTokens, chunk.NativeCachedTokens) = (null, null, null);
                reader.Skip();
                sawTimings = true;
            }
            else if (_useful is not null && reader.ValueTextEquals("prompt_progress"u8))
            {
                reader.Read();
                chunk.PromptProgress = !sawProgress && ReadPromptProgress(ref reader);
                reader.Skip();
                sawProgress = true;
            }
            else
            {
                reader.Read();
                reader.Skip();
            }
        }
        chunk.InvalidPayload |= reader.TokenType != JsonTokenType.EndObject || reader.Read();
    }

    // Merge one choice finish reason into the answer for the whole response. An open ending (a tool call
    // or a length cut) outranks a closed one, and an unrecognized value changes nothing.
    private static string? MergeFinishReason(string? current, string? next) => next switch
    {
        "tool_calls" => next,
        "length" when current is not "tool_calls" => next,
        "stop" when current is null or "content_filter" => next,
        _ => current ?? next,
    };

    private static string? ReadFinishReason(Utf8JsonReader reader) => reader.TokenType != JsonTokenType.String ? null :
        reader.ValueTextEquals("tool_calls"u8) ? "tool_calls" :
        reader.ValueTextEquals("length"u8) ? "length" :
        reader.ValueTextEquals("stop"u8) ? "stop" :
        reader.ValueTextEquals("content_filter"u8) ? "content_filter" : null;

    private const int MaxBufferedScanBytes = 1 << 20;

    /// <summary>The choice finish reason of a buffered completion body, merged the same way as a stream, or
    /// null when the body carries none the router recognizes or cannot be read. Only a choice with a numeric
    /// index counts, and an unreadable body reports nothing rather than a guess.</summary>
    internal static string? BufferedFinishReason(ReadOnlyMemory<byte> body)
    {
        if (body.Length is 0 or > MaxBufferedScanBytes) return null;
        string? finish = null;
        ulong seen = 0;
        var sawChoices = false;
        try
        {
            var reader = new Utf8JsonReader(body.Span, new JsonReaderOptions { MaxDepth = 64 });
            if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject) return null;
            while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
            {
                bool choices = reader.ValueTextEquals("choices"u8);
                if (!reader.Read()) return null;
                if (!choices)
                {
                    reader.Skip();
                    continue;
                }

                if (sawChoices || reader.TokenType != JsonTokenType.StartArray) return null;
                sawChoices = true;
                while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
                {
                    if (reader.TokenType != JsonTokenType.StartObject) return null;
                    int index = -1;
                    bool sawIndex = false;
                    bool sawFinish = false;
                    string? reason = null;
                    while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
                    {
                        if (reader.ValueTextEquals("index"u8))
                        {
                            if (sawIndex || !reader.Read() || reader.TokenType != JsonTokenType.Number ||
                                !reader.TryGetInt32(out index)) return null;
                            sawIndex = true;
                        }
                        else if (reader.ValueTextEquals("finish_reason"u8))
                        {
                            if (sawFinish || !reader.Read()) return null;
                            sawFinish = true;
                            reason = ReadFinishReason(reader);
                        }
                        else reader.Read();
                        reader.Skip();
                    }

                    if (reader.TokenType != JsonTokenType.EndObject) return null;
                    if (index is < 0 or >= MaxChoices) continue;
                    var bit = 1UL << index;
                    if ((seen & bit) != 0) return null;
                    seen |= bit;
                    finish = MergeFinishReason(finish, reason);
                }
                if (reader.TokenType != JsonTokenType.EndArray) return null;
            }
            return reader.TokenType == JsonTokenType.EndObject && !reader.Read() ? finish : null;
        }
        catch (Exception error) when (error is JsonException or InvalidOperationException) { return null; }
    }

    private void ReadChoices(ref Utf8JsonReader reader, ref Chunk chunk)
    {
        while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
        {
            if (reader.TokenType != JsonTokenType.StartObject)
            {
                chunk.InvalidPayload = true;
                reader.Skip();
                continue;
            }
            ReadChoice(ref reader, ref chunk);
        }
    }

    private void ReadChoice(ref Utf8JsonReader reader, ref Chunk chunk)
    {
        _toolContinuation?.ObserveChoice();
        var index = -1;
        var sawIndex = false;
        var sawFinish = false;
        var finished = false;
        var length = false;
        string? finishReason = null;
        Span<ulong> toolProperties = _toolContinuation is null ? [] : stackalloc ulong[ToolContinuationStream.MaxProperties];
        int toolPropertyCount = 0;
        while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
        {
            _toolContinuation?.ObserveProperty(reader, toolProperties, ref toolPropertyCount);
            if (reader.ValueTextEquals("index"u8))
            {
                reader.Read();
                if (!sawIndex && reader.TokenType == JsonTokenType.Number && reader.TryGetInt32(out var value)) index = value;
                else index = -1;
                sawIndex = true;
                reader.Skip();
            }
            else if (reader.ValueTextEquals("finish_reason"u8))
            {
                reader.Read();
                _toolContinuation?.ObserveFinish(ref reader, sawFinish);
                finishReason = sawFinish ? null : ReadFinishReason(reader);
                finished = !sawFinish && IsNonemptyString(reader);
                length = finished && reader.ValueTextEquals("length"u8);
                sawFinish = true;
                reader.Skip();
            }
            else if (reader.ValueTextEquals("text"u8))
            {
                reader.Read();
                if (reader.TokenType != JsonTokenType.Null) _toolContinuation?.Invalidate();
                chunk.SemanticOutput |= IsNonemptyString(reader);
                reader.Skip();
            }
            else if (reader.ValueTextEquals("delta"u8))
            {
                reader.Read();
                if (_toolContinuation is { } tracking)
                {
                    var toolReader = reader;
                    try { tracking.ObserveDelta(ref toolReader); }
                    catch (Exception error) when (ToolContinuationTranscript.InvalidJson(error)) { tracking.Invalidate(); }
                }
                chunk.SemanticOutput |= ReadDelta(ref reader, ref chunk.NonTextDelta);
            }
            else
            {
                reader.Read();
                reader.Skip();
            }
        }

        if (index is < 0 or >= MaxChoices)
        {
            chunk.UnverifiedChoice = true;
            return;
        }
        var bit = 1UL << index;
        chunk.UnverifiedChoice |= (chunk.SeenChoices & bit) != 0;
        chunk.SeenChoices |= bit;
        chunk.FinishReason = MergeFinishReason(chunk.FinishReason, finishReason);
        if (finished) chunk.FinishedChoices |= bit;
        if (length) chunk.LengthFinishedChoices |= bit;
    }

    private static bool ReadDelta(ref Utf8JsonReader reader, ref bool nonTextDelta)
    {
        if (reader.TokenType != JsonTokenType.StartObject)
        {
            reader.Skip();
            return false;
        }

        var output = false;
        while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
        {
            if (reader.ValueTextEquals("content"u8) || reader.ValueTextEquals("reasoning_content"u8) ||
                reader.ValueTextEquals("reasoning"u8) || reader.ValueTextEquals("refusal"u8))
            {
                var refusal = reader.ValueTextEquals("refusal"u8);
                reader.Read();
                var hasText = IsNonemptyString(reader);
                output |= hasText;
                nonTextDelta |= refusal && hasText;
                reader.Skip();
            }
            else if (reader.ValueTextEquals("function_call"u8))
            {
                reader.Read();
                nonTextDelta |= reader.TokenType != JsonTokenType.Null;
                output |= ReadToolOutput(ref reader, function: true);
            }
            else if (reader.ValueTextEquals("tool_calls"u8))
            {
                reader.Read();
                nonTextDelta |= reader.TokenType != JsonTokenType.Null;
                if (reader.TokenType == JsonTokenType.StartArray)
                {
                    while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
                        output |= ReadToolOutput(ref reader, function: false);
                }
                else reader.Skip();
            }
            else
            {
                reader.Read();
                reader.Skip();
            }
        }
        return output;
    }

    private static bool ReadToolOutput(ref Utf8JsonReader reader, bool function)
    {
        if (reader.TokenType != JsonTokenType.StartObject)
        {
            reader.Skip();
            return false;
        }

        var output = false;
        while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
        {
            if (!function && reader.ValueTextEquals("function"u8))
            {
                reader.Read();
                output |= ReadToolOutput(ref reader, function: true);
            }
            else
            {
                var content = function && (reader.ValueTextEquals("name"u8) || reader.ValueTextEquals("arguments"u8));
                reader.Read();
                output |= content && IsNonemptyString(reader);
                reader.Skip();
            }
        }
        return output;
    }

    private static void ReadUsage(ref Utf8JsonReader reader, ref Chunk chunk, bool observeUsefulWork)
    {
        chunk.Usage = StreamUsageAvailability.Invalid;
        if (reader.TokenType != JsonTokenType.StartObject) return;
        long prompt = -1, completion = -1, total = -1;
        var sawTotal = false;
        var invalid = false;
        while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
        {
            if (reader.ValueTextEquals("prompt_tokens"u8))
                invalid |= !ReadCounter(ref reader, ref prompt);
            else if (reader.ValueTextEquals("completion_tokens"u8))
                invalid |= !ReadCounter(ref reader, ref completion);
            else if (reader.ValueTextEquals("total_tokens"u8))
            {
                invalid |= !ReadCounter(ref reader, ref total);
                sawTotal = true;
            }
            else if (observeUsefulWork && reader.ValueTextEquals("prompt_tokens_details"u8))
            {
                reader.Read();
                chunk.CachedPromptTokens = ReadCachedTokens(ref reader);
            }
            else reader.Read();
            reader.Skip();
        }

        if (invalid || prompt < 0 || completion < 0 ||
            (sawTotal && (total < prompt || total - prompt != completion))) return;
        chunk.Usage = StreamUsageAvailability.Available;
        chunk.PromptTokens = prompt;
        chunk.CompletionTokens = completion;
    }

    private static long? ReadCachedTokens(ref Utf8JsonReader reader)
    {
        if (reader.TokenType != JsonTokenType.StartObject) return null;
        long cached = -1;
        var invalid = false;
        while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
        {
            if (reader.ValueTextEquals("cached_tokens"u8)) invalid |= !ReadCounter(ref reader, ref cached);
            else reader.Read();
            reader.Skip();
        }
        return invalid || cached < 0 ? null : cached;
    }

    private static bool ReadPromptProgress(ref Utf8JsonReader reader)
    {
        if (reader.TokenType != JsonTokenType.StartObject) return false;
        long cached = -1, processed = -1, total = -1;
        var invalid = false;
        var sawTime = false;
        while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
        {
            if (reader.ValueTextEquals("cache"u8)) invalid |= !ReadCounter(ref reader, ref cached);
            else if (reader.ValueTextEquals("processed"u8)) invalid |= !ReadCounter(ref reader, ref processed);
            else if (reader.ValueTextEquals("total"u8)) invalid |= !ReadCounter(ref reader, ref total);
            else if (reader.ValueTextEquals("time_ms"u8))
            {
                reader.Read();
                invalid |= sawTime || reader.TokenType != JsonTokenType.Number || !reader.TryGetDouble(out var ms) ||
                    InferenceWorkEvidence.FromMilliseconds(ms) is null;
                sawTime = true;
            }
            else reader.Read();
            reader.Skip();
        }
        return !invalid && sawTime && cached >= 0 && processed > cached && processed <= total;
    }

    private static void ReadNativeTimings(ref Utf8JsonReader reader, ref Chunk chunk)
    {
        if (reader.TokenType != JsonTokenType.StartObject) return;
        long processed = -1, cached = -1;
        var invalid = false;
        var invalidCached = false;
        var sawPrefill = false;
        TimeSpan? prefill = null;
        while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
        {
            if (reader.ValueTextEquals("prompt_n"u8)) invalid |= !ReadCounter(ref reader, ref processed);
            else if (reader.ValueTextEquals("cache_n"u8)) invalidCached |= !ReadCounter(ref reader, ref cached);
            else if (reader.ValueTextEquals("prompt_ms"u8))
            {
                reader.Read();
                prefill = !sawPrefill && reader.TokenType == JsonTokenType.Number && reader.TryGetDouble(out var ms)
                    ? InferenceWorkEvidence.FromMilliseconds(ms) : null;
                sawPrefill = true;
            }
            else reader.Read();
            reader.Skip();
        }
        chunk.Prefill = prefill;
        chunk.ProcessedPromptTokens = invalid || processed < 0 ? null : processed;
        chunk.NativeCachedTokens = invalidCached || cached < 0 ? null : cached;
    }

    private static bool ReadCounter(ref Utf8JsonReader reader, ref long counter)
    {
        return reader.Read() && counter < 0 && reader.TokenType == JsonTokenType.Number &&
            reader.TryGetInt64(out counter) && counter >= 0;
    }

    private static bool IsNonemptyString(Utf8JsonReader reader) =>
        reader.TokenType == JsonTokenType.String && !reader.ValueSpan.IsEmpty;

    internal static ulong ExpectedChoices(JsonElement count) =>
        count.ValueKind == JsonValueKind.Number && count.TryGetInt32(out var n) && n is >= 1 and <= MaxChoices
            ? ulong.MaxValue >> (MaxChoices - n) : 0;

    private struct Chunk
    {
        internal bool Error;
        internal bool InvalidPayload;
        internal bool SemanticOutput;
        internal bool NonTextDelta;
        internal bool UnverifiedChoice;
        internal ulong SeenChoices;
        internal ulong FinishedChoices;
        internal ulong LengthFinishedChoices;
        internal string? FinishReason;
        internal string? Model;
        internal bool InvalidModel;
        internal StreamUsageAvailability Usage;
        internal long PromptTokens;
        internal long CompletionTokens;
        internal bool PromptProgress;
        internal long? CachedPromptTokens;
        internal long? NativeCachedTokens;
        internal long? ProcessedPromptTokens;
        internal TimeSpan? Prefill;
    }

    private sealed class UsefulWorkObservation
    {
        internal long? FirstSemanticAt;
        internal long? FirstPrefillAt;
        internal long? EndedAt;
        internal InferenceWorkCounters Counters;
    }

    private sealed class ExactLengthEvidence
    {
        internal bool Invalid;
        internal bool Finished;
        internal bool HasTerminalUsage;
        internal TimeSpan? LastSemanticOutput;
        internal TimeSpan? Terminator;

        internal void Observe(Chunk chunk, bool sawDone, ulong expectedChoices, string expectedModel)
        {
            Invalid |= sawDone || chunk.UnverifiedChoice || chunk.NonTextDelta || (chunk.SeenChoices & ~expectedChoices) != 0 ||
                Finished && chunk.SeenChoices != 0;
            if (chunk.FinishedChoices != 0)
            {
                Invalid |= chunk.LengthFinishedChoices != expectedChoices;
                Finished = true;
            }
            if (chunk.Usage != StreamUsageAvailability.Unavailable)
            {
                Invalid |= !Finished || HasTerminalUsage || chunk.Usage != StreamUsageAvailability.Available ||
                    !string.Equals(chunk.Model, expectedModel, StringComparison.Ordinal);
                HasTerminalUsage = true;
            }
        }
    }
}
