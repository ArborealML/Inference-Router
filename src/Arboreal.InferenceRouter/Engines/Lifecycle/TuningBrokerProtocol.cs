using System.Buffers.Binary;
using System.Collections.Immutable;
using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Arboreal.InferenceRouter.Lifecycle;

internal enum TuningLeasePhase { Pending = 1, Held, Draining }
internal enum TuningExchangeKind { Observe = 1, Count }
internal enum TuningBrokerOutcome { Refused = 1, Unknown, Conflict, Pending, Held, Draining, Released }
internal enum TuningRefusalStage { WriterLease = 1, WriterResidentUnavailable, WriterResidentChanged, WriterCountShape,
    ManagerEnrollment, ManagerWriter, ManagerEffectAuthority, WriterPolicy }
internal enum TuningOriginalPhase { Claimed = 1, Accepted, NoUse, Retired }

internal sealed record TuningAcquire(Guid Id, string OwnerSha256, ManagerAuthorityBinding Authority,
    VerifiedDispatchTarget Target, VerifiedInstanceRoute Route, long CredentialEpoch, string CapabilitySha256,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] ManagerWriterIncarnation? OriginWriter = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? ManagedOperationTimeoutMs = null)
{
    internal bool IsValid() => TuningBrokerProtocol.IssuedAt(Id) is not null &&
        OperationHeadProtocol.IsCanonicalDigest(OwnerSha256) &&
        Authority is { } authority && authority.IsValid() && CredentialEpoch > 0 && ManagedOperationTimeoutMs is not <= 0 &&
        OperationHeadProtocol.IsCanonicalDigest(CapabilitySha256) &&
        (OriginWriter is null || OriginWriter.IsValid(authority.Writer)) && Target is { } target &&
        HeadReadScope.IsName(target.Engine) && HeadReadScope.IsName(target.Model) &&
        HeadReadScope.IsName(target.Tier) && OperationHeadProtocol.IsCanonicalDigest(target.PlanDigest) &&
        VerifiedDispatchEnvelope.IsHttpEndpoint(target.Endpoint) && target.Matches(Route) &&
        Route.HostGroup == authority.Domain && Route.EnrollmentGeneration == authority.Generation;

    internal DateTimeOffset? Expires => TuningBrokerProtocol.IssuedAt(Id) + TuningBrokerProtocol.LeaseLifetime;
}

// A backend capability reports final native preparation, including the exact token digest. The
// digest is compared independently to the native sample, rather than inferred from the input JSON.
internal sealed record TuningCountReceipt(string BodySha256, string RenderedTokensSha256, int PromptTokens,
    int OutputAllowance, long Context, int ContextReserve)
{
    internal bool IsValid() => OperationHeadProtocol.IsCanonicalDigest(BodySha256) &&
        OperationHeadProtocol.IsCanonicalDigest(RenderedTokensSha256) && PromptTokens > 0 && OutputAllowance > 0 &&
        ContextReserve is >= 0 and <= 64 && Context > ContextReserve;
}

internal sealed record TuningExchange(Guid Lease, Guid Challenge, TuningExchangeKind Kind, Guid? Original,
    string? BodySha256, int BodyLength, bool DrainProbe = false)
{
    internal bool IsValid() => Lease != Guid.Empty && Challenge != Guid.Empty && Kind switch
    {
        TuningExchangeKind.Observe => Original != Guid.Empty && BodySha256 is null && BodyLength == 0 &&
            (!DrainProbe || Original is null),
        TuningExchangeKind.Count => !DrainProbe && Original is null && OperationHeadProtocol.IsCanonicalDigest(BodySha256) &&
            BodyLength is > 0 and <= RemoteManagerProtocol.MaximumBody,
        _ => false,
    };
}

internal sealed record TuningSocketBinding(Guid Lease, Guid Challenge, Guid? Original, string? BodySha256,
    int BodyLength, Guid? OriginalUse = null, bool DrainProbe = false,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] ManagerWriterIncarnation? Writer = null);

