using System.Globalization;
using System.Net.Sockets;
using System.Security.Cryptography.X509Certificates;
using Microsoft.Win32.SafeHandles;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Arboreal.InferenceRouter.Lifecycle;
using Arboreal.InferenceRouter.Server.Commissioning;

namespace Arboreal.InferenceRouter.Server;

internal sealed record CommissionedServerBootstrap(CatalogAuthorityBootstrap Catalog, EnrolledCatalogClaim Claim,
    string CheckpointLock, SuccessorAuthorityPeer OperationObserver, SuccessorAuthorityPeer OperationHead,
    SuccessorAuthorityPeer BrokerHead, SuccessorAuthorityPeer HeldPartition, Guid IssuerEpoch, int DrainTimeoutMs,
    string TerminalSocket, uint HandlerUid, int TerminalTimeoutMs,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] ManagerServingSettings? Manager = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] FirstResidentSettings? FirstResident = null)
{
    internal bool IsValid() => Catalog is { Scope: { } scope, Observer: { } catalogObserver, Head: { } catalogHead } &&
        scope.IsValid() && Claim is not null && catalogObserver.IsValid() && catalogHead.IsValid() &&
        OperationObserver is not null && OperationHead is not null && BrokerHead == OperationHead &&
        OperationObserver.IsValid() && OperationHead.IsValid() && HeldPartition is not null && HeldPartition.IsValid() &&
        OperationObserver.SocketPath != OperationHead.SocketPath &&
        OperationObserver.LeafSha256 != OperationHead.LeafSha256 &&
        HeldPartition.SocketPath != OperationObserver.SocketPath && HeldPartition.SocketPath != OperationHead.SocketPath &&
        HeldPartition.LeafSha256 != OperationObserver.LeafSha256 && HeldPartition.LeafSha256 != OperationHead.LeafSha256 &&
        IssuerEpoch != Guid.Empty && IsExactPath(CheckpointLock) && IsExactPath(TerminalSocket) &&
        TerminalSocket != OperationObserver.SocketPath && TerminalSocket != OperationHead.SocketPath &&
        TerminalSocket != HeldPartition.SocketPath && DrainTimeoutMs > 0 && TerminalTimeoutMs > 0 &&
        (Manager is null || Manager.IsValid() && Manager.Authority.Covers(scope.Reservation)) &&
        (FirstResident is null || FirstResident.IsValid(this));

    private static bool IsExactPath(string path) => Path.IsPathFullyQualified(path) &&
        !path.Contains('\0', StringComparison.Ordinal) && Path.GetFullPath(path) == path;
}

internal sealed record FirstResidentSettings(int Version, EnrolledPlanKey Selected, SuccessorAuthorityPeer DaemonReceipts)
{
    internal bool IsValid(CommissionedServerBootstrap bootstrap) => Version == 1 &&
        HeadReadScope.IsName(Selected.Engine) && HeadReadScope.IsName(Selected.Model) && HeadReadScope.IsName(Selected.Profile) &&
        DaemonReceipts is not null && DaemonReceipts.IsValid() &&
        new[] { bootstrap.OperationObserver, bootstrap.OperationHead, bootstrap.HeldPartition }.All(peer =>
            peer.SocketPath != DaemonReceipts.SocketPath && peer.LeafSha256 != DaemonReceipts.LeafSha256) &&
        new[] { bootstrap.Catalog.Observer, bootstrap.Catalog.Head }.All(peer =>
            peer.SocketPath != DaemonReceipts.SocketPath && peer.LeafSha256 != DaemonReceipts.LeafSha256) &&
        bootstrap.TerminalSocket != DaemonReceipts.SocketPath;
}

[JsonSourceGenerationOptions(UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
    AllowDuplicateProperties = false, RespectNullableAnnotations = true, RespectRequiredConstructorParameters = true)]
[JsonSerializable(typeof(CommissionedServerBootstrap))]
internal sealed partial class CommissionedServerBootstrapJson : JsonSerializerContext;

