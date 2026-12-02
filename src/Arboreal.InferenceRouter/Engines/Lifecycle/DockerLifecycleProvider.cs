using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace Arboreal.InferenceRouter.Lifecycle;

/// <summary>Native lifecycle: the router talks to the Docker Engine API itself instead of running a
/// program that talks to it. Two things come with that, and they are the whole reason for it. The router
/// can prove what it owns (labels it wrote itself), so switching a model never touches a container
/// somebody else started. And every step is a request with a status code, so a refusal is something the
/// operator can read rather than the tail of a script's stderr.</summary>
/// <remarks>
/// Deliberate limits:
/// <list type="bullet">
/// <item>It never pulls. An image that is not already on the host is a preflight failure, because a
/// multi-gigabyte pull inside a switch is an outage with extra steps.</item>
/// <item>It never escalates. A daemon it cannot reach, or a socket it is not allowed to use, produces one
/// actionable message and stops there (decision: refuse rather than re-exec under sudo).</item>
/// <item>It never stops a container whose labels it did not write, even if the daemon's own filter handed
/// it back.</item>
/// </list>
/// </remarks>
public sealed partial class DockerLifecycleProvider : IEngineLifecycleProvider, IDisposable
{
    public const string ProviderKind = "docker";

    public const string LabelRouter = "arboreal.router";
    public const string LabelEngine = "arboreal.engine";
    public const string LabelModel = "arboreal.model";
    internal const string LabelProfile = "arboreal.profile";

    private readonly record struct DaemonTransport(Uri BaseAddress, string? UnixPath)
    {
        public bool Matches(DaemonTransport other) => UnixPath is not null || other.UnixPath is not null
            ? string.Equals(UnixPath, other.UnixPath, StringComparison.Ordinal)
            : string.Equals(BaseAddress.AbsoluteUri, other.BaseAddress.AbsoluteUri, StringComparison.Ordinal);
    }

    private readonly record struct NativeScope(string EngineName, string RouterId, DaemonTransport Daemon);

    private readonly DockerLifecycleConfig _cfg;
    private readonly bool _localManaged;
    private readonly string[] _command;
    private readonly string[] _env;
    private readonly NativeScope _scope;
    private readonly HttpClient _http;
    private readonly HttpMessageHandler? _ownedHandler;
    // Shared by coordinated switches, direct writes, and the runtime's final restoration decision.
    // Never dispose the gate while cancelled or in-flight owners can still unwind.
    private readonly SemaphoreSlim _operations = new(1, 1);
    private readonly HashSet<string> _issuedPeerIds = new(StringComparer.OrdinalIgnoreCase);
    private PendingPeerWrite? _pendingPeerWrite;
    private PendingLocalLaunch? _pendingLocalLaunch;
    private sealed record PendingLocalLaunch(string Locator, string Model, string Profile, string Image, bool Starting);
    private int _disposed;

    private enum PeerWriteKind { Stop, Delete }
    private readonly record struct PendingPeerWrite(PeerWriteKind Kind, string ContainerId);

    public DockerLifecycleProvider(DockerLifecycleConfig cfg, string engineName, HttpMessageHandler? handler = null)
        : this(cfg, engineName, handler, localManaged: false) { }

    internal DockerLifecycleProvider(DockerLifecycleConfig cfg, string engineName, HttpMessageHandler? handler, bool localManaged)
    {
        _localManaged = localManaged;
        _scope = new NativeScope(engineName, cfg.RouterId, ResolveDaemon(cfg.Socket, engineName));
        _cfg = cfg;
        _command = cfg.Command.ToArray();
        _env = cfg.Env.ToArray();
        _ownedHandler = handler is null ? CreateDaemonHandler(_scope.Daemon.UnixPath) : null;
        try { _http = CreateDaemonClient(_scope.Daemon.BaseAddress, handler ?? _ownedHandler!); }
        catch
        {
            _ownedHandler?.Dispose();
            throw;
        }
    }

    private static HttpClient CreateDaemonClient(Uri baseAddress, HttpMessageHandler handler)
    {
        var client = new HttpClient(handler, disposeHandler: false);
        try
        {
            client.BaseAddress = baseAddress;
            client.Timeout = Timeout.InfiniteTimeSpan; // Each call carries its own token.
            return client;
        }
        catch
        {
            client.Dispose();
            throw;
        }
    }

    private static SocketsHttpHandler CreateDaemonHandler(string? socketPath)
    {
        var handler = new SocketsHttpHandler
        {
            // A system proxy or redirect could send container control to a different daemon.
            UseProxy = false,
            AllowAutoRedirect = false,
        };
        if (socketPath is { } path)
            handler.ConnectCallback = (_, ct) => ConnectUnixAsync(path, ct);
        return handler;
    }

    public string Kind => ProviderKind;

    internal bool ProjectsCapturedConfig(string engineName, DockerLifecycleConfig configuration) =>
        ReferenceEquals(_cfg, configuration) && string.Equals(_scope.EngineName, engineName, StringComparison.Ordinal);

    internal static void ValidateDaemonAddress(string configured, string engineName) =>
        _ = ResolveDaemon(configured, engineName);