// This carries the fresh native attestation from the pinned handler, joined to the exact
// accepted auxiliary socket and repeatable only by observing again with a new challenge.
internal sealed record TuningIdleEvidence(Guid Challenge, string CapabilitySha256, string ExclusionSha256,
    int Active, int Queued, long Context, int Slots, long RouteIncarnation, int? ContextReserve = null)
{
    internal bool IsIdle(TuningAcquire lease, ServingHostAcceptedSocket socket) =>
        socket.ExclusionDigest is { } digest && digest == ExclusionSha256 &&
        socket.Request.Binding.Route == lease.Route && RouteIncarnation == lease.Route.RouteIncarnation && CapabilitySha256 == lease.CapabilitySha256 &&
        socket.Request.Tuning is { } binding && binding.Lease == lease.Id && binding.Challenge == Challenge &&
        Active == 0 && Queued == 0 && Context > 0 && Slots == 1;
}

internal sealed record TuningSampleBinding(Guid Lease, Guid Request)
{
    internal bool IsValid() => Lease != Guid.Empty && Request != Guid.Empty;
}

internal sealed record TuningAuthorizedSample(TuningSampleBinding Binding, VerifiedDispatchTarget Target,
    VerifiedInstanceRoute Route, long RequiredContext, int? ManagedOperationTimeoutMs = null);

internal sealed record TuningOriginal(Guid Request, TuningCountReceipt Count, TuningOriginalPhase Phase,
    string? Ticket = null, Guid? Operation = null, Guid? Use = null);

internal sealed record TuningLease(TuningAcquire Acquire, TuningLeasePhase Phase, string? ExclusionSha256,
    ImmutableArray<Guid> Challenges, ImmutableArray<TuningCountReceipt> Counts, ImmutableArray<TuningOriginal> Originals,
    int CountCalls, long CountBytes, Guid? LastIdleChallenge = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] ManagerWriterIncarnation? LastIdleWriter = null,
    int? BaselineReserve = null, long? BaselineContext = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] long DrainProbeSequence = 0);
internal sealed record TuningBrokerState(TuningLease? Current, ImmutableArray<TuningAcquire> Released,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] long ReplayFloorMilliseconds = 0)
{
    internal static readonly TuningBrokerState Empty = new(null, []);

    internal bool IsValid(ServingBrokerBinding binding) => !Released.IsDefault && ReplayFloorMilliseconds >= 0 &&
        Released.Length <= TuningBrokerProtocol.ReleasedLimit &&
        Released.All(static entry => entry is not null && entry.IsValid()) &&
        (Current is null || Current.Acquire is { } acquire && acquire.IsValid() && acquire.Route == binding.Route &&
            Enum.IsDefined(Current.Phase) && (Current.ExclusionSha256 is null ||
                OperationHeadProtocol.IsCanonicalDigest(Current.ExclusionSha256)) &&
            !Current.Challenges.IsDefault && Current.Challenges.Length <= TuningBrokerProtocol.ChallengeLimit &&
            !Current.Counts.IsDefault && Current.Counts.Length <= TuningBrokerProtocol.CountLimit &&
            !Current.Originals.IsDefault && Current.Originals.Length <= TuningBrokerProtocol.OriginalLimit &&
            Current.CountCalls is >= 0 and <= TuningBrokerProtocol.CountLimit &&
            Current.CountBytes is >= 0 and <= TuningBrokerProtocol.CountByteLimit &&
            Current.DrainProbeSequence is >= 0 and <= TuningBrokerProtocol.DrainProbeSequenceLimit);
}

internal readonly record struct TuningBrokerReply(TuningBrokerOutcome Outcome);