internal sealed record CommissionedServerAuthority(CheckedEnrolledConfiguration Configured, EnrolledSuccessorScope Scope,
    CheckedEnrolledTarget InitialTarget, ServingBrokerBinding Binding, ServingBrokerLedger Ledger,
    string CheckpointLock, HeldServingGeneration InitialGeneration, Guid IssuerEpoch, Guid ApplicationWriter);

internal static class CommissionedServer
{
    internal static async Task<int> RunAsync(string[] args, string authorityDirectory, CancellationToken ct)
    {
        var (bootstrap, toml, managerCertificate, adoptionCertificate, delegationCertificate) = ReadBootstrap(authorityDirectory);
        using var certificate = managerCertificate;
        using var adoptionIdentity = adoptionCertificate;
        using var delegationIdentity = delegationCertificate;
        var proofSigner = adoptionIdentity is not null && bootstrap.Manager?.AdoptionSignerSha256 is { } signerKey
            ? ManagerProofAuthentication.Open(adoptionIdentity, bootstrap.IssuerEpoch, signerKey) : null;
        if (bootstrap.Manager?.Delegation is { } delegation &&
            (delegationIdentity is null || !ManagerWriterGate.Matches(delegation, delegationIdentity))) throw Unavailable();
        if (bootstrap.Manager is not null && args.Length != 0) throw Unavailable();
        using var listener = OpenTerminalListener(bootstrap);
        var intake = new CatalogAuthorityIntake(bootstrap.Catalog, TimeProvider.System);
        if (await intake.ReadStartupAsync(toml, bootstrap.Claim, ct).ConfigureAwait(false) is not { } startup)
            throw Unavailable();

        // Reuse the enrolled reservation's original holder fence until all serving work retires.
        // The successor controller still uses its separate checkpoint and issue fences.
        using var writer = HostReservation.OpenEnrolled(startup.Authority.Scope.Reservation);
        async Task<bool> Current(CancellationToken token) => await intake.IsCurrentAsync(startup.Authority, token).ConfigureAwait(false);
        if (bootstrap.FirstResident is { } first && !await PrepareFirstResidentAsync(bootstrap, first, startup, writer, Current, ct)
            .ConfigureAwait(false)) throw Unavailable();

        await using var native = new CommissionedNativeProgram(bootstrap, listener, ct);
        if (bootstrap.Manager is { } managed)
        {
            if (certificate is null) throw Unavailable();
            CommissionedServerAuthority? authority;
            try { authority = await ReadAuthorityAsync(bootstrap, startup, intake, native.StopToken).ConfigureAwait(false); }
            catch (Exception error) when (error is InvalidOperationException || OperationHeadTransport.IsUnavailable(error))
            {
                native.StopToken.ThrowIfCancellationRequested();
                authority = null;
            }
            if (authority is null)
            {
                var scope = startup.Authority.Scope.Reservation;
                var anchor = OperationHeadServingBrokerAnchor.ForReader(scope,
                    new UnixDomainSocketEndPoint(bootstrap.BrokerHead.SocketPath), bootstrap.BrokerHead.LeafSha256);
                var ledger = new ServingBrokerLedger(scope, bootstrap.IssuerEpoch, ServingBrokerFileStore.OpenReader(scope, anchor));
                if (!await Current(native.StopToken).ConfigureAwait(false) ||
                    !ledger.MatchesManagerSigner(managed.Authority, proofSigner?.KeySha256, managed.Delegation))
                    throw Unavailable();
                await using var recoveryApp = ManagerTransportServer.Build(managed, certificate,
                    new RecoveringManager(managed.Authority, ledger, managed.Tuning), proofSigner, writerGate: delegationIdentity is null ? null :
                        new(managed, delegationIdentity, ledger, mayInstall: false));
                return await RunHostAsync(recoveryApp, native.StopToken).ConfigureAwait(false);
            }
            if (!authority.Ledger.BindManager(managed.Authority, proofSigner?.KeySha256, managed.Delegation)) throw Unavailable();
            var writerGate = delegationIdentity is null ? null : new ManagerWriterGate(managed, delegationIdentity, authority.Ledger);
            var leaf = await native.ConnectManagerAsync(authority, managed, proofSigner, writerGate, Current, native.StopToken).ConfigureAwait(false);
            await using (leaf.ConfigureAwait(false))
            {
                await using var leafApp = ManagerTransportServer.Build(managed, certificate, leaf, proofSigner, writerGate: writerGate);
                return await RunHostAsync(leafApp, native.StopToken).ConfigureAwait(false);
            }
        }
        var combinedAuthority = await ReadAuthorityAsync(bootstrap, startup, intake, native.StopToken).ConfigureAwait(false);
        var combined = await native.ConnectAsync(args, combinedAuthority, Current, native.StopToken).ConfigureAwait(false);
        await using (combined.ConfigureAwait(false))
            return await RunHostAsync(combined, native.StopToken).ConfigureAwait(false);
    }

