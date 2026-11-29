using System.Globalization;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Arboreal.InferenceRouter.Lifecycle;
using Arboreal.InferenceRouter.Server.Commissioning;

namespace Arboreal.InferenceRouter.Server;

internal sealed record WorkstationPolicyEnrollment(int Version, Guid Domain, string Owner, string PrivateEngine, string WriterManifest,
    string WriterLeafSha256, Guid HumanLoweringGrant, string RuntimeDirectory, int LeaseMs)
{
    internal bool IsValid() => Version == 1 && Domain != Guid.Empty && OwnedPrivatePolicy.IsIdentifier(Owner) &&
        OwnedPrivatePolicy.IsIdentifier(PrivateEngine) && OperationHeadProtocol.IsCanonicalDigest(WriterManifest) && OperationHeadProtocol.IsCanonicalDigest(WriterLeafSha256) &&
        HumanLoweringGrant != Guid.Empty && ProtectedIngressStartup.IsCanonicalPath(RuntimeDirectory) &&
        LeaseMs is >= 500 and <= 10_000;
}

internal enum WorkstationPolicyAdminOperation { Enroll = 1, ReadLowerings, ApproveLowering }

internal sealed record WorkstationPolicyAdminRequest(WorkstationPolicyAdminOperation Operation, Guid Nonce,
    WorkstationCaller? Caller = null, CommercialSensitivityIntent? Intent = null, WorkstationApprovalLookup? Lookup = null);

internal sealed record WorkstationApprovalLookup(Guid Store, string Group, long Revision, string Operation)
{
    internal bool Matches(CommercialSensitivityIntent intent) => Store == intent.PolicyStore && Group == intent.Group &&
        Revision == intent.ExpectedRevision && Operation == intent.Operation && !intent.Sensitive;
}

internal sealed record WorkstationPolicyAdminReply(WorkstationPolicyAdminOperation Operation, Guid Nonce, bool Accepted,
    WorkstationLowering[]? Lowerings = null);

[JsonSourceGenerationOptions(UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow, AllowDuplicateProperties = false,
    RespectNullableAnnotations = true, RespectRequiredConstructorParameters = true)]
[JsonSerializable(typeof(WorkstationPolicyEnrollment))]
[JsonSerializable(typeof(WorkstationPolicyAdminRequest))]
[JsonSerializable(typeof(WorkstationPolicyAdminReply))]
[JsonSerializable(typeof(WorkstationProofs))]
internal sealed partial class WorkstationPolicyServiceJson : JsonSerializerContext;

