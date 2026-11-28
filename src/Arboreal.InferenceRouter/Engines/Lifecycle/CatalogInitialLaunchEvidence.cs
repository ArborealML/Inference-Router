using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Arboreal.InferenceRouter.Lifecycle;

internal sealed record CatalogInitialDevice(string CatalogDevice, string Path, uint Major, uint Minor, string PhysicalIdentity)
{
    internal bool IsValid() => HeadReadScope.IsName(CatalogDevice) && Major > 0 &&
        Path.StartsWith("/dev/", StringComparison.Ordinal) && !Path.Contains('\0', StringComparison.Ordinal) &&
        System.IO.Path.GetFullPath(Path) == Path && OperationHeadProtocol.IsCanonicalDigest(PhysicalIdentity);

    internal bool IsNvidiaGpu() => Major == 195 && Minor < 255 &&
        Path == FormattableString.Invariant($"/dev/nvidia{Minor}");
}

// Separate from generic enrollment. The protected observer issues this one approval for a
// specific host boot, physical coverage and current catalog. It never approves an alias.
internal sealed record CatalogInitialApproval(CatalogAuthorityScope Scope, EnrolledPairHead Head,
    EnrolledPlanKey Selected, string PlanDigest, string CreateDigest, DockerImageIdentity Image, string ApiVersion,
    string SocketPath, Uri Endpoint, Guid BootId, long OwnerGeneration, long CoverageGeneration,
    long IngressGeneration, ImmutableArray<CatalogInitialDevice> Devices)
{
    internal string Digest() => Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(this,
        CatalogInitialLaunchJsonContext.Default.CatalogInitialApproval)));

    internal bool IsValid() => Scope is { Reservation.Enrollment: { } enrollment } && Scope.IsValid() &&
        Head is not null && Head.Slot == Scope.Slot && Head.Partition == enrollment.Group &&
        Head.Generation == enrollment.Generation && Head.Revision >= 0 && HeadReadScope.IsName(Head.Daemon) &&
        HeadReadScope.IsName(Head.RouterId) && OperationHeadProtocol.IsCanonicalDigest(Head.Digest) &&
        HeadReadScope.IsName(Selected.Engine) && HeadReadScope.IsName(Selected.Model) && HeadReadScope.IsName(Selected.Profile) &&
        OperationHeadProtocol.IsCanonicalDigest(PlanDigest) && OperationHeadProtocol.IsCanonicalDigest(CreateDigest) &&
        Image is not null && SupervisedLaunchApproval.IsPinnedApiVersion(ApiVersion) &&
        !string.IsNullOrEmpty(SocketPath) && SocketPath[0] == '/' && !SocketPath.Contains('\0', StringComparison.Ordinal) &&
        Path.GetFullPath(SocketPath) == SocketPath && VerifiedDispatchEnvelope.IsHttpEndpoint(Endpoint) &&
        BootId != Guid.Empty && OwnerGeneration > 0 && CoverageGeneration > 0 && IngressGeneration > 0 &&
        !Devices.IsDefaultOrEmpty && Devices.Length <= CatalogAuthorityV2.MaxNames &&
        Devices.All(device => device is not null && device.IsValid()) &&
        Devices.Select(device => device.Path).Distinct(StringComparer.Ordinal).Count() == Devices.Length &&
        Devices.Select(device => (device.Major, device.Minor)).Distinct().Count() == Devices.Length;

    internal bool Matches(CatalogInitialApproval? other) => other is not null && IsValid() && other.IsValid() &&
        this with { Endpoint = other.Endpoint, Devices = other.Devices } == other &&
        VerifiedDispatchEnvelope.SameEffectiveUri(Endpoint, other.Endpoint) && Devices.SequenceEqual(other.Devices);

    internal bool Approves(CheckedEnrolledStartup startup, CheckedEnrolledTarget target) => IsValid() &&
        startup.Authority.Scope == Scope && startup.Authority.Catalog.Head == Head && target.Key == Selected &&
        target.PlanDigest == PlanDigest && target.EngineGrant.Daemon == Head.Daemon &&
        target.EngineGrant.SocketPath == SocketPath && target.Image == Image && target.ApiVersion == ApiVersion &&
        VerifiedDispatchEnvelope.SameEffectiveUri(target.Endpoint, Endpoint) && ApprovesIntent(target.Intent) &&
        CoversCatalog(startup.Authority.Catalog);

    internal bool ApprovesIntent(HostInitialLaunchIntent intent) => intent is { Plan: { } plan } && intent.IsValid() &&
        Selected == new EnrolledPlanKey(plan.Engine, plan.Model, plan.Tier ?? "") && PlanDigest == plan.Digest() &&
        CreateDigest == intent.CreateDigest && CoversDevices(intent);

    internal bool CoversCatalog(EnrolledCatalogAuthority catalog) =>
        Devices.Select(device => device.CatalogDevice).ToHashSet(StringComparer.Ordinal).SetEquals(catalog.Devices) &&
        catalog.Approvals.All(approval => CoversDevices(approval.Launch.Intent));

    private bool CoversDevices(HostInitialLaunchIntent intent) =>
        JsonSerializer.Deserialize(Convert.FromBase64String(intent.CreateBytes), DockerJsonContext.Default.DockerCreateRequest)
            is { HostConfig: { } host } &&
        (host.Devices is null || host.Devices.All(mapping => mapping.HostPath == mapping.ContainerPath &&
            mapping.Permissions == "rwm" && Devices.Any(device => device.Path == mapping.HostPath))) &&
        (host.DeviceRequests is null || Devices.Any(static device => device.IsNvidiaGpu()));
}