    private static async Task<bool> PrepareFirstResidentAsync(CommissionedServerBootstrap bootstrap, FirstResidentSettings first,
        CheckedEnrolledStartup startup, HostReservation writer, Func<CancellationToken, Task<bool>> catalogCurrent, CancellationToken ct)
    {
        var scope = new EnrolledSuccessorScope(startup.Authority.Scope.Reservation, startup.Authority.Catalog);
        var endpoint = new UnixDomainSocketEndPoint(bootstrap.OperationHead.SocketPath);
        var head = new OperationHeadClient(endpoint, bootstrap.OperationHead.LeafSha256, scope.Reservation);
        var anchor = OperationHeadServingBrokerAnchor.ForWriter(scope.Reservation, endpoint, bootstrap.OperationHead.LeafSha256);
        var store = ServingBrokerFileStore.OpenWriter(scope.Reservation, anchor);
        if (store.Read() is not null)
        {
            // A restarted process uses the ordinary installed-resident path. The first
            // selection directive cannot replace the existing initial operation or broker.
            var baseline = new SupervisedLaunchJournal(scope.Reservation, head).ReadInitialTerminalPrefix();
            return baseline?.Frame.CatalogInitial?.Genesis.Approval.Selected == first.Selected;
        }

        async ValueTask<CatalogInitialHostEvidence?> ReadHeld(CancellationToken token) =>
            await SuccessorPhysicalWitnessClient.ReadInitialHeldAsync(scope, bootstrap.HeldPartition, token).ConfigureAwait(false);

        async ValueTask<CatalogInitialEffects?> ReadEffects(HostMutation operation, CancellationToken token) =>
            await SuccessorPhysicalWitnessClient.ReadInitialEffectsAsync(scope, first.DaemonReceipts, operation, token).ConfigureAwait(false);

        async ValueTask Submit(SupervisedLaunchCommand command, string path, ReadOnlyMemory<byte> bytes, CancellationToken token)
        {
            if (!await catalogCurrent(token).ConfigureAwait(false)) throw Unavailable();
            await DockerLifecycleProvider.SubmitCatalogInitialAsync(command, path, bytes, token).ConfigureAwait(false);
        }

        using var checkpoint = HostEffectCheckpoint.Open(bootstrap.CheckpointLock);
        var launch = new CatalogInitialLaunch(writer, checkpoint, bootstrap.CheckpointLock, head, startup, ReadHeld,
            ReadEffects, Submit, catalogCurrent);
        if (await launch.RunAsync(first.Selected, ct).ConfigureAwait(false) is not
            { Frame.CatalogInitial: { Genesis: { } genesis, AppliedInstance: { } instance } } initial) return false;

        var installed = HostEffectCheckpoint.ReadInstalledCommitment(bootstrap.CheckpointLock);
        using var readiness = ReadinessDeadline.Start(TimeProvider.System, TimeSpan.FromMilliseconds(genesis.Intent.Plan.ReadinessTimeoutMs), ct);
        if (await CatalogInitialLaunch.WaitForServingAsync(readiness, genesis, instance, ReadHeld, StillApplied)
            .ConfigureAwait(false) is not { Serving: { } generation }) return false;

        var binding = new ServingBrokerBinding(scope.Reservation, scope.Commission.Head, installed,
            generation.Exclusion.Binding.Route, generation.Exclusion.Binding.PolicyDigest, generation.Profile.Slots);
        if (installed.State.AppliedLaunch is not { } resident || resident.InstanceId != instance ||
            resident.Operation != genesis.Operation || !binding.IsValid() ||
            generation.Exclusion.Binding != ServingBrokerIssuer.ServingIdentity(binding) ||
            startup.Configured.Catalog.Targets.Single(target => target.Key == first.Selected) is not { } selected ||
            !generation.Matches(scope, selected, ServingBrokerIssuer.ServingIdentity(binding))) return false;

        using var pins = CommissionedServingPins.TryOpen(generation.Exclusion);
        ct.ThrowIfCancellationRequested();
        return pins is not null && readiness.OutcomeForSettlement == ReadinessStepOutcome.Completed &&
            store.InstallFirst(binding, bootstrap.IssuerEpoch, anchor, genesis, initial.Head);

        async Task<bool> StillApplied(CancellationToken token) =>
            await catalogCurrent(token).ConfigureAwait(false) && head.Read(scope.Reservation) == initial.Head &&
            HostEffectCheckpoint.ReadInstalledCommitment(bootstrap.CheckpointLock) == installed;
    }