internal enum ManagerTuningAction { Acquire = 1, Read, Observe, Count, Claim, Release }
internal sealed record ManagerTuningRequest(ManagerTuningAction Action, TuningAcquire Acquire, Guid Challenge,
    Guid? Original = null, string? BodySha256 = null, int BodyLength = 0, int OutputAllowance = 0,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] ManagerWriterIncarnation? CurrentWriter = null)
{
    internal bool IsValid() => Acquire is { } acquire && acquire.IsValid() &&
        (CurrentWriter is null || CurrentWriter.IsValid(acquire.Authority.Writer)) && Action switch
    {
        ManagerTuningAction.Acquire or ManagerTuningAction.Release => Challenge != Guid.Empty &&
            Original is null && BodySha256 is null && BodyLength == 0 && OutputAllowance == 0,
        ManagerTuningAction.Read => Challenge == Guid.Empty && Original != Guid.Empty &&
            BodySha256 is null && BodyLength == 0 && OutputAllowance == 0,
        ManagerTuningAction.Observe => new TuningExchange(acquire.Id, Challenge, TuningExchangeKind.Observe,
            Original, BodySha256, BodyLength).IsValid() && OutputAllowance == 0,
        ManagerTuningAction.Count => new TuningExchange(acquire.Id, Challenge, TuningExchangeKind.Count,
            Original, BodySha256, BodyLength).IsValid() && OutputAllowance == 0,
        ManagerTuningAction.Claim => Challenge == Guid.Empty && Original is not null && Original != Guid.Empty &&
            OperationHeadProtocol.IsCanonicalDigest(BodySha256) && BodyLength == 0 && OutputAllowance > 0,
        _ => false,
    };
}

internal sealed record ManagerTuningReply(TuningBrokerOutcome Outcome, TuningCountReceipt? Count = null,
    TuningNativeObservation? Observation = null, TuningOriginal? Original = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? MaximumBodyBytes = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] TuningRefusalStage? RefusalStage = null);

internal sealed record TuningNativeCount(Guid Lease, Guid Challenge, Guid Use, string CapabilitySha256,
    string ExclusionSha256, int MediaInputs, bool ExactFinalPreparation, TuningCountReceipt Count);

internal sealed record TuningNativeObservation(Guid Lease, Guid Use, TuningIdleEvidence Idle, int ContextReserve,
    bool ExactSettings, TuneTarget? Target, TuneHardware? Hardware, TuningNativeMeasurement? Measurement);

internal sealed record TuningNativeMeasurement(Guid Request, Guid Use, string BodySha256, string RenderedTokensSha256,
    bool Complete, bool Admitted, int Attempts, int Errors, int PromptTokens, int OutputAllowance, int? ReusedTokens,
    int? ServedOutputTokens, int? DecodeWorkTokens, long? PrefillMicroseconds, long? DecodeMicroseconds, int? ContextReserve = null)
{
    internal bool Binds(TuningOriginal expected) => Request == expected.Request && Use == expected.Use &&
        BodySha256 == expected.Count.BodySha256 && ContextReserve == expected.Count.ContextReserve && Complete && Attempts >= 0 && Errors >= 0;
}

internal enum WriterTuningAction { Acquire = 1, Read, Observe, Count, Start, Release }

internal sealed record WriterTuningRequest(WriterTuningAction Action, Guid Lease, string Engine, string Model,
    string Profile, string RecipeSha256, Guid Challenge, Guid? Original = null, int BodyLength = 0)
{
    internal const string Path = "/tune/v1";

    internal bool IsValid() => TuningBrokerProtocol.IssuedAt(Lease) is not null && HeadReadScope.IsName(Engine) &&
        HeadReadScope.IsName(Model) && HeadReadScope.IsName(Profile) && OperationHeadProtocol.IsCanonicalDigest(RecipeSha256) &&
        Action switch
        {
            WriterTuningAction.Acquire or WriterTuningAction.Release => Challenge != Guid.Empty && Original is null && BodyLength == 0,
            WriterTuningAction.Read => Challenge == Guid.Empty && Original != Guid.Empty && BodyLength == 0,
            WriterTuningAction.Observe => Challenge != Guid.Empty && Original != Guid.Empty && BodyLength == 0,
            WriterTuningAction.Count => Challenge != Guid.Empty && Original is null && BodyLength is > 0 and <= RemoteManagerProtocol.MaximumBody,
            WriterTuningAction.Start => Challenge == Guid.Empty && Original is not null && Original != Guid.Empty &&
                BodyLength is > 0 and <= RemoteManagerProtocol.MaximumBody,
            _ => false,
        };
}

[JsonSourceGenerationOptions(IgnoreReadOnlyProperties = true,
    UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow, AllowDuplicateProperties = false,
    RespectNullableAnnotations = true, RespectRequiredConstructorParameters = true)]