internal sealed record CatalogInitialGenesis(CatalogInitialApproval Approval, HostInitialLaunchIntent Intent,
    HostMutation Operation, string CheckpointDigest)
{
    internal bool IsValid(HostReservationScope scope) => Approval is not null && Approval.IsValid() &&
        Approval.Scope.Reservation == scope && Approval.ApprovesIntent(Intent) &&
        Intent.Plan.Matches(Operation, 1) && OperationHeadProtocol.IsCanonicalDigest(CheckpointDigest);

    internal bool Matches(CatalogInitialGenesis? other) => other is not null &&
        Operation == other.Operation && Intent == other.Intent && CheckpointDigest == other.CheckpointDigest &&
        Approval.Matches(other.Approval);

    internal SupervisedLaunchCommand Command => new(Approval.Scope.Reservation, Approval.Head, Approval.SocketPath,
        Operation, Approval.ApiVersion);
}

internal sealed record CatalogInitialDispatch(string ReservationDigest, string CheckpointDigest)
{
    internal bool IsValid() => OperationHeadProtocol.IsCanonicalDigest(ReservationDigest) &&
        OperationHeadProtocol.IsCanonicalDigest(CheckpointDigest);

    internal bool Matches(HostEnrolledSnapshot reservation, HostEffectCheckpointCommitment checkpoint,
        CatalogInitialGenesis genesis) => reservation.Record.State is { Phase: HostMutationPhase.Dispatching } state &&
        state.Pending == genesis.Operation && state.Owner == genesis.Operation.Engine && reservation.Digest == ReservationDigest &&
        checkpoint.State is { Phase: HostCheckpointPhase.LaunchDispatching, Transition: { } transition } &&
        transition.Launch == genesis.Operation && transition.Plan == genesis.Intent.Plan && checkpoint.Digest == CheckpointDigest;
}

internal sealed record CatalogInitialJournalState(CatalogInitialGenesis Genesis,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] CatalogInitialDispatch? Dispatch = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? CreateIssueDigest = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? AppliedInstance = null);

internal sealed record CatalogInitialHostEvidence(CatalogInitialApproval Approval, bool Pristine,
    string? ExactInstance, bool Running, HeldServingGeneration? Serving = null);

internal sealed record CatalogInitialEffects(SuccessorDaemonAuditRead Create, SuccessorDaemonAuditRead Start);

[JsonSourceGenerationOptions(UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
    AllowDuplicateProperties = false, RespectNullableAnnotations = true, RespectRequiredConstructorParameters = true)]
[JsonSerializable(typeof(CatalogInitialApproval))]
[JsonSerializable(typeof(SupervisedLaunchFrame))]
internal sealed partial class CatalogInitialLaunchJsonContext : JsonSerializerContext;