    private static async Task<int> RunHostAsync(WebApplication app, CancellationToken token)
    {
        await app.StartAsync(token).ConfigureAwait(false);
        await app.WaitForShutdownAsync(token).ConfigureAwait(false);
        return 0;
    }

    private static Socket OpenTerminalListener(CommissionedServerBootstrap bootstrap)
    {
        if (bootstrap.HandlerUid == OperationHeadLinux.EffectiveUid() ||
            Environment.GetEnvironmentVariable("LISTEN_FDS") != "1" ||
            Environment.GetEnvironmentVariable("LISTEN_PID") != Environment.ProcessId.ToString(CultureInfo.InvariantCulture))
            throw Unavailable();
#pragma warning disable IDISP001, CA2000 // Socket takes ownership on success. The catch disposes a failed transfer.
        var handle = new SafeSocketHandle(3, ownsHandle: true);
#pragma warning restore IDISP001, CA2000
        Socket listener;
        try { listener = new Socket(handle); }
        catch
        {
            handle.Dispose();
            throw;
        }
        if (listener is { AddressFamily: AddressFamily.Unix, SocketType: SocketType.Stream, IsBound: true,
                LocalEndPoint: UnixDomainSocketEndPoint endpoint } &&
            endpoint.ToString() == bootstrap.TerminalSocket &&
            listener.GetSocketOption(SocketOptionLevel.Socket, SocketOptionName.AcceptConnection) is 1)
            return listener;
        listener.Dispose();
        throw Unavailable();
    }