    internal void ValidateScope(string engineName, DockerLifecycleConfig expected)
    {
        if (!string.Equals(_scope.EngineName, engineName, StringComparison.Ordinal))
            throw ScopeMismatch(engineName, "engine name");
        if (!string.Equals(_scope.RouterId, expected.RouterId, StringComparison.Ordinal))
            throw ScopeMismatch(engineName, "docker.router_id");
        if (!_scope.Daemon.Matches(ResolveDaemon(expected.Socket, engineName)))
            throw ScopeMismatch(engineName, "docker.socket");
    }

    private static RouterConfigException ScopeMismatch(string engineName, string field) => new(
        $"engine.{WireText.Ident(engineName)}: injected Docker lifecycle provider {field} does not match");

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _http.Dispose();
        _ownedHandler?.Dispose();
    }

    internal Task EnterOperationAsync(CancellationToken ct) => _operations.WaitAsync(ct);
    internal void ExitOperation() => _operations.Release();

    private static bool IsFullContainerId(string? id) => id is { Length: 64 } && id.All(char.IsAsciiHexDigit);

    // Only Stop/DELETE contributes this incumbent evidence. The caller holds the operation gate.
    internal bool CanRestoreIncumbentUnderGate(string? id) =>
        Volatile.Read(ref _disposed) == 0 && _pendingPeerWrite is null && _pendingLocalLaunch is null &&
        (IsFullContainerId(id) ? !_issuedPeerIds.Contains(id!) : _issuedPeerIds.Count == 0);

    private LifecycleResult? PeerWriteRefusal() => Volatile.Read(ref _disposed) != 0
        ? LifecycleResult.Fail("native_provider_disposed", "the Docker lifecycle provider has been closed")
        : _pendingLocalLaunch is not null
            ? LifecycleResult.Fail("native_launch_unresolved", "Inspect the outstanding local launch before another mutation.")
        : _pendingPeerWrite is { } pending
            ? LifecycleResult.Fail("native_peer_mutation_unresolved",
                $"{pending.Kind} of container {pending.ContainerId} requires verified absence and fresh ownership inventory")
            : null;

    public ReadinessPolicy Readiness(LifecycleTarget target) =>
        new(_cfg.WaitHealth, TimeSpan.FromMilliseconds(_cfg.WaitTimeoutMs));

    public async ValueTask<LifecycleResult> PreflightAsync(LifecycleTarget target, CancellationToken ct)
    {
        if (UnqualifiedLaunch() is { } refusal) return refusal;
        if (_cfg.ImageIdentity is not { } identity) return MissingImageIdentity();
        if (_cfg.UsesVllmArgv && (!OperatingSystem.IsLinux() || _scope.Daemon.UnixPath is null))
            return LifecycleResult.Fail("vllm_argv_unavailable", "The vLLM process source requires a local Linux Docker daemon.");

        // Reachability first: every later failure is ambiguous if the daemon is not answering at all.
        var (ok, versionBody, failure) = await CallAsync(
            HttpMethod.Get, $"{_cfg.ApiVersion}/version", null, ct).ConfigureAwait(false);
        if (!ok) return failure!;
        var version = TryRead(versionBody, DockerJsonContext.Default.DockerVersionResponse);
        if (version is not null && !ApiVersionAtLeast(version.ApiVersion, _cfg.ApiVersion))
            return LifecycleResult.Fail(
                $"daemon_api_{version.ApiVersion}_below_{_cfg.ApiVersion}",
                $"this daemon is older than the pinned API version {_cfg.ApiVersion}: raise the engine's docker.api_version to what the daemon reports, or update the daemon");

        // The image has to be here already. A pull during a switch is an outage.
        var imageRef = _cfg.Image;
        var (imageOk, imageBody, imageFailure) = await CallAsync(
            HttpMethod.Get, $"{_cfg.ApiVersion}/images/{Uri.EscapeDataString(imageRef)}/json", null, ct).ConfigureAwait(false);
        if (!imageOk)
        {
            if (imageFailure!.Reason == "http_404")
                return LifecycleResult.Fail(
                    $"image_not_present {imageRef}",
                    $"image {imageRef} is not on this host and the router never pulls: load it (docker load, or a pull by hand) before switching {target.Model} here");
            return imageFailure!;
        }

        var image = TryRead(imageBody, DockerJsonContext.Default.DockerImageInspectResponse);
        if (ImageIdentityFailure(image, identity) is { } identityFailure) return identityFailure;
        if (_cfg.UsesVllmArgv &&
            (image?.Config?.Entrypoint is not ["bash", "docker/entrypoint.sh"] ||
             (BuildCreateRequest(target, identity).Cmd ?? image.Config.Cmd) is not ["single"]))
            return LifecycleResult.Fail("vllm_launch_unsupported", "The pinned image must use the supported single vLLM launcher.");
        return LifecycleResult.Ok($"daemon_ok image={imageRef}");
    }

    private LifecycleResult? UnqualifiedLaunch()
    {
        if (_localManaged) return null;
        if (_cfg.HasUnqualifiedTargetDocker)
            return LifecycleResult.Fail("docker_target_not_qualified",
                "serving-tier Docker targets are available for offline configuration checks only; use an externally managed engine until target qualification is available");
        if (_cfg.HasUnqualifiedLaunchOptions)
            return LifecycleResult.Fail("docker_launch_options_not_qualified",
                _cfg.ContainerPolicy is null
                    ? "remove docker.entrypoint and docker.ipc_mode for native startup or use an externally managed engine until launch options are qualified"
                    : "Docker container policy options are available for offline configuration checks only");
        return _cfg.Resources is null ? null : LifecycleResult.Fail("docker_resources_not_qualified",
            "native Docker resources are available for offline configuration checks only; leave this target under external management until host qualification is available");
    }

    private static LifecycleResult MissingImageIdentity() => LifecycleResult.Fail(
        "image_identity_required", "set docker.image_id, docker.image_repo_digest and docker.image_platform before switching");

    private static LifecycleResult? ImageIdentityFailure(DockerImageInspectResponse? image, DockerImageIdentity expected)
    {
        if (image is null)
            return LifecycleResult.Fail("image_inspect_unverifiable",
                "check that this daemon returns valid JSON for the configured image lookup");
        if (!DockerImageIdentity.IsFullSha256(image.Id.AsSpan()))
            return LifecycleResult.Fail("image_id_unverifiable",
                "check that this daemon reports a full sha256 image ID for the configured image lookup");
        if (!string.Equals(image.Id, expected.Id, StringComparison.Ordinal))
            return LifecycleResult.Fail("image_id_mismatch",
                "use the image that matches docker.image_id or update the pins for the intended image");

        if (image.RepoDigests is not { } digests || !digests.Any(DockerImageIdentity.IsNamedDigest))
            return LifecycleResult.Fail("image_repo_digest_unverifiable",
                "use an image with a named repository digest reported by this daemon");
        if (!digests.Contains(expected.RepoDigest, StringComparer.Ordinal))
            return LifecycleResult.Fail("image_repo_digest_mismatch",
                "use the image that reports docker.image_repo_digest or update the pins for the intended image");

        var variant = image.Variant;
        if (!DockerImageIdentity.IsPlatformSegment(image.Os) || !DockerImageIdentity.IsPlatformSegment(image.Architecture) ||
            (!string.IsNullOrEmpty(variant) && !DockerImageIdentity.IsPlatformSegment(variant)))
            return LifecycleResult.Fail("image_platform_unverifiable",
                "check that this daemon reports the image OS, architecture and any platform variant");
        var platform = string.IsNullOrEmpty(variant)
            ? $"{image.Os}/{image.Architecture}"
            : $"{image.Os}/{image.Architecture}/{variant}";
        if (!string.Equals(platform, expected.Platform, StringComparison.Ordinal))
            return LifecycleResult.Fail("image_platform_mismatch",
                "use the image for docker.image_platform or update the pins for the intended image");

        return null;
    }

    /// <summary>Read unfiltered Docker inventory for the host boundary. A Docker inventory alone
    /// cannot grant exclusive host authority: it omits other launchers and host processes.</summary>
    internal async ValueTask<HostOccupancy> ObserveExclusiveHostAsync(
        Guid queryId, IReadOnlySet<string> managedEngines, CancellationToken ct)
    {
        var (ok, body, _) = await CallAsync(HttpMethod.Get, $"{_cfg.ApiVersion}/containers/json?all=true",
            null, ct, requiredStatus: 200).ConfigureAwait(false);
        var containers = ok ? TryRead(body, DockerJsonContext.Default.ListDockerContainerSummary) : null;
        if (containers is not null)
        {
            foreach (var container in containers)
            {
                if (container is null || container.State is not ("running" or "restarting" or "paused")) continue;
                var labels = container.Labels;
                if (labels is null || !labels.TryGetValue(LabelRouter, out var router) || router != _scope.RouterId ||
                    !labels.TryGetValue(LabelEngine, out var engine) || !managedEngines.Contains(engine))
                    return new HostOccupancy(queryId, HostOccupancyKind.Foreign);
            }
        }

        return new HostOccupancy(queryId, HostOccupancyKind.Unknown);
    }

    /// <summary>Preserve a pending operation after a lost Docker response. Docker inventory and
    /// inspect cannot supply a terminal receipt for the operation ID or rule out a delayed effect.</summary>
    internal static HostMutationOutcome ReconcileUnacknowledgedHostMutation(HostMutation operation) =>
        new(operation, HostMutationStatus.UnknownAfterIssue);

    public async ValueTask<IReadOnlyList<EnginePeer>> OwnedPeersAsync(LifecycleTarget target, CancellationToken ct)
    {
        await EnterOperationAsync(ct).ConfigureAwait(false);
        try { return await OwnedPeersUnderGateAsync(ct).ConfigureAwait(false); }
        finally { ExitOperation(); }
    }

    internal async ValueTask<IReadOnlyList<EnginePeer>> OwnedPeersUnderGateAsync(CancellationToken ct)
    {
        if (Volatile.Read(ref _disposed) != 0) return [FailedPeer("native_provider_disposed")];
        if (_localManaged && (_pendingLocalLaunch is not null || _pendingPeerWrite is not null))
            return await ReconcileLocalWriteAsync(ownerActive: null, ct).ConfigureAwait(false);
        var pending = _pendingPeerWrite;
        if (pending is { } held)
        {
            var path = $"{_cfg.ApiVersion}/containers/{Uri.EscapeDataString(held.ContainerId)}/json";
            var absence = await CallAsync(HttpMethod.Get, path, null, ct, requiredStatus: 404).ConfigureAwait(false);
            if (!absence.Ok) return [FailedPeer("native_peer_mutation_unresolved")];
        }

        var peers = await ReadOwnedPeersAsync(pending?.ContainerId, ct).ConfigureAwait(false);
        if (pending is not null && !peers.Any(peer => peer.QueryFailed))
        {
            ct.ThrowIfCancellationRequested();
            _pendingPeerWrite = null;
        }
        return peers;
    }

    private async ValueTask<IReadOnlyList<EnginePeer>> ReadOwnedPeersAsync(string? recoveringId, CancellationToken ct)
    {
        // Ask the daemon to filter, then prove the labels locally: the filter is an optimisation, the
        // labels are the ownership proof.
        // Built through the source-generated context: router_id and the engine name come from config,
        // and pasting them into JSON would let a quote or a brace change which containers are listed.
        var filterBody = new DockerListFilter
        {
            Label = [$"{LabelRouter}={_scope.RouterId}", $"{LabelEngine}={_scope.EngineName}"],
        };
        var filter = System.Text.Json.JsonSerializer.Serialize(filterBody, DockerJsonContext.Default.DockerListFilter);
        var (ok, bodies, failure) = await CallAsync(
            HttpMethod.Get, $"{_cfg.ApiVersion}/containers/json?all=true&filters={WebUtility.UrlEncode(filter)}", null, ct,
            requiredStatus: recoveringId is null && !_localManaged ? null : 200).ConfigureAwait(false);
        if (!ok)
        {
            // An unreachable daemon is not "no peers": pretending otherwise would let a switch proceed
            // and start a second copy of a model that is already running.
            return [FailedPeer(failure!.Reason ?? "unknown")];
        }

        if (string.IsNullOrWhiteSpace(bodies) && recoveringId is null && !_localManaged) return [];
        var list = TryRead(bodies, DockerJsonContext.Default.ListDockerContainerSummary);
        if (list is null)
        {
            // A body we cannot read is not "no containers". Treating a malformed answer as an empty
            // list is how a router starts a second copy of a model that is already loaded.
            return [FailedPeer("unparsable_container_list")];
        }
        var peers = new List<EnginePeer>(list.Count);
        var ids = recoveringId is null && !_localManaged ? null : new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var c in list)
        {
            if (c is null || (ids is not null &&
                (!IsFullContainerId(c.Id) || StringComparer.OrdinalIgnoreCase.Equals(recoveringId, c.Id) || !ids.Add(c.Id!))))
                return [FailedPeer("unverifiable_container_inventory")];
            var ours = c.Labels is not null
                && c.Labels.TryGetValue(LabelRouter, out var router) && router == _scope.RouterId
                && c.Labels.TryGetValue(LabelEngine, out var engine) && engine == _scope.EngineName;
            var model = c.Labels is not null && c.Labels.TryGetValue(LabelModel, out var m) ? m : null;
            var profile = c.Labels is not null && c.Labels.TryGetValue(LabelProfile, out var p) ? p : null;
            peers.Add(new EnginePeer(c.Id ?? "", c.Image ?? "", model, ours)
            {
                ContainerState = c.State,
                EffectiveProfile = profile,
                ImageId = c.ImageId,
            });
        }
        return peers;
    }

    public ValueTask<LifecycleResult> StopAsync(
        LifecycleTarget target, IReadOnlyList<EnginePeer> peers, CancellationToken ct) =>
        StopWithObservationsAsync(peers, observe: null, ct);

    internal async ValueTask<LifecycleResult> StopWithObservationsAsync(
        IReadOnlyList<EnginePeer> peers, Action<NativePeerStop>? observe, CancellationToken ct)
    {
        await EnterOperationAsync(ct).ConfigureAwait(false);
        try { return await StopUnderGateAsync(peers, observe, ct).ConfigureAwait(false); }
        finally { ExitOperation(); }
    }

    internal async ValueTask<LifecycleResult> StopUnderGateAsync(
        IReadOnlyList<EnginePeer> peers, Action<NativePeerStop>? observe, CancellationToken ct,
        LocalLifecycleGroup.Lease? recovery = null)
    {
        if (PeerWriteRefusal() is { } blocked) return blocked;
        if (UnqualifiedLaunch() is { } refusal) return refusal;

        var observations = new List<NativePeerStop>(peers.Count);
        foreach (var peer in peers)
        {
            if (!peer.OwnedByUs)
                return LifecycleResult.Fail(
                    $"refused_to_stop_unowned {peer.Id}",
                    "the lifecycle provider was asked to stop a container it did not start; this is a bug, not a configuration problem")
                    .WithNativeStops(observations);
            if (!IsFullContainerId(peer.Id))
                return LifecycleResult.Fail("native_peer_id_unverifiable", "Docker must supply a full container ID before stop or removal")
                    .WithNativeStops(observations);

            var t = Math.Max(1, _cfg.StopTimeoutMs / 1000);
            var containerPath = $"{_cfg.ApiVersion}/containers/{Uri.EscapeDataString(peer.Id)}";
            if (recovery is { CanRecover: false })
                return LifecycleResult.Fail("recovery_owner_ended", "the original request ended before stop");
            var stop = await CallAsync(
                HttpMethod.Post, $"{containerPath}/stop?t={t}", null, ct,
                already: [304, 404], requiredStatus: 204, peerWrite: new(PeerWriteKind.Stop, peer.Id)).ConfigureAwait(false);
            var disposition = stop.Status switch
            {
                204 => NativeStopDisposition.Stopped,
                304 => NativeStopDisposition.AlreadyStopped,
                404 => NativeStopDisposition.Absent,
                409 => await InspectStopConflictAsync(peer.Id, containerPath, ct).ConfigureAwait(false),
                >= 200 and < 300 => NativeStopDisposition.Unconfirmed,
                _ => NativeStopDisposition.Failed,
            };
            var mayContinue = disposition is NativeStopDisposition.Stopped or NativeStopDisposition.AlreadyStopped
                or NativeStopDisposition.Absent;
            if (mayContinue) _pendingPeerWrite = null;
            if (recovery?.Adopt is not null && stop.Status != 204)
                return LifecycleResult.Fail("resident_stop_unconfirmed", "the exact running resident did not acknowledge stop");
            var conflict = stop.Status == 409;
            var remove = mayContinue && _cfg.RemoveStopped && !(conflict && disposition == NativeStopDisposition.Absent);
            var observation = new NativePeerStop(peer, disposition, remove
                ? NativeRemovalDisposition.Incomplete : NativeRemovalDisposition.NotRequested);
            observe?.Invoke(observation);
            if (!mayContinue)
            {
                observations.Add(observation);
                var failure = conflict
                    ? LifecycleResult.Fail("http_409",
                        $"the stop conflicted and Docker inspect could not verify that the exact owned container {peer.Id} had exited or was absent")
                    : stop.Failure!;
                return failure.WithNativeStops(observations);
            }

            if (remove)
            {
                if (recovery is { CanRecover: false })
                    return LifecycleResult.Fail("recovery_owner_ended", "the switch owner ended before removal");
                // A peer observed exited after a conflict can restart before DELETE. An unforced
                // DELETE lets the daemon refuse removal of the running peer.
                var removal = await CallAsync(
                    HttpMethod.Delete, conflict || recovery is not null ? containerPath : $"{containerPath}?force=true", null, ct,
                    already: [404], requiredStatus: 204, peerWrite: new(PeerWriteKind.Delete, peer.Id)).ConfigureAwait(false);
                if (removal.Ok) _pendingPeerWrite = null;
                observation = observation with
                {
                    Removal = removal.Status switch
                    {
                        204 => NativeRemovalDisposition.Removed,
                        404 => NativeRemovalDisposition.Absent,
                        >= 200 and < 300 => NativeRemovalDisposition.Unconfirmed,
                        _ => NativeRemovalDisposition.Failed,
                    },
                };
                observe?.Invoke(observation);
                if (!removal.Ok)
                {
                    observations.Add(observation);
                    return removal.Failure!.WithNativeStops(observations);
                }
            }
            observations.Add(observation);
        }
        return LifecycleResult.Ok($"stopped={peers.Count}").WithNativeStops(observations);
    }

    private async ValueTask<NativeStopDisposition> InspectStopConflictAsync(
        string id, string containerPath, CancellationToken ct)
    {
        // A prefix or a name cannot prove that the peer from inventory is absent.
        if (!IsFullContainerId(id)) return NativeStopDisposition.Unconfirmed;

        var inspect = await CallAsync(HttpMethod.Get, $"{containerPath}/json", null, ct,
            already: [404], requiredStatus: 200).ConfigureAwait(false);
        if (!inspect.Ok) return NativeStopDisposition.Unconfirmed;
        if (inspect.Status == 404) return NativeStopDisposition.Absent;

        var observed = TryRead(inspect.Body, DockerJsonContext.Default.DockerContainerInspectResponse);
        return MatchesOwnedContainer(observed?.Id, observed?.Config?.Labels, id)
            && observed?.State is { Status: "exited", Running: false, Restarting: false, Paused: false, Dead: false }
            ? NativeStopDisposition.AlreadyStopped : NativeStopDisposition.Unconfirmed;
    }

    private bool MatchesOwnedContainer(string? observedId, Dictionary<string, string>? labels, string id) =>
        labels is not null && observedId == id
        && labels.TryGetValue(LabelRouter, out var router) && router == _scope.RouterId
        && labels.TryGetValue(LabelEngine, out var engine) && engine == _scope.EngineName;

    public async ValueTask<LifecycleResult> LaunchAsync(LifecycleTarget target, CancellationToken ct)
    {
        await EnterOperationAsync(ct).ConfigureAwait(false);
        try { return await LaunchUnderGateAsync(target, ct).ConfigureAwait(false); }
        finally { ExitOperation(); }
    }

    internal async ValueTask<LifecycleResult> LaunchUnderGateAsync(LifecycleTarget target, CancellationToken ct)
    {
        if (PeerWriteRefusal() is { } blocked) return blocked;
        if (UnqualifiedLaunch() is { } refusal) return refusal;
        if (_cfg.ImageIdentity is not { } identity) return MissingImageIdentity();

        var body = BuildCreateRequest(target, identity);
        var json = System.Text.Json.JsonSerializer.Serialize(body, DockerJsonContext.Default.DockerCreateRequest);
        using var payload = new StringContent(json, Encoding.UTF8, "application/json");
        var createPath = $"{_cfg.ApiVersion}/containers/create";
        if (_localManaged)
        {
            ct.ThrowIfCancellationRequested();
            var name = "air-" + Guid.NewGuid().ToString("N", CultureInfo.InvariantCulture);
            _pendingLocalLaunch = new(name, target.Model, target.EffectiveProfile, identity.Id, Starting: false);
            createPath += "?name=" + name;
        }
        var create = await CallAsync(HttpMethod.Post, createPath, payload, ct).ConfigureAwait(false);
        if (!create.Ok)
        {
            if (create.Status is >= 400 and < 500) _pendingLocalLaunch = null;
            return create.Failure!;
        }

        var response = TryRead(create.Body, DockerJsonContext.Default.DockerCreateResponse);
        var id = response?.Id;
        if (string.IsNullOrEmpty(id) || (_localManaged && !IsFullContainerId(id)))
            return LifecycleResult.Fail("create_returned_no_id", "the daemon created a container but did not name it: check the daemon's logs");

        if (_pendingLocalLaunch is { } creating)
            _pendingLocalLaunch = creating with { Locator = id, Starting = true };
        var start = await CallAsync(
            HttpMethod.Post, $"{_cfg.ApiVersion}/containers/{Uri.EscapeDataString(id)}/start", null, ct,
            already: [304]).ConfigureAwait(false);
        if (!start.Ok)
        {
            // Keep the exact created ID for the next local owner even when Docker definitively refused Start.
            return start.Failure!;
        }
        _pendingLocalLaunch = null;

        return new LifecycleResult
        {
            Succeeded = true,
            Reason = $"container={id[..Math.Min(12, id.Length)]}",
            NativeLaunch = start.Status == 204
                ? new NativeLaunch(id, target.Model, target.EffectiveProfile, identity.Id)
                : null,
        };
    }

    internal DockerCreateRequest BuildCreateRequest(LifecycleTarget target, DockerImageIdentity image) =>
        BuildCreateRequest(_cfg, _scope.EngineName, _scope.RouterId, _command, _env, target, image);

    internal static DockerCreateRequest ProjectCreateRequest(DockerLifecycleConfig config, string engine,
        LifecycleTarget target, DockerImageIdentity image) =>
        BuildCreateRequest(config, engine, config.RouterId, config.Command, config.Env, target, image);

    private static DockerCreateRequest BuildCreateRequest(DockerLifecycleConfig config, string engine, string routerId,
        string[] command, string[] env, LifecycleTarget target, DockerImageIdentity image)
    {
        var launch = config.TargetPlans?.Resolve(target);
        var body = new DockerCreateRequest
        {
            Image = image.Id,
            Entrypoint = config.Entrypoint is { } executable ? [executable] : null,
            Healthcheck = launch?.Healthcheck is { } probe ? new DockerCreateHealthcheck
            {
                Test = ["CMD-SHELL", probe.Command],
                Interval = probe.IntervalNs,
                StartPeriod = probe.StartPeriodNs,
                Timeout = probe.TimeoutNs,
                Retries = probe.Retries,
            } : null,
            Labels = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                [LabelRouter] = routerId,
                [LabelEngine] = engine,
                [LabelModel] = launch?.Model ?? target.Model,
                [LabelProfile] = launch?.Profile ?? target.EffectiveProfile,
            },
            StopTimeoutSeconds = Math.Max(1, config.StopTimeoutMs / 1000),
        };
        if (launch is not null)
        {
            if (!launch.Command.IsEmpty) body.Cmd = launch.Command.ToArray();
            if (!launch.Env.IsEmpty) body.Env = launch.Env.ToArray();
        }
        else
        {
            if (command.Length > 0) body.Cmd = Expand(command, target, engine);
            if (env.Length > 0) body.Env = Expand(env, target, engine);
        }

        var resources = config.Resources;
        var binds = launch?.Binds ?? resources?.BindMounts ?? [];
        var memory = launch is null ? resources?.MemoryBytes : launch.MemoryBytes;
        var memorySwap = launch is null ? resources?.MemorySwapBytes : launch.MemorySwapBytes;
        var gpu = launch is null ? resources?.Gpu : launch.Gpu;
        var shm = launch is null ? resources?.ShmSizeBytes : launch.ShmSizeBytes;
        var policy = config.ContainerPolicy;
        if (config.HostPort is null && config.NetworkMode is null && config.IpcMode is null && policy is null &&
            resources is null && binds.IsEmpty && memory is null && memorySwap is null && gpu is null && shm is null) return body;

        var host = new DockerHostConfig
        {
            NetworkMode = config.NetworkMode,
            IpcMode = config.IpcMode,
            Init = policy?.Init,
            RestartPolicy = policy?.Restart is { } restart ? new DockerRestartPolicy(restart, 0) : null,
            LogConfig = policy?.LogRotation is { } rotation ? new DockerLogConfig("", new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["max-size"] = rotation.MaxSize,
                ["max-file"] = rotation.MaxFiles.ToString(CultureInfo.InvariantCulture),
            }) : null,
            Memory = memory,
            MemorySwap = memorySwap,
            ShmSize = shm,
        };
        body.HostConfig = host;
        if (config.HostPort is { } port)
        {
            var containerPort = $"{config.ContainerPort}/tcp";
            if (config.HasUnqualifiedTargetDocker || config.HasUnqualifiedLaunchOptions)
                body.ExposedPorts = new Dictionary<string, DockerExposedPort>(StringComparer.Ordinal)
                {
                    [containerPort] = new DockerExposedPort(),
                };
            host.PortBindings = new Dictionary<string, DockerPortBinding[]>(StringComparer.Ordinal)
            {
                [containerPort] = [new DockerPortBinding
                {
                    // Docker interprets an empty HostIp as every interface.
                    HostIp = config.HostIp,
                    HostPort = port.ToString(CultureInfo.InvariantCulture),
                }],
            };
        }
        if (!binds.IsEmpty)
            host.Mounts = [.. binds.Select(bind => new DockerMount("bind", bind.Source, bind.Target, bind.ReadOnly))];
        if (gpu is not null)
            host.DeviceRequests = [new DockerDeviceRequest("", gpu.All ? -1 : 0,
                gpu.All ? null : gpu.DeviceIds.ToArray(), [["gpu"]])];
        if (resources is null) return body;

        if (!resources.DevicePaths.IsEmpty)
            host.Devices = [.. resources.DevicePaths.Select(path => new DockerDeviceMapping(path, path, "rwm"))];
        host.NanoCpus = resources.NanoCpus;
        if (!resources.Ulimits.IsEmpty)
            host.Ulimits = [.. resources.Ulimits.Select(limit => new DockerLimit(limit.Name, limit.Soft, limit.Hard))];

        return body;
    }

    private static string[] Expand(string[] template, LifecycleTarget target, string engine)
    {
        var outValues = new string[template.Length];
        for (var i = 0; i < template.Length; i++)
        {
            outValues[i] = DockerTargetPlans.Expand(template[i], target.Model,
                target.Profile?.Name ?? target.Definition.Profile ?? "", engine);
        }
        return outValues;
    }

    internal static bool TryParseUnixSocket(string socket, out string path)
    {
        if (socket.StartsWith("unix://", StringComparison.OrdinalIgnoreCase))
        {
            path = socket["unix://".Length..];
            return path.Length > 0;
        }
        if (socket.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
            socket.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ||
            IsWindowsNamedPipe(socket))
        {
            path = "";
            return false;
        }
        // A bare value is a socket path, which is what an operator writes most often.
        path = socket;
        return path.Length > 0;
    }

    private static DaemonTransport ResolveDaemon(string socket, string engineName)
    {
        RejectWindowsNamedPipe(socket, engineName);
        if (!string.IsNullOrWhiteSpace(socket))
        {
            if (TryParseUnixSocket(socket, out var path))
            {
                if (!string.IsNullOrWhiteSpace(path) && !path.Contains('\0', StringComparison.Ordinal))
                    return new DaemonTransport(new Uri("http://docker.engine/"), path);
            }
            else if (Uri.TryCreate(socket.EndsWith('/', StringComparison.Ordinal) ? socket : socket + "/",
                UriKind.Absolute, out var address) &&
                (address.Scheme == Uri.UriSchemeHttp || address.Scheme == Uri.UriSchemeHttps))
                return new DaemonTransport(address, UnixPath: null);
        }
        throw new RouterConfigException($"engine.{WireText.Ident(engineName)}: docker.socket must name a Unix socket or an absolute HTTP(S) daemon base");
    }

    internal static void RejectWindowsNamedPipe(string? socket, string engineName)
    {
        if (IsWindowsNamedPipe(socket))
            throw new RouterConfigException($"engine.{WireText.Ident(engineName)}.docker.socket: Windows Docker named-pipe transport is unsupported");
    }

    private static bool IsWindowsNamedPipe(string? socket)
    {
        if (socket is null)
            return false;
        if (socket.StartsWith("npipe:", StringComparison.OrdinalIgnoreCase))
            return true;
        if (socket.Length < 3 || !IsPathSeparator(socket[0]) || !IsPathSeparator(socket[1]))
            return false;

        var serverAndShare = socket.AsSpan(2);
        var serverEnd = serverAndShare.IndexOfAny('\\', '/');
        if (serverEnd < 1)
            return false;
        var share = serverAndShare[(serverEnd + 1)..];

        // The extended UNC namespace adds a UNC component before the actual server name.
        if (serverEnd == 1 && serverAndShare[0] == '?' && HasPathComponent(share, "UNC"))
        {
            if (share.Length == 3)
                return false;
            serverAndShare = share[4..];
            serverEnd = serverAndShare.IndexOfAny('\\', '/');
            if (serverEnd < 1)
                return false;
            share = serverAndShare[(serverEnd + 1)..];
        }

        return HasPathComponent(share, "pipe");
    }

    private static bool HasPathComponent(ReadOnlySpan<char> path, string name) =>
        path.StartsWith(name, StringComparison.OrdinalIgnoreCase) &&
        (path.Length == name.Length || IsPathSeparator(path[name.Length]));

    private static bool IsPathSeparator(char character) => character is '\\' or '/';

    // The socket is not disposed on the success path because its ownership moves to the NetworkStream
    // that wraps it; the analyzers cannot see that transfer.
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Microsoft.Reliability",
        "CA2000:Dispose objects before losing scope",
        Justification = "Ownership transfers to the NetworkStream created below (ownsSocket: true).")]
    [System.Diagnostics.CodeAnalysis.SuppressMessage("IDisposableAnalyzers.Correctness",
        "IDISP001:Dispose created",
        Justification = "Ownership transfers to the NetworkStream created below (ownsSocket: true).")]
    private static async ValueTask<Stream> ConnectUnixAsync(string path, CancellationToken ct)
    {
        var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        try
        {
            await socket.ConnectAsync(new UnixDomainSocketEndPoint(path), ct).ConfigureAwait(false);
            return new NetworkStream(socket, ownsSocket: true);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    private static bool ApiVersionAtLeast(string? daemon, string pinned)
    {
        if (daemon is null) return true;        // daemon did not say: let the calls themselves decide
        if (!pinned.StartsWith('v', StringComparison.OrdinalIgnoreCase)) return true;
        var want = pinned[1..];
        return VersionToLong(daemon) >= VersionToLong(want);
    }

    private static string ContainerPath(string apiVersion, string id) =>
        $"{apiVersion}/containers/{Uri.EscapeDataString(id)}";

    private static string CreateContainerPath(string apiVersion) => $"{apiVersion}/containers/create";

    private static long VersionToLong(string version)
    {
        var parts = version.Split('.', 3);
        long acc = 0;
        foreach (var p in parts)
        {
            acc = acc * 1000 + (int.TryParse(p, CultureInfo.InvariantCulture, out var n) ? n : 0);
        }
        return acc;
    }

    private readonly record struct DockerCall(bool Ok, string Body, LifecycleResult? Failure, int? Status = null)
    {
        public void Deconstruct(out bool ok, out string body, out LifecycleResult? failure)
        {
            ok = Ok;
            body = Body;
            failure = Failure;
        }
    }

    private async ValueTask<DockerCall> CallAsync(
        HttpMethod method, string path, HttpContent? content, CancellationToken ct, int[]? already = null,
        int? requiredStatus = null, PendingPeerWrite? peerWrite = null)
    {
        // Every call carries its own deadline. Without it a daemon that accepts the connection and then
        // says nothing holds a switch open indefinitely, the engine stays in "switching", and the request
        // that triggered it waits on a socket that will never answer.
        using var callCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        callCts.CancelAfter(TimeSpan.FromMilliseconds(_cfg.CallTimeoutMs));
        HttpResponseMessage? response = null;
        try
        {
            using var request = new HttpRequestMessage(method, path);
            if (content is not null) request.Content = content;
            if (peerWrite is { } write)
            {
                callCts.Token.ThrowIfCancellationRequested();
                _issuedPeerIds.Add(write.ContainerId);
                _pendingPeerWrite = write;
            }
            callCts.Token.ThrowIfCancellationRequested();
            response = await _http.SendAsync(request, callCts.Token).ConfigureAwait(false);
            var body = await response.Content.ReadAsStringAsync(callCts.Token).ConfigureAwait(false);
            var status = (int)response.StatusCode;
            var accepted = requiredStatus is { } required ? status == required : response.IsSuccessStatusCode;
            if (accepted || (already is not null && Array.IndexOf(already, status) >= 0))
                return new DockerCall(true, body, null, status);

            // Which statuses mean "already in the desired state" is decided per call site, not here: a
            // 404 from stop means the container is gone, but a 404 from start means the container we were
            // just given an id for does not exist, and calling that a successful launch is worse than failing.

            var snippet = body.Trim();
            if (snippet.Length > 180) snippet = snippet[..180];
            var reason = $"http_{status}";
            var action = status switch
            {
                401 or 403 => $"the daemon refused the router ({status}); it will not escalate privileges: give the router user access to {_cfg.Socket}, or leave this engine on a delegated select command",
                404 => $"the daemon answered 404 for {path}: check the pinned API version {_cfg.ApiVersion} and that this engine's containers exist",
                409 => $"the daemon refused because of a conflict: {snippet}",
                >= 500 => $"the daemon failed ({status}) on {path}: {snippet}",
                _ => $"the daemon answered {status} for {method.Method} {path}: {snippet}",
            };
            return new DockerCall(false, body, LifecycleResult.Fail(reason, action), status);
        }
        catch (HttpRequestException ex)
        {
            return new DockerCall(false, "", LifecycleResult.Fail(
                $"daemon_unreachable {ex.Message}",
                $"cannot reach the Docker daemon at {_cfg.Socket}: start it, or point this engine's docker.socket somewhere the router user may reach — the router will not retry with elevated rights"));
        }
        catch (SocketException ex)
        {
            return new DockerCall(false, "", LifecycleResult.Fail(
                $"socket_unreachable {ex.Message}",
                $"the socket {_cfg.Socket} refused the connection: check its path and the router user's permission on it"));
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return new DockerCall(false, "", LifecycleResult.Fail(
                $"daemon_call_timeout_{_cfg.CallTimeoutMs}ms",
                $"the daemon at {_cfg.Socket} accepted the request and did not answer within {_cfg.CallTimeoutMs} ms: " +
                "check whether dockerd is wedged, or raise docker.call_timeout_ms if this host is slow"));
        }
        finally
        {
            response?.Dispose();
        }
    }

    /// <summary>Read a body the daemon may legitimately leave empty or fill with something that is not
    /// the shape we asked for. A malformed answer is an unknown, never a crash.</summary>
    private static T? TryRead<T>(string body, System.Text.Json.Serialization.Metadata.JsonTypeInfo<T> type)
    {
        if (string.IsNullOrWhiteSpace(body)) return default;
        try
        {
            return System.Text.Json.JsonSerializer.Deserialize(body, type);
        }
        catch (System.Text.Json.JsonException)
        {
            return default;
        }
    }

    private static EnginePeer FailedPeer(string reason) =>
        new(Id: "daemon:" + reason, Image: "", Model: null, OwnedByUs: false, QueryFailed: true);
}