[SupportedOSPlatform("linux")]
internal sealed class WorkstationPolicyService(WorkstationPolicyEnrollment enrollment, WorkstationPolicyState state,
    TimeProvider? retryClock = null)
{
    internal const string SocketName = "policy-authority.sock";
    internal const int FrameLimit = 64 * 1024;
    private static WorkstationPolicyServiceJson Json => WorkstationPolicyServiceJson.Default;
    private readonly object _leaseGate = new();
    private readonly TimeProvider _retryClock = retryClock ?? TimeProvider.System;
    internal Func<CommercialSensitivityApplied, bool>? RefuseAcknowledgmentForTests { get; init; }
    internal Func<CommercialSensitivityApplied, bool>? DropAcknowledgmentReplyForTests { get; init; }
    private Lease? _active;
    private long? _closedAt;
    private int _inFlight;

    internal static async Task<int> RunAsync(string directory, bool initialize, CancellationToken ct, string? preimageDirectory = null)
    {
        if (!OperationHeadLinux.Supported || OperationHeadLinux.EffectiveUid() != 0) throw Unavailable();
        var (enrollment, certificate) = ProtectedServingFiles.Read(directory, read =>
        {
            var enrolled = JsonSerializer.Deserialize(read("authority.json"), Json.WorkstationPolicyEnrollment);
            if (enrolled is null || !enrolled.IsValid()) throw Unavailable();
            var identity = ProtectedIngressStartup.ReadCertificate(read, "authority");
            return (enrolled, identity);
        });
        using (certificate)
        {
            if (certificate.GetCertHashString(HashAlgorithmName.SHA256) == enrollment.WriterLeafSha256) throw Unavailable();
            Func<string, bool, byte[]?>? readLegacy = null;
            if (preimageDirectory is not null)
            {
                _ = ProtectedServingFiles.Read(preimageDirectory, static _ => true);
                readLegacy = (group, proposed) => ReadLegacyPreimage(preimageDirectory, group, proposed);
            }
            using var state = await WorkstationPolicyState.OpenAsync(directory, enrollment.Domain, enrollment.HumanLoweringGrant,
                initialize, ct, readLegacy).ConfigureAwait(false);
            if (initialize || readLegacy is not null) return 0;
            await new WorkstationPolicyService(enrollment, state).ServeAsync(certificate, ct).ConfigureAwait(false);
            return 0;
        }
    }

    internal static byte[]? ReadLegacyPreimage(string directory, string group, bool proposed)
    {
        var name = "policy." + group + (proposed ? ".proposed" : ".confirmed");
        if (!File.Exists(Path.Combine(directory, name))) return null;
        try { return ProtectedServingFiles.Read(directory, read => read(name)); }
        catch (Exception error) when (error is IOException or InvalidOperationException) { return null; }
    }

    internal async Task ServeAsync(X509Certificate2 certificate, CancellationToken ct, Action? listeningForTests = null)
    {
        var path = enrollment.RuntimeDirectory;
        if (Encoding.UTF8.GetByteCount(Path.Combine(path, SocketName)) > 107) throw Unavailable();
        using var directory = OperationHeadLinux.OpenDirectory(path);
        var identity = OperationHeadLinux.DirectoryEntry(directory, OperationHeadLinux.EffectiveUid(), runtime: true);
        using var listener = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        var descriptor = directory.DangerousGetHandle().ToInt32().ToString(CultureInfo.InvariantCulture);
        listener.Bind(new AuthorityEndPoint($"/proc/self/fd/{descriptor}/{SocketName}"));
        using var pinned = OperationHeadLinux.Pin(directory, SocketName);
        var socket = OperationHeadLinux.BoundSocketEntry(pinned, identity);
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var pending = new List<Task>();
        try
        {
            _ = OperationHeadLinux.SecureSocket(directory, SocketName, socket);
            // After an authority restart, previously issued local writer leases may still be expiring.
            await Task.Delay(TimeSpan.FromMilliseconds(enrollment.LeaseMs), ct).ConfigureAwait(false);
            listener.Listen(64);
            listeningForTests?.Invoke();
            while (!ct.IsCancellationRequested)
            {
                pending.RemoveAll(static task => task.IsCompletedSuccessfully);
                if (pending.Count >= 64)
                {
                    var completed = await Task.WhenAny(pending).ConfigureAwait(false);
                    await completed.ConfigureAwait(false);
                    pending.Remove(completed);
                }
                var accepted = await listener.AcceptAsync(ct).ConfigureAwait(false);
                pending.Add(ServeAcceptedAsync());

                async Task ServeAcceptedAsync()
                {
                    using (accepted)
                        await ServeConnectionAsync(accepted, certificate, lifetime.Token).ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        finally
        {
            try
            {
                await lifetime.CancelAsync().ConfigureAwait(false);
                await Task.WhenAll(pending).ConfigureAwait(false);
            }
            finally { OperationHeadLinux.RemoveOwnedSocket(directory, SocketName, socket); }
        }
    }

    private async Task ServeConnectionAsync(Socket accepted, X509Certificate2 certificate, CancellationToken ct)
    {
        using (var network = new NetworkStream(accepted, ownsSocket: false))
        using (var initial = Deadline(ct))
        {
            try
            {
                if (HeadReadV1Endpoint.IsAuthorizedRequester(accepted, 0))
                {
                    await ServeAdminAsync(network, initial.Token).ConfigureAwait(false);
                    return;
                }
                using var writer = new SslStream(network, leaveInnerStreamOpen: true);
                await writer.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
                {
                    ServerCertificate = certificate,
                    ClientCertificateRequired = true,
                    RemoteCertificateValidationCallback = (_, peer, _, _) =>
                        peer?.GetCertHashString(HashAlgorithmName.SHA256) == enrollment.WriterLeafSha256,
                    AllowTlsResume = false,
                }, initial.Token).ConfigureAwait(false);
                var request = await BoundedJsonFrame.ReadAsync(writer, CommercialAuthorityJson.Default.CommercialAuthorityRequest,
                    CommercialAuthorityRequest.WorkstationFrameLimit, initial.Token).ConfigureAwait(false);
                if (request.Version != CommercialAuthorityRequest.CurrentVersion || request.Domain != enrollment.Domain ||
                    request.Manifest != enrollment.WriterManifest || request.Nonce == Guid.Empty)
                    return;
                if (request.Operation == CommercialAuthorityOperation.Open)
                    await ServeWriterLeaseAsync(writer, request, ct).ConfigureAwait(false);
                else
                    await ServeWriterRequestAsync(writer, request, initial.Token).ConfigureAwait(false);
            }
            catch (Exception error) when (OwnedPrivatePolicy.IsRecoverableAuthorityFailure(error))
            {
                // A malformed, interrupted or unauthenticated exchange cannot acknowledge a write.
            }
        }
    }

    private async Task ServeAdminAsync(Stream connection, CancellationToken ct)
    {
        // The operating system's independent privileged launcher or approval action owns this peer.
        // The router and agent cannot acquire this role through the writer credentials.
        var request = await BoundedJsonFrame.ReadAsync(connection, Json.WorkstationPolicyAdminRequest, FrameLimit, ct)
            .ConfigureAwait(false);
        if (request.Nonce == Guid.Empty) return;
        WorkstationPolicyAdminReply reply = new(request.Operation, request.Nonce, Accepted: false);
        switch (request.Operation)
        {
            case WorkstationPolicyAdminOperation.Enroll when request.Caller is { } caller && caller.Owner == enrollment.Owner &&
                request.Intent is null && request.Lookup is null:
                reply = reply with { Accepted = await state.BindCallerAsync(caller, ct).ConfigureAwait(false) };
                break;
            case WorkstationPolicyAdminOperation.ReadLowerings when request.Caller is null && request.Intent is null:
                var pending = state.ReadLowerings();
                if (request.Lookup is { } lookup) pending = pending.Where(item => lookup.Matches(item.Intent));
                reply = reply with { Accepted = true, Lowerings = [.. pending.Take(64)] };
                break;
            case WorkstationPolicyAdminOperation.ApproveLowering when request.Intent is { } intent && IsEnrolled(intent) &&
                request.Caller is null && request.Lookup is null:
                reply = reply with { Accepted = await state.ApproveLoweringAsync(intent, ct).ConfigureAwait(false) };
                break;
        }
        await BoundedJsonFrame.WriteAsync(connection, reply, Json.WorkstationPolicyAdminReply, FrameLimit, ct).ConfigureAwait(false);
    }

    private async Task ServeWriterLeaseAsync(SslStream connection, CommercialAuthorityRequest request, CancellationToken ct)
    {
        if (request.Writer != Guid.Empty || request.Access != Guid.Empty || request.ManagedWriter is not null ||
            request.WorkstationLeaseMs != enrollment.LeaseMs) return;
        var lease = OpenLease();
        try
        {
            using (var replyDeadline = Deadline(ct))
                await WriteWriterReplyAsync(connection, Reply(request) with
                {
                    Accepted = lease is not null, Writer = lease?.Writer ?? Guid.Empty, Access = lease?.Access ?? Guid.Empty,
                    Enrollment = enrollment.WriterManifest, Credentials = [],
                }, replyDeadline.Token).ConfigureAwait(false);
            if (lease is null) return;
            var replay = new WorkstationApprovalReplay(_retryClock, TimeSpan.FromMilliseconds(enrollment.LeaseMs));
            Func<PolicyGroupKey, CommercialSensitivityIntent?> selected = replay.Selected;
            long sequence = 0;
            while (!ct.IsCancellationRequested)
            {
                using var heartbeat = Deadline(ct);
                var approval = replay.Next(state.ReadApprovedForDelivery(selected));
                var command = approval is null ? null : new CommercialSensitivityCommand(enrollment.Domain, lease.Writer,
                    enrollment.WriterManifest, approval.PolicyStore, approval.Grant, approval.Owner, approval.Group,
                    approval.Operation, approval.ExpectedRevision, approval.Sensitive);
                var update = new CommercialAuthorityUpdate(CommercialAuthorityRequest.CurrentVersion, enrollment.Domain,
                    lease.Writer, ++sequence, Current: true, [], Sensitivity: command);
                await BoundedJsonFrame.WriteAsync(connection, update, CommercialAuthorityJson.Default.CommercialAuthorityUpdate,
                    FrameLimit, heartbeat.Token).ConfigureAwait(false);
                var ack = await BoundedJsonFrame.ReadAsync(connection, CommercialAuthorityJson.Default.CommercialAuthorityUpdateAck,
                    FrameLimit, heartbeat.Token).ConfigureAwait(false);
                if (ack != new CommercialAuthorityUpdateAck(update.Version, update.Domain, update.Writer, update.Sequence)) return;
                await Task.Delay(TimeSpan.FromMilliseconds(enrollment.LeaseMs / 4), ct).ConfigureAwait(false);
            }
        }
        finally { if (lease is not null) CloseLease(lease); }
    }

    private async Task ServeWriterRequestAsync(SslStream connection, CommercialAuthorityRequest request, CancellationToken ct)
    {
        if (!EnterLease(request)) return;
        try
        {
            var reply = Reply(request);
            var result = request.Operation switch
            {
                CommercialAuthorityOperation.ReadPolicy => reply with { Accepted = true, Policy = await state.ReadAsync(ct).ConfigureAwait(false) },
                CommercialAuthorityOperation.AdvancePolicy when request.ProposedPolicy is { } next =>
                    reply with { Accepted = await state.CompareAndCommitAsync(request.PreviousPolicy, next, ct).ConfigureAwait(false) },
                CommercialAuthorityOperation.ReadGroup when request.Owner is { } owner && request.Group is { } group =>
                    reply with { Accepted = true, Policy = await state.ReadAsync(request.PolicyStore, owner, group, ct).ConfigureAwait(false) },
                CommercialAuthorityOperation.AdvanceGroup when request.Owner is { } owner && request.Group is { } group &&
                    request.ProposedPolicy is { } next && request.GroupEvidence is { } groupEvidence =>
                    reply with { Accepted = await state.CompareAndCommitEvidenceAsync(request.PolicyStore, owner, group,
                        request.PreviousPolicy, next, groupEvidence, ct).ConfigureAwait(false) },
                CommercialAuthorityOperation.VerifyWorkstationCaller when OperationHeadProtocol.IsCanonicalDigest(request.CallerProofSha256) =>
                    reply with { Accepted = true, WorkstationCaller = state.FindCaller(request.CallerProofSha256!),
                        WorkstationPrivateEngine = enrollment.PrivateEngine },
                CommercialAuthorityOperation.ConfirmWorkstationCaller when request.Owner is { } owner && request.Group is { } group &&
                    request.RootEvidence is { } evidence =>
                    reply with { Accepted = await state.ConfirmCallerAsync(request.Conversation, request.PolicyStore, owner, group,
                        enrollment.PrivateEngine, evidence, ct)
                        .ConfigureAwait(false) },
                CommercialAuthorityOperation.RequestSensitivityLowering when request.SensitivityIntent is { } intent && IsEnrolled(intent) =>
                    reply with { Accepted = request.UserLoweringAuthorization is { } authorization
                        ? await ApproveUserCommandAsync(intent, authorization, ct).ConfigureAwait(false)
                        : await state.RecordLoweringAsync(intent, ct).ConfigureAwait(false) },
                CommercialAuthorityOperation.AcknowledgeSensitivity when request.Sensitivity is { } applied =>
                    reply with { Accepted = RefuseAcknowledgmentForTests?.Invoke(applied) != true &&
                        await AcknowledgeAsync(request, applied, ct).ConfigureAwait(false) },
                _ => reply,
            };
            if (result.Accepted && request.Operation == CommercialAuthorityOperation.AcknowledgeSensitivity &&
                request.Sensitivity is { } committed && DropAcknowledgmentReplyForTests?.Invoke(committed) == true) return;
            await WriteWriterReplyAsync(connection, result, ct).ConfigureAwait(false);
        }
        finally
        {
            lock (_leaseGate) _inFlight--;
        }
    }

    private async ValueTask<bool> ApproveUserCommandAsync(CommercialSensitivityIntent intent, string authorization, CancellationToken ct)
    {
        if (!ProtectedCallerVerifier.IsAuthorization(authorization)) return false;
        var digest = ProtectedCallerVerifier.ProofDigest(authorization);
        if (state.FindCaller(digest) is not { } caller || caller.Proofs.Lowering != digest ||
            caller.Group != intent.Group || caller.Owner != intent.Owner) return false;
        return await state.RecordLoweringAsync(intent, ct).ConfigureAwait(false) &&
            await state.ApproveLoweringAsync(intent, ct).ConfigureAwait(false);
    }

    private async ValueTask<bool> AcknowledgeAsync(CommercialAuthorityRequest request, CommercialSensitivityApplied applied, CancellationToken ct)
    {
        var command = applied.Command;
        var intent = new CommercialSensitivityIntent(command.PolicyStore, command.Grant, command.Owner, command.Group,
            command.Operation, command.ExpectedRevision, command.Sensitive);
        return command.Domain == enrollment.Domain && command.Manifest == enrollment.WriterManifest && command.Writer == request.Writer &&
            IsEnrolled(intent) && command.ExpectedRevision < long.MaxValue && applied.Revision == command.ExpectedRevision + 1 &&
            applied.PossibleExposures == 0 && await state.AcknowledgeLoweringAsync(intent, ct).ConfigureAwait(false);
    }

    private bool IsEnrolled(CommercialSensitivityIntent intent) =>
        intent.Owner == enrollment.Owner && intent.Grant == enrollment.HumanLoweringGrant && !intent.Sensitive;

    private Lease? OpenLease()
    {
        lock (_leaseGate)
        {
            if (_active is not null || _inFlight != 0 || _closedAt is { } closed &&
                TimeProvider.System.GetElapsedTime(closed).TotalMilliseconds < enrollment.LeaseMs)
                return null;
            return _active = new(Guid.NewGuid(), Guid.NewGuid());
        }
    }

    private bool EnterLease(CommercialAuthorityRequest request)
    {
        lock (_leaseGate)
        {
            if (_active is not { } active || active.Writer != request.Writer || active.Access != request.Access) return false;
            _inFlight++;
            return true;
        }
    }

    private void CloseLease(Lease lease)
    {
        lock (_leaseGate)
        {
            if (_active != lease) return;
            _active = null;
            _closedAt = TimeProvider.System.GetTimestamp();
        }
    }

    private CancellationTokenSource Deadline(CancellationToken ct)
    {
        var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromMilliseconds(enrollment.LeaseMs));
        return deadline;
    }

    private static CommercialAuthorityReply Reply(CommercialAuthorityRequest request) =>
        new(request.Version, request.Operation, request.Domain, request.Manifest, request.Nonce, request.Writer, Accepted: false);

    private static ValueTask WriteWriterReplyAsync(Stream stream, CommercialAuthorityReply reply, CancellationToken ct) =>
        BoundedJsonFrame.WriteAsync(stream, reply, CommercialAuthorityJson.Default.CommercialAuthorityReply, FrameLimit, ct);

    private sealed class AuthorityEndPoint(string path) : EndPoint
    {
        private readonly UnixDomainSocketEndPoint _inner = new(path);

        public override AddressFamily AddressFamily => AddressFamily.Unix;
        public override SocketAddress Serialize() => _inner.Serialize();
        public override EndPoint Create(SocketAddress socketAddress) => _inner.Create(socketAddress);
    }

    private sealed record Lease(Guid Writer, Guid Access);
    private static OwnedPolicyAuthorityUnavailableException Unavailable() => new();
}