    private static (CommissionedServerBootstrap Bootstrap, string Toml, X509Certificate2? ManagerCertificate,
        X509Certificate2? AdoptionCertificate, X509Certificate2? DelegationCertificate) ReadBootstrap(string directoryPath) =>
        ProtectedServingFiles.Read(directoryPath, read =>
        {
            var bootstrap = JsonSerializer.Deserialize(read("bootstrap.json"),
                CommissionedServerBootstrapJson.Default.CommissionedServerBootstrap);
            if (bootstrap is null || !bootstrap.IsValid()) throw Unavailable();
            var toml = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true)
                .GetString(read("router.toml"));
            var certificate = bootstrap.Manager is not null ? X509Certificate2.CreateFromPem(
                Encoding.UTF8.GetString(read("manager-certificate.pem")), Encoding.UTF8.GetString(read("manager-key.pem"))) : null;
            X509Certificate2? adoption = null;
            try
            {
                adoption = bootstrap.Manager?.AdoptionSignerSha256 is not null ? X509Certificate2.CreateFromPem(
                    Encoding.UTF8.GetString(read("adoption-certificate.pem")), Encoding.UTF8.GetString(read("adoption-key.pem"))) : null;
                var delegation = bootstrap.Manager?.Delegation is not null ? X509Certificate2.CreateFromPem(
                    Encoding.UTF8.GetString(read("writer-delegation-certificate.pem"))) : null;
                return (bootstrap, toml, certificate, adoption, delegation);
            }
            catch
            {
                certificate?.Dispose();
                adoption?.Dispose();
                throw;
            }

        });

    private static async ValueTask<CommissionedServerAuthority> ReadAuthorityAsync(CommissionedServerBootstrap bootstrap,
        CheckedEnrolledStartup startup, CatalogAuthorityIntake intake, CancellationToken ct)
    {
        var configured = startup.Configured;
        var trusted = startup.Authority;
        var scope = new EnrolledSuccessorScope(trusted.Scope.Reservation, trusted.Catalog);
        var checkpoint = HostEffectCheckpoint.ReadInstalledCommitment(bootstrap.CheckpointLock);
        if (checkpoint.State is not { Phase: HostCheckpointPhase.Resident, Epoch: 1, AppliedLaunch: { } launch } ||
            configured.Catalog.Resolve(launch.Plan.Engine, launch.Plan.Model, launch.Plan.Tier) is not { } target ||
            target.Plan != launch.Plan || !scope.Approves(target))
            throw Unavailable();

        var operationHead = new OperationHeadClient(new UnixDomainSocketEndPoint(bootstrap.OperationHead.SocketPath),
            bootstrap.OperationHead.LeafSha256, scope.Reservation, OperationHeadProtocol.SuccessorVersion);
        var journal = new EnrolledSuccessorFileJournal(scope.Reservation, scope.Commission.Head, operationHead);
        using (var fence = journal.TryEnter(scope.Reservation))
            if (fence?.ReadHead() is not { Revision: 0 } initial || initial.InitialResident != launch)
                throw Unavailable();

        var brokerHead = OperationHeadServingBrokerAnchor.ForWriter(scope.Reservation,
            new UnixDomainSocketEndPoint(bootstrap.OperationHead.SocketPath), bootstrap.OperationHead.LeafSha256);
        var store = ServingBrokerFileStore.OpenWriter(scope.Reservation, brokerHead);
        if (store.Read()?.Record is not { Close: null, Binding: { } binding } broker ||
            broker.IssuerEpoch != bootstrap.IssuerEpoch || binding.Scope != scope.Reservation || binding.CatalogHead != scope.Commission.Head ||
            binding.Applied != checkpoint || binding.AppliedJournalDigest is not null || !binding.IsValid() ||
            !target.Target.Matches(binding.Route))
            throw Unavailable();

        var ledger = new ServingBrokerLedger(scope.Reservation, bootstrap.IssuerEpoch, store,
            configured.Configuration.ManagedOperationTimeoutMs);
        if (await SuccessorPhysicalWitnessClient.ReadHeldServingAsync(scope, bootstrap.HeldPartition, target, binding, broker.Open, ct)
                .ConfigureAwait(false) is not { } generation ||
            !await intake.IsCurrentAsync(trusted, ct).ConfigureAwait(false) ||
            HostEffectCheckpoint.ReadInstalledCommitment(bootstrap.CheckpointLock) != checkpoint ||
            ledger.BeginInitialProof(binding, broker.Open) is not { } applicationWriter)
            throw Unavailable();
        ct.ThrowIfCancellationRequested();

        return new CommissionedServerAuthority(configured, scope, target, binding, ledger,
            bootstrap.CheckpointLock, generation, bootstrap.IssuerEpoch, applicationWriter);
    }

    private static InvalidOperationException Unavailable() =>
        new("The commissioned server could not bind its approved initial resident and serving authority.");
}