[JsonSerializable(typeof(WriterTuningRequest))]
[JsonSerializable(typeof(ManagerTuningRequest))]
[JsonSerializable(typeof(ManagerTuningReply))]
[JsonSerializable(typeof(TuningNativeCount))]
[JsonSerializable(typeof(TuningNativeObservation))]
internal sealed partial class TuningTransportJson : JsonSerializerContext;

internal static class TuningBrokerProtocol
{
    internal const int OriginalLimit = 4;
    internal const int CountLimit = 96;
    internal const long CountByteLimit = 32L * 1024 * 1024;
    internal const int ChallengeLimit = CountLimit + 32;
    internal const int DrainChallengeVersion = 8;
    internal const long DrainProbeSequenceLimit = (1L << 62) - 1;

    // One durable sequence per lease replaces the append-only release-probe replay list.
    // Reserve the UUIDv8 namespace for broker-issued drain probes.
    internal static Guid DrainChallenge(Guid lease, long sequence)
    {
        Span<byte> bytes = stackalloc byte[16];
        _ = lease.TryWriteBytes(bytes, bigEndian: true, out _);
        bytes[6] = (byte)((DrainChallengeVersion << 4) | (bytes[6] & 0x0f));
        BinaryPrimitives.WriteUInt64BigEndian(bytes[8..], (1UL << 63) | (ulong)sequence);
        return new(bytes, bigEndian: true);
    }
    internal const int ReleasedLimit = 16;
    internal static readonly TimeSpan LeaseLifetime = TimeSpan.FromMinutes(10);
    internal static readonly TimeSpan ClockSkew = TimeSpan.FromSeconds(2);

    // The timestamp is part of the original operation ID. Once it has aged out, the
    // unmodified ID cannot be presented again with a newly minted expiry.
    internal static DateTimeOffset? IssuedAt(Guid id)
    {
        if (id.Version != 7) return null;
        var hex = id.ToString("N");
        if (!long.TryParse(hex.AsSpan(0, 12), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var time) ||
            time > DateTimeOffset.MaxValue.ToUnixTimeMilliseconds() - (long)LeaseLifetime.TotalMilliseconds)
            return null;
        return DateTimeOffset.FromUnixTimeMilliseconds(time);
    }

    // Stock v1 measures only one canonical private text turn. Both count and generation
    // validate the same bytes before the independently attested native render is used.
    internal static int ReadTextAllowance(ReadOnlyMemory<byte> body, string model)
    {
        try
        {
            using var document = JsonDocument.Parse(body, new JsonDocumentOptions { MaxDepth = 5, AllowDuplicateProperties = false });
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object || root.EnumerateObject().Count() != 6 ||
                !root.TryGetProperty("model", out var target) || target.ValueKind != JsonValueKind.String || target.GetString() != model ||
                !root.TryGetProperty("stream", out var stream) || stream.ValueKind != JsonValueKind.True ||
                !root.TryGetProperty("reasoning_effort", out var mode) || mode.ValueKind != JsonValueKind.String || mode.GetString() != "none" ||
                !root.TryGetProperty("temperature", out var temperature) || temperature.ValueKind != JsonValueKind.Number ||
                !temperature.TryGetInt32(out var setting) || setting != 0 ||
                !root.TryGetProperty("max_tokens", out var maximum) || maximum.ValueKind != JsonValueKind.Number ||
                !maximum.TryGetInt32(out var allowance) || allowance <= 0 ||
                !root.TryGetProperty("messages", out var messages) || messages.ValueKind != JsonValueKind.Array ||
                messages.GetArrayLength() != 1 || messages[0] is not { ValueKind: JsonValueKind.Object } message ||
                message.EnumerateObject().Count() != 2 || !message.TryGetProperty("role", out var role) ||
                role.ValueKind != JsonValueKind.String || role.GetString() != "user" ||
                !message.TryGetProperty("content", out var content) || content.ValueKind != JsonValueKind.String)
                return 0;
            return allowance;
        }
        catch (JsonException) { return 0; }
    }

    internal static string Digest(ReadOnlySpan<byte> body) => Convert.ToHexString(SHA256.HashData(body));
}
