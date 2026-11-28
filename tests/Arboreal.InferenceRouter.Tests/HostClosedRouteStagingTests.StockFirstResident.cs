using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Arboreal.InferenceRouter.Lifecycle;
using Arboreal.InferenceRouter.Server;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Head = Arboreal.InferenceRouter.OperationHead;
using Observer = Arboreal.InferenceRouter.SuccessorObserver;

namespace Arboreal.InferenceRouter.Tests;

public sealed partial class HostClosedRouteStagingTests
{
    [StockProcessTheory(Timeout = 160_000)]
    [InlineData(false, false, false, 2)]
    [InlineData(true, true, false, 3)]
    [InlineData(false, false, false, 5)]
    [InlineData(true, false, true, 6)]
    public async Task StockProcessColdStartsCatalogFirstResident(bool standalone, bool hip, bool mixed, int cutRevision)
    {
        Assert.Equal(0U, HeadReadV1Tests.EffectiveUid());
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(125));
        var ct = guard.Token;
        var artifacts = StockProcessBinaries();
        var binary = Path.Combine(artifacts, standalone ? "Arboreal.InferenceRouter.Server" : "air");
        var realHeld = cutRevision == 5;
        await SetStockOwnerAsync(_directory.FullName, 0, ct);
        StockSetMode(_directory.FullName, ScratchMode | UnixFileMode.SetGroup);

        var writerSocket = StockPath("first-ingress.sock");
        var terminalSocket = StockPath("first-terminal.sock");
        var resumedTerminal = cutRevision == 2 ? StockPath("first-competing-terminal.sock") : terminalSocket;
        var receiptsSocket = StockPath("first-receipts.sock");
        var daemonSocket = StockPath("first-docker.sock");
        var daemonReaderSocket = StockPath("first-docker-get.sock");
        var inputDirectory = await PrepareRoleAsync("first-local", 0, null, ct);
        await WritePrivateAsync(inputDirectory, "first-local.json", JsonSerializer.SerializeToUtf8Bytes(
            new Observer.CatalogFirstLocalSettings(1, ReservationPath, new("first-partition", 1), FirstCatalogCheckpoint),
            Observer.ObserverBootstrapJson.Default.CatalogFirstLocalSettings), 0, ct);
        var observerBinary = Path.Combine(artifacts, "air-successor-observer");
        HostReservationScope provisioned;
        await using (var prepare = StockChild.StartRole(0, observerBinary, "prepare-catalog-first", inputDirectory))
        {
            provisioned = Assert.IsType<HostReservationScope>(JsonSerializer.Deserialize(await prepare.ReadReadyAsync(ct),
                HostReservationJsonContext.Default.HostReservationScope));
            Assert.Equal(0, await prepare.WaitForExitAsync(ct));
        }
        var fixture = BuildCatalogInitialFixture(writerSocket, hip, mixed, provisioned, nativeDevice: realHeld);
        await WritePrivateAsync(inputDirectory, "first-projection.json", JsonSerializer.SerializeToUtf8Bytes(fixture.ProjectionInput,
            Observer.ObserverBootstrapJson.Default.CatalogFirstProjectionInput), 0, ct);
        await WritePrivateAsync(inputDirectory, "router.toml", Encoding.UTF8.GetBytes(fixture.Toml), 0, ct);
        await using (var project = StockChild.StartRole(0, observerBinary, "project-catalog-first", inputDirectory))
        {
            var projected = Assert.IsType<Observer.CatalogFirstProjection>(JsonSerializer.Deserialize(await project.ReadReadyAsync(ct),
                Observer.ObserverBootstrapJson.Default.CatalogFirstProjection));
            Assert.True(fixture.Startup.Authority.Matches(projected.Snapshot));
            Assert.Equal(fixture.Target.Key, projected.ProposedFirst.Plan.Key);
            Assert.Equal(fixture.Target.Intent, projected.ProposedFirst.Launch.Intent);
            Assert.Equal(0, await project.WaitForExitAsync(ct));
        }
        var catalog = fixture.Startup.Authority;
        var scope = new EnrolledSuccessorScope(catalog.Scope.Reservation, catalog.Catalog);
        var reservation = scope.Reservation;
        var issuer = Guid.NewGuid();
        var receipts = await PrepareReceiptAsync("first-writes", ct);
        var release = StockPath("first-release");

        using var headKey = new StockPeerKey("first-operation-head");
        var headAuthority = await PrepareRoleAsync("first-head", HeadUid, headKey, ct, operationHead: true);
        var headRuntime = Directory.CreateDirectory(StockPath("first-head-run")).FullName;
        StockSetMode(headRuntime, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute | UnixFileMode.GroupExecute);
        await SetStockOwnerAsync(headRuntime, HeadUid, ct);
        var headSocket = Path.Combine(headRuntime, Head.Program.SocketName);
        var headPeer = new SuccessorAuthorityPeer(headSocket, headKey.Pin);
        var operation = new OperationHeadClient(new(headSocket), headKey.Pin, reservation);
        var successorHead = new OperationHeadClient(new(headSocket), headKey.Pin, reservation, OperationHeadProtocol.SuccessorVersion);
        var anchor = OperationHeadServingBrokerAnchor.ForReader(reservation, new(headSocket), headKey.Pin);
        var broker = ServingBrokerFileStore.OpenSnapshotReader(reservation, anchor);
        await WritePrivateAsync(headAuthority, Head.Program.BootstrapName, JsonSerializer.SerializeToUtf8Bytes(
            new Head.OperationHeadBootstrap(OperationHeadProtocol.SuccessorVersion, reservation, ProducerUid: 0,
                BrokerWriterUid: 0, BrokerReaderUid: RegistrarUid, SuccessorReaderUid: IngressUid,
                RegistrarReaderUid: RegistrarUid, FirstResident: true), Head.OperationHeadBootstrapJson.Default.OperationHeadBootstrap), HeadUid, ct);
        await WritePrivateAsync(headAuthority, Head.OperationHeadStore.StateName, JsonSerializer.SerializeToUtf8Bytes(
            new OperationHeadSnapshot(OperationHeadProtocol.Version, reservation, OperationHeadProtocol.Absent, null, null),
            OperationHeadJsonContext.Default.OperationHeadSnapshot), HeadUid, ct);
        await WritePrivateAsync(headAuthority, Head.OperationHeadStore.BrokerStateName, JsonSerializer.SerializeToUtf8Bytes(
            BrokerAnchorSnapshot.Pristine(reservation, fixture.Approval.Digest()), BrokerAnchorJsonContext.Default.BrokerAnchorSnapshot), HeadUid, ct);
        await WritePrivateAsync(headAuthority, Head.OperationHeadStore.LockName, [], HeadUid, ct);
        await using var head = StockChild.StartRole(HeadUid, Path.Combine(artifacts, "air-operation-head"), headAuthority, headRuntime);
        await WaitAsync(() => ReadPristine(), "independent pristine marker", ct, head);
        Assert.Equal(HostEffectCheckpointState.Genesis, HostEffectCheckpoint.ReadInstalledState(fixture.Checkpoint));
        Assert.False(File.Exists(new SupervisedLaunchJournal(reservation, operation).JournalPath));

        var cutReached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseCut = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var permit = false;
        await using var kernel = realHeld ? await StockFirstKernelScope.StartAsync(ct) : null;
        // Revision 2 is held before any daemon effect. Its only eventual backend uses
        // the contender's terminal, so the exact contender configuration can resume.
        await using var daemon = new StockFirstDaemon(fixture, resumedTerminal, release, receipts, broker,
            kernel?.Policy.Cgroup, realHeld ? GateImageReadAsync : null);
        await daemon.StartAsync(daemonSocket, daemonReaderSocket, ct);
        var heldSocket = StockPath("first-held.sock");
        await using var held = realHeld ? null : new StockSocketPeer(heldSocket, (accepted, cert, token) =>
            SuccessorPhysicalWitnessEndpoint.ServeHeldPartitionAsync(accepted, IngressUid, cert, scope, ReadHeldAsync, token,
                servingUid: 0, readInitial: ReadFirstHeldAsync));
        using var heldKey = new StockPeerKey("first-held-stock");
        var heldPeer = held?.SuccessorPeer ?? new(heldSocket, heldKey.Pin);

        using var catalogSourceKey = new StockPeerKey("first-catalog-source");
        using var catalogHeadKey = new StockPeerKey("first-catalog-head");
        var catalogSourceRoot = await PrepareRoleAsync("first-source-catalog", RegistrarUid, catalogSourceKey, ct);
        var catalogHeadRoot = await PrepareRoleAsync("first-head-catalog", ObserverUid, catalogHeadKey, ct);
        var catalogSource = new CatalogAuthorityPeer(StockPath("first-catalog-src.sock"), catalogSourceKey.Pin);
        var catalogHead = new CatalogAuthorityPeer(StockPath("first-catalog-head.sock"), catalogHeadKey.Pin);
        var catalogRecords = Path.Combine(catalogHeadRoot, "catalog.records");
        var catalogFloor = Path.Combine(catalogHeadRoot, "catalog.floor");
        var topologyFrame = new CatalogAuthorityFrame(CatalogAuthorityV2.ReadTopology, CatalogAuthorityV2.TopologyVersion,
            catalog.Scope, 0, null, catalog);
        WriteFrame(catalogRecords, topologyFrame, CatalogAuthorityJsonContext.Default.CatalogAuthorityFrame);
        var floor = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
            JsonSerializer.SerializeToUtf8Bytes(topologyFrame, CatalogAuthorityJsonContext.Default.CatalogAuthorityFrame)));
        WriteFrame(catalogFloor, new CatalogAuthorityFloor(CatalogAuthorityV2.ReadTopology, CatalogAuthorityV2.TopologyVersion,
            catalog.Scope, 0, floor), CatalogAuthorityJsonContext.Default.CatalogAuthorityFloor);
        await SetStockOwnerAsync(catalogRecords, ObserverUid, ct);
        await SetStockOwnerAsync(catalogFloor, ObserverUid, ct);
        await WritePrivateAsync(catalogSourceRoot, "commission.json", JsonSerializer.SerializeToUtf8Bytes(catalog,
            Observer.ObserverBootstrapJson.Default.CatalogAuthoritySnapshot), RegistrarUid, ct);
        await WritePrivateAsync(catalogSourceRoot, "bootstrap.json", JsonSerializer.SerializeToUtf8Bytes(
            new Observer.CatalogReaderBootstrap(catalog.Scope, 0, catalogSource.SocketPath),
            Observer.ObserverBootstrapJson.Default.CatalogReaderBootstrap), RegistrarUid, ct);
        await WritePrivateAsync(catalogHeadRoot, "bootstrap.json", JsonSerializer.SerializeToUtf8Bytes(
            new Observer.CatalogReaderBootstrap(catalog.Scope, 0, catalogHead.SocketPath, catalogRecords, catalogFloor,
                FirstResidentReaderUid: realHeld ? RegistrarUid : null),
            Observer.ObserverBootstrapJson.Default.CatalogReaderBootstrap), ObserverUid, ct);
        await using var catalogSourceProcess = StockChild.Activate(RegistrarUid, [catalogSource.SocketPath],
            observerBinary, "catalog-commission", catalogSourceRoot);
        await using var catalogHeadProcess = StockChild.Activate(ObserverUid, [catalogHead.SocketPath],
            observerBinary, "catalog-topology", catalogHeadRoot);
        var heldRoot = kernel is null ? null : await PrepareRoleAsync("first-held-role", RegistrarUid, heldKey, ct);
        await using var heldProcess = heldRoot is null || kernel is null ? null : await StartHeldObserverAsync(heldRoot, kernel.Policy);

        using var ingressKey = new StockPeerKey("first-ingress");
        using var observationKey = new StockPeerKey("first-observation");
        using var retirementKey = new StockPeerKey("first-retirement");
        using var managerKey = new StockPeerKey("first-manager");
        using var routerKey = new StockPeerKey("first-manager-router");
        var remoteWriter = cutRevision == 6
            ? HostReservation.ProvisionEnrolled(StockPath("first-remote-writer.reservation"), new("first-remote-writer", 1)) : null;
        var manager = remoteWriter is not null ? new ManagerServingSettings(new(Guid.NewGuid(), scope.Commission.Head.Partition,
            scope.Commission.Head.Generation, remoteWriter.Identity), "127.0.0.1", 29287, routerKey.Pin) : null;
        var observationSocket = StockPath("first-observe.sock");
        var retirementSocket = StockPath("first-retire.sock");
        var ingressRole = await PrepareRoleAsync("first-ingress-role", IngressUid, ingressKey, ct);
        var observationRole = await PrepareRoleAsync("first-observe-role", ObserverUid, observationKey, ct);
        var retirementRole = await PrepareRoleAsync("first-retire-role", RegistrarUid, retirementKey, ct);
        var auditRoot = await PrepareRoleAsync("first-audit", IngressUid, null, ct);
        await WritePrivateAsync(auditRoot, "daemon-ingress.audit", [], IngressUid, ct);
        await WritePrivateAsync(ingressRole, "bootstrap.json", JsonSerializer.SerializeToUtf8Bytes(
            new Observer.IngressBootstrap(scope, 0, writerSocket, daemonSocket, fixture.Checkpoint,
                headPeer, 9000, auditRoot, ObserverUid, receiptsSocket, heldPeer, FirstResident: true),
            Observer.ObserverBootstrapJson.Default.IngressBootstrap), IngressUid, ct);
        await WritePrivateAsync(observationRole, "bootstrap.json", JsonSerializer.SerializeToUtf8Bytes(
            new Observer.ObserverBootstrap(scope, 0, fixture.Checkpoint, daemonReaderSocket, fixture.Target.ApiVersion,
                new(receiptsSocket, ingressKey.Pin), new(retirementSocket, retirementKey.Pin)),
            Observer.ObserverBootstrapJson.Default.ObserverBootstrap), ObserverUid, ct);
        await WritePrivateAsync(retirementRole, "bootstrap.json", JsonSerializer.SerializeToUtf8Bytes(
            new Observer.RetirementBootstrap(scope, ObserverUid, headPeer), Observer.ObserverBootstrapJson.Default.RetirementBootstrap),
            RegistrarUid, ct);
        await using var ingress = StockChild.Activate(IngressUid, [writerSocket, receiptsSocket],
            observerBinary, "ingress", ingressRole);
        await using var retirement = StockChild.Activate(RegistrarUid, [retirementSocket], observerBinary, "retirement", retirementRole);
        await using var observation = StockChild.Activate(ObserverUid, [observationSocket], observerBinary, "observe", observationRole);
        await WaitAsync(() => File.Exists(writerSocket) && File.Exists(receiptsSocket) && File.Exists(observationSocket) &&
            File.Exists(retirementSocket) && File.Exists(catalogSource.SocketPath) && File.Exists(catalogHead.SocketPath) && File.Exists(heldSocket),
            "first-resident authority sockets", ct, ingress, observation, retirement, catalogSourceProcess, catalogHeadProcess);
        await ingress.RequireRunningAsync("first-resident ingress after activation");
        await observation.RequireRunningAsync("first-resident observer after activation");

        var startup = new CommissionedServerBootstrap(new(catalog.Scope, catalogSource, catalogHead),
            fixture.Claim, fixture.Checkpoint, new(observationSocket, observationKey.Pin), headPeer, headPeer,
            heldPeer, issuer, 15_000, terminalSocket, BackendUid, 10_000, manager,
            FirstResident: new(1, fixture.Target.Key, new(receiptsSocket, ingressKey.Pin)));
        var root = await PrepareRoleAsync("first-router", 0, null, ct);
        await WritePrivateAsync(root, "bootstrap.json", JsonSerializer.SerializeToUtf8Bytes(startup,
            CommissionedServerBootstrapJson.Default.CommissionedServerBootstrap), 0, ct);
        await WritePrivateAsync(root, "router.toml", Encoding.UTF8.GetBytes(fixture.Toml), 0, ct);
        if (manager is not null)
        {
            await WritePrivateAsync(root, "manager-certificate.pem", Encoding.UTF8.GetBytes(managerKey.Certificate.ExportCertificatePem()), 0, ct);
            await WritePrivateAsync(root, "manager-key.pem", Encoding.UTF8.GetBytes(managerKey.PrivateKey), 0, ct);
        }

        const string route = "http://127.0.0.1:29285";
        var resumedRoute = cutRevision == 2 ? "http://127.0.0.1:29286" : route;
        var resumedRoot = root;
        if (cutRevision == 2)
        {
            resumedRoot = await PrepareRoleAsync("first-competing-router", 0, null, ct);
            await WritePrivateAsync(resumedRoot, "bootstrap.json", JsonSerializer.SerializeToUtf8Bytes(
                startup with { TerminalSocket = resumedTerminal }, CommissionedServerBootstrapJson.Default.CommissionedServerBootstrap), 0, ct);
            await WritePrivateAsync(resumedRoot, "router.toml", Encoding.UTF8.GetBytes(fixture.Toml), 0, ct);
        }
        await using (var rejected = StartRouter()) Assert.Equal(1, await rejected.WaitForExitAsync(ct));
        File.Delete(terminalSocket);
        Assert.Equal(0, daemon.Attempts);
        Assert.True(ReadPristine());
        if (heldRoot is not null)
        {
            await WritePrivateAsync(heldRoot, "first-resident.json", JsonSerializer.SerializeToUtf8Bytes(fixture.Approval,
                CatalogInitialLaunchJsonContext.Default.CatalogInitialApproval), RegistrarUid, ct);
            daemon.SetImageUnavailable(true);
            await using (var transient = StartRouter()) Assert.Equal(1, await transient.WaitForExitAsync(ct));
            File.Delete(terminalSocket);
            daemon.SetImageUnavailable(false);
            await Assert.IsType<StockChild>(heldProcess).RequireRunningAsync("stock held authority after a daemon GET disconnect");
            Assert.True(daemon.DisconnectedImageReads > 0);
            Assert.Equal(0, daemon.Attempts);
            Assert.True(ReadPristine());
        }

        Volatile.Write(ref permit, true);
        SupervisedLaunchJournalHead cutHead;
        HostMutation original;
        await using (var cut = StartRouter())
        {
            if (heldProcess is null)
                await WaitAsync(() => cutReached.Task.IsCompleted, "first-resident crash cut", ct, cut, ingress);
            else
                await WaitAsync(() => cutReached.Task.IsCompleted, "first-resident crash cut with stock held authority", ct, cut, ingress, heldProcess);
            var snapshot = Assert.IsType<SupervisedLaunchSnapshot>(new SupervisedLaunchJournal(reservation, operation).Read());
            cutHead = snapshot.Head;
            original = Assert.IsType<CatalogInitialJournalState>(snapshot.Frame.CatalogInitial).Genesis.Operation;
            Assert.Equal(Math.Min(cutRevision, SupervisedLaunchJournal.LastRevision), cutHead.Revision);
            if (cutRevision == 6)
            {
                var closed = Assert.IsType<ServingBrokerSnapshot>(broker()).Record;
                Assert.False(closed.Open);
                Assert.Empty(closed.Uses);
                Assert.Equal(0, closed.Revision);
            }
            else Assert.Null(broker());
            Assert.Equal(cutRevision == 2 ? 0 : cutRevision == 3 ? 1 : 2, daemon.Attempts);
            if (cutRevision == 3)
            {
                var created = await SuccessorPhysicalWitnessClient.ReadInitialEffectsAsync(scope, startup.FirstResident!.DaemonReceipts, original, ct);
                Assert.Equal(HttpStatusCode.Created, created?.Create.Frame?.Status);
            }
            if (cutRevision == 2)
            {
                RequireHeldReservation();
                await using var competing = StartResumedRouter();
                Assert.Equal(1, await competing.WaitForExitAsync(ct));
                RequireHeldReservation();
                Assert.Equal(cutHead, operation.Read(reservation));
                Assert.Equal(0, daemon.Attempts);
            }
            await cut.StopAsync();
        }
        File.Delete(terminalSocket);
        releaseCut.TrySetResult();
        if (cutRevision == 2)
        {
            File.Delete(resumedTerminal);
            using var released = HostReservation.OpenEnrolled(reservation);
            Assert.Equal(original, released.Enrolled?.Record.State.Pending);
        }

        await using var active = StartResumedRouter();
        await using var remoteRouter = await StartRemoteRouterAsync(active);
        using var http = new HttpClient { BaseAddress = new(resumedRoute) };
        await WaitForRouterAsync(http, remoteRouter ?? active, ct);
        await observation.RequireRunningAsync("first-resident observer before application admission");
        if (heldProcess is not null) await heldProcess.RequireRunningAsync("stock held authority after first resident attach");
        Assert.Equal(2, daemon.Attempts);
        Assert.Equal(fixture.Target.Intent.CreateDigest, daemon.CreatedDigest);
        var installed = Assert.IsType<ServingBrokerSnapshot>(broker());
        Assert.True(installed.Record.Open);
        Assert.Equal(issuer, installed.Record.IssuerEpoch);
        Assert.Equal(original, installed.Record.Binding.Applied.State.AppliedLaunch?.Operation);
        var resident = Assert.IsType<HostCheckpointLaunchEffect>(installed.Record.Binding.Applied.State.AppliedLaunch);
        daemon.AssertObservedResident(resident.InstanceId);
        Assert.Equal(2, installed.Record.Uses.Count(use => use.Phase == ServingBrokerUsePhase.ProbeCompleted));
        Assert.DoesNotContain(installed.Record.Uses, use => use.Kind == ServingBrokerUseKind.Application);
        Assert.Empty(File.ReadLines(receipts));
        var terminal = Assert.IsType<SupervisedLaunchJournalHead>(successorHead.Read(reservation));
        Assert.Equal(5, terminal.Revision);
        if (cutRevision >= 5) Assert.Equal(cutHead, terminal);
        var body = StockBody(fixture.Target, "held-original-first-resident");
        using var reply = await PostStockAsync(http, fixture.Target, body, ct);
        Assert.Equal(HttpStatusCode.OK, reply.StatusCode);
        await ValidateStockBufferedAsync(reply, fixture.Target.Key.Model, ct);
        var ticket = Assert.Single(reply.Headers.GetValues("X-Inference-Ticket"));
        var issued = Assert.IsType<ServingBrokerSnapshot>(broker());
        var application = manager is null ? Assert.Single(issued.Record.Uses, IsIssuedApplication) :
            RequireIssuedApplication(issued.Record, ticket, fixture.Target.Target, body, daemon.BackendIdentity);
        daemon.AssertIssuedApplicationReceipt(body, application);
        var managerOffer = manager is null ? null : Assert.IsType<ManagerDisposition>(FindDispatch(issued.Record, ticket)).Offer;

        await File.WriteAllBytesAsync(release, [], ct);
        using var retireBudget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        retireBudget.CancelAfter(TimeSpan.FromSeconds(8));
        try
        {
            await WaitAsync(() => broker()?.Record is { } settled && settled.Revision > issued.Record.Revision &&
                settled.Binding == issued.Record.Binding && settled.Uses.All(use => use.Id != application.Id) &&
                (managerOffer is null || FindDispatch(settled, ticket) is { IsSettled: true, Retirement: ManagerRetirement.Retired } disposition &&
                 disposition.Offer == managerOffer), "confirmed removal of the exact native use", retireBudget.Token, active);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            var state = ReadStockDiagnostic(() => broker()?.Record is { } record
                ? FormattableString.Invariant($"revision={record.Revision}, use={record.Uses.SingleOrDefault(use => use.Id == application.Id)?.Phase}, manager={FindDispatch(record, ticket)?.Retirement}")
                : null);
            throw new Xunit.Sdk.XunitException($"Native retirement was not observed for the exact first-resident socket ({state}).");
        }
        Assert.Equal(2, daemon.Attempts);

        StockChild StartRouter() => StartCommissioned(terminalSocket, root, route);

        StockChild StartResumedRouter() => StartCommissioned(resumedTerminal, resumedRoot, resumedRoute);

        StockChild StartCommissioned(string socket, string directory, string url) => manager is null
            ? StockChild.Activate(0, [socket], binary, "serve", "--commissioned", directory, "--urls", url)
            : StockChild.Activate(0, [socket], binary, "serve", "--commissioned", directory);

        async Task<StockChild?> StartRemoteRouterAsync(StockChild managerProcess)
        {
            if (manager is null || remoteWriter is null) return null;
            var endpoint = new UriBuilder("https", manager.BindAddress, manager.Port).Uri;
            using (var control = new AuthenticatedRemoteHostClient(endpoint, managerKey.Pin, manager.Authority, routerKey.Certificate))
            {
                while (true)
                {
                    await managerProcess.RequireRunningAsync("first resident authenticated manager readiness");
                    if (await control.ReadInventoryAsync(ct) is { AcceptingOperations: true, Route: { } route })
                    {
                        Assert.True(fixture.Target.Target.Matches(route));
                        break;
                    }
                    await Task.Delay(30, ct);
                }
            }

            var remote = await PrepareRoleAsync("first-manager-router", 0, null, ct);
            var peer = new RemoteManagerEndpoint(manager.Authority, endpoint, managerKey.Pin, [fixture.Target.Target]);
            await WritePrivateAsync(remote, "bootstrap.json", JsonSerializer.SerializeToUtf8Bytes(
                new RemoteRouterBootstrap(1, remoteWriter, [peer]), RemoteRouterBootstrapJson.Default.RemoteRouterBootstrap), 0, ct);
            await WritePrivateAsync(remote, "router.toml", Encoding.UTF8.GetBytes(RouterToml([
                (fixture.Target, new(fixture.Target.Key.Model, fixture.Target.Key.Profile, 8192, 1))])), 0, ct);
            await WritePrivateAsync(remote, "router-certificate.pem", Encoding.UTF8.GetBytes(routerKey.Certificate.ExportCertificatePem()), 0, ct);
            await WritePrivateAsync(remote, "router-key.pem", Encoding.UTF8.GetBytes(routerKey.PrivateKey), 0, ct);
            return StockChild.Start(binary, "serve", "--manager-router", remote, "--urls", resumedRoute);
        }

        void RequireHeldReservation() => Assert.Throws<IOException>(() =>
        {
            using var blocked = HostReservation.OpenEnrolled(reservation);
        });

        async Task<StockChild> StartHeldObserverAsync(string directory, CommissionedPartitionKernelPolicy policy)
        {
            var profile = new ServingBackendProfile(fixture.Target.Key.Model, fixture.Target.Key.Profile, 8192, 1);
            var pythonSha = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(await File.ReadAllBytesAsync("/usr/bin/python3", ct)));
            var handler = new CommissionedServingProcessRecipe(pythonSha, ["/usr/bin/python3", .. StockBackend.Arguments(fixture.Target,
                profile, resumedTerminal, release, receipts, receipts + ".stop", tuning: null, separatesWorker: true)], BackendUid);
            var worker = new CommissionedServingProcessRecipe(pythonSha, ["/usr/bin/python3", "-I", StockChild.SocketScript, "fixture-worker"], BackendUid);
            var endpoint = new ServingHostAddress(fixture.Target.Endpoint.Host, fixture.Target.Endpoint.Port);
            var recipe = new CommissionedServingRecipe(fixture.Target.Key, fixture.Target.PlanDigest, new string('B', 64), profile,
                endpoint, endpoint, handler, worker);
            var settings = new Observer.HeldPartitionBootstrap(scope, IngressUid, ServingUid: 0, fixture.Checkpoint, daemonReaderSocket,
                fixture.Target.ApiVersion, headPeer, FirstResident: true, FirstCatalogHead: catalogHead);
            await WritePrivateAsync(directory, "bootstrap.json", JsonSerializer.SerializeToUtf8Bytes(settings,
                Observer.ObserverBootstrapJson.Default.HeldPartitionBootstrap), RegistrarUid, ct);
            await WritePrivateAsync(directory, "partition-policy.json", JsonSerializer.SerializeToUtf8Bytes(
                new CommissionedPartitionPolicy(scope.Reservation, scope.Commission.Head, 1, 1, 1, 1,
                    scope.Commission.Devices, [fixture.Target.Key], Serving: null, policy, [recipe]),
                Observer.ObserverBootstrapJson.Default.CommissionedPartitionPolicy), RegistrarUid, ct);
            var mismatched = fixture.Approval with { BootId = Guid.NewGuid() };
            await WritePrivateAsync(directory, "first-resident.json", JsonSerializer.SerializeToUtf8Bytes(mismatched,
                CatalogInitialLaunchJsonContext.Default.CatalogInitialApproval), RegistrarUid, ct);
            await WritePrivateAsync(directory, "partition.guard.lock", [], RegistrarUid, ct);
            return StockChild.Activate(0, [heldSocket], "/usr/bin/setpriv", "--reuid=3", "--regid=65534", "--clear-groups",
                "--inh-caps=+sys_ptrace,+sys_admin,+dac_read_search", "--ambient-caps=+sys_ptrace,+sys_admin,+dac_read_search",
                "--", observerBinary, "held", directory);
        }

        async Task GateImageReadAsync(CancellationToken token)
        {
            if (!releaseCut.Task.IsCompleted && operation.Read(reservation)?.Revision == cutRevision)
            {
                cutReached.TrySetResult();
                await releaseCut.Task.WaitAsync(token);
            }
        }

        bool ReadPristine()
        {
            try { return operation.Read(reservation) is null && anchor.IsPristine(fixture.Approval.Digest()); }
            catch (IOException) { return false; }
        }

        async ValueTask<CatalogInitialHostEvidence?> ReadFirstHeldAsync(CancellationToken token)
        {
            if (!Volatile.Read(ref permit)) return null;
            var revision = operation.Read(reservation)?.Revision;
            if (revision == cutRevision && (cutRevision != 3 || daemon.Attempts >= 1) && !releaseCut.Task.IsCompleted)
            {
                cutReached.TrySetResult();
                await releaseCut.Task.WaitAsync(token);
            }
            return daemon.ReadFirstHeld(revision is null);
        }

        async ValueTask<SuccessorHeldPartition?> ReadHeldAsync(CancellationToken token)
        {
            if (cutRevision == 6 && !releaseCut.Task.IsCompleted && broker()?.Record is { Open: false, Revision: 0 })
            {
                cutReached.TrySetResult();
                await releaseCut.Task.WaitAsync(token);
            }
            return await daemon.ReadHeldAsync(token);
        }
    }

    private sealed class StockFirstKernelScope(StockChild enforcer, CommissionedPartitionKernelPolicy policy) : IAsyncDisposable
    {
        internal CommissionedPartitionKernelPolicy Policy { get; } = policy;

        internal static async Task<StockFirstKernelScope> StartAsync(CancellationToken ct)
        {
            var cgroup = "/sys/fs/cgroup/air-first-resident-test-" + Guid.NewGuid().ToString("N");
            var enforcer = StockChild.Start("python3", "-I", StockChild.SocketScript, "fixture-cgroup", cgroup);
            try
            {
                var policy = Assert.IsType<CommissionedPartitionKernelPolicy>(JsonSerializer.Deserialize(await enforcer.ReadReadyAsync(ct),
                    Observer.ObserverBootstrapJson.Default.CommissionedPartitionKernelPolicy));
                Assert.Equal(cgroup, policy.Cgroup);
                return new(enforcer, policy);
            }
            catch
            {
                await enforcer.DisposeAsync();
                if (Directory.Exists(cgroup)) Directory.Delete(cgroup);
                throw;
            }
        }

        public async ValueTask DisposeAsync()
        {
            await enforcer.DisposeAsync();
            Directory.Delete(Policy.Cgroup);
        }
    }

    private sealed class StockFirstDaemon(CatalogInitialFixture fixture, string terminal, string release, string receipts,
        Func<ServingBrokerSnapshot?> readBroker, string? cgroup, Func<CancellationToken, Task>? beforeImage) : IAsyncDisposable
    {
        private readonly Lock _state = new();
        private static readonly string Instance = new('A', 64);
        private int _attempts;
        private int _censusGets;
        private int _inspectGets;
        private int _disconnectedImageReads;
        private bool _imageUnavailable;
        private (string Instance, string Image, string? Router, string? Engine, string State)? _lastInspection;
        private HostCheckpointLaunchEffect? _created;
        private StockBackend? _backend;
        private WebApplication? _writer;
        private WebApplication? _reader;
        internal int Attempts => Volatile.Read(ref _attempts);
        internal int DisconnectedImageReads => Volatile.Read(ref _disconnectedImageReads);
        internal string? CreatedDigest { get; private set; }
        internal StockBackendIdentity BackendIdentity => Assert.IsType<StockBackend>(_backend).Identity;

        internal void SetImageUnavailable(bool unavailable) => Volatile.Write(ref _imageUnavailable, unavailable);

        internal void AssertObservedResident(string instance)
        {
            lock (_state)
            {
                Assert.True(_censusGets > 0);
                Assert.True(_inspectGets > 0);
                Assert.Equal((instance, fixture.Target.Image.Id, fixture.Approval.Head.RouterId, fixture.Target.Key.Engine, "running"),
                    _lastInspection);
            }
        }

        internal void AssertIssuedApplicationReceipt(byte[] body, ServingBrokerUse use)
        {
            Assert.Equal(ServingBrokerUsePhase.Issued, use.Phase);
            Assert.NotNull(use.Accepted);
            ValidateReceipt(receipts, body, Assert.IsType<StockBackend>(_backend), use);
        }

        internal async Task StartAsync(string writer, string reader, CancellationToken ct)
        {
#pragma warning disable IDISP003 // The stock fixture starts this endpoint once and owns its disposal.
            _writer = Build(writer, HandleAsync);
            _reader = Build(reader, ReadAsync);
#pragma warning restore IDISP003
            await _writer.StartAsync(ct);
            await _reader.StartAsync(ct);
            StockSetMode(writer, StockSocketMode);
            StockSetMode(reader, StockSocketMode);
        }

        private static WebApplication Build(string path, RequestDelegate handle)
        {
            var builder = WebApplication.CreateSlimBuilder([]);
            builder.Logging.ClearProviders();
            builder.WebHost.ConfigureKestrel(server => server.ListenUnixSocket(path));
            var application = builder.Build();
            application.Run(handle);
            return application;
        }

        private async Task HandleAsync(HttpContext ctx)
        {
            var pieces = ctx.Request.Path.Value!.Split('/', StringSplitOptions.RemoveEmptyEntries);
            if (!HttpMethods.IsPost(ctx.Request.Method) || pieces.Length < 3 || pieces[0] != fixture.Target.ApiVersion)
            {
                ctx.Response.StatusCode = 405;
                return;
            }
            var attempts = Interlocked.Increment(ref _attempts);
            Assert.Null(readBroker());
            var checkpoint = HostEffectCheckpoint.ReadInstalledState(fixture.Checkpoint);
            Assert.Equal(HostCheckpointPhase.LaunchDispatching, checkpoint.Phase);
            var operation = Assert.IsType<HostMutation>(checkpoint.Transition?.Launch);
            Assert.Equal(fixture.Target.PlanDigest, operation.PlanDigest);
            if (pieces is [_, "containers", "create"])
            {
                Assert.Equal(1, attempts);
                using var collected = new MemoryStream();
                await ctx.Request.Body.CopyToAsync(collected, ctx.RequestAborted);
                var bytes = collected.ToArray();
                Assert.Equal(Convert.FromBase64String(fixture.Target.Intent.CreateBytes), bytes);
                CreatedDigest = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes));
                lock (_state) _created = new(operation, fixture.Target.Plan, Instance);
                ctx.Response.StatusCode = 201;
                ctx.Response.ContentType = "application/json";
                await ctx.Response.WriteAsync(new JsonObject { ["Id"] = Instance }.ToJsonString(), ctx.RequestAborted);
                return;
            }

            Assert.Equal(2, attempts);
            Assert.Equal(new[] { fixture.Target.ApiVersion, "containers", Instance, "start" }, pieces);
            var profile = new ServingBackendProfile(fixture.Target.Key.Model, fixture.Target.Key.Profile, 8192, 1);
            var backend = await StockBackend.StartAsync(fixture.Target, profile, terminal, release, receipts, ctx.RequestAborted, cgroup: cgroup);
            backend.RequireKernelWitness(BackendUid);
            lock (_state)
            {
                Assert.NotNull(_created);
                Assert.Null(_backend);
#pragma warning disable IDISP003 // The checked second effect creates the only backend for this isolated daemon.
                _backend = backend;
#pragma warning restore IDISP003
            }
            ctx.Response.StatusCode = 204;
        }

        private async Task ReadAsync(HttpContext context)
        {
            var route = context.Request.Path.Value!.Split('/', StringSplitOptions.RemoveEmptyEntries);
            if (!HttpMethods.IsGet(context.Request.Method) || route.Length < 3 || route[0] != fixture.Target.ApiVersion)
            {
                context.Response.StatusCode = 405;
                return;
            }

            HostCheckpointLaunchEffect? resident;
            StockBackend? backend;
            lock (_state) (resident, backend) = (_created, _backend);
            var create = Assert.IsType<JsonObject>(JsonNode.Parse(Convert.FromBase64String(fixture.Target.Intent.CreateBytes)));
            var state = backend is null ? "created" : "running";
            if (route is [_, "images", var image, "json"] && image == fixture.Target.Image.Id)
            {
                if (Volatile.Read(ref _imageUnavailable))
                {
                    Interlocked.Increment(ref _disconnectedImageReads);
                    context.Abort();
                    return;
                }
                if (beforeImage is not null) await beforeImage(context.RequestAborted);
                await Reply(new JsonObject { ["Id"] = image, ["RepoDigests"] = new JsonArray(fixture.Target.Image.RepoDigest),
                    ["Os"] = "linux", ["Architecture"] = "amd64", ["Config"] = ImageDefaults() });
            }
            else if (route is [_, "containers", "json"])
            {
                var entries = new JsonArray();
                if (resident is not null) entries.Add((JsonNode)new JsonObject { ["Id"] = resident.InstanceId,
                    ["State"] = state, ["Labels"] = create["Labels"]!.DeepClone() });
                lock (_state) _censusGets++;
                await Reply(entries);
            }
            else if (route is [_, "containers", var instance, "json"] && resident?.InstanceId == instance)
            {
                create["Env"] = (ImageDefaults()["Env"])!.DeepClone();
                create["Labels"]!["fixture.image"] = "pinned";
                var effectiveHost = Assert.IsType<JsonObject>(create["HostConfig"]!.DeepClone());
                effectiveHost["Privileged"] = false;
                effectiveHost["NetworkMode"] = "bridge";
                effectiveHost["IpcMode"] = "private";
                effectiveHost["ShmSize"] = 67108864;
                effectiveHost["RestartPolicy"] = new JsonObject { ["Name"] = "no", ["MaximumRetryCount"] = 0 };
                effectiveHost["LogConfig"] = new JsonObject { ["Type"] = "json-file", ["Config"] = new JsonObject() };
                lock (_state)
                {
                    _inspectGets++;
                    var labels = create["Labels"];
                    _lastInspection = (instance, fixture.Target.Image.Id, labels?[DockerLifecycleProvider.LabelRouter]?.GetValue<string>(),
                        labels?[DockerLifecycleProvider.LabelEngine]?.GetValue<string>(), state);
                }
                await Reply(new JsonObject { ["Id"] = instance, ["Image"] = fixture.Target.Image.Id,
                    ["Config"] = create, ["HostConfig"] = effectiveHost,
                    ["State"] = new JsonObject { ["Status"] = state, ["Running"] = backend is not null,
                        ["Paused"] = false, ["Restarting"] = false, ["Dead"] = false,
                        ["Pid"] = backend?.Identity.Handler.ProcessId ?? 0 } });
            }
            else context.Response.StatusCode = 404;

            Task Reply(JsonNode json)
            {
                context.Response.ContentType = "application/json";
                return context.Response.WriteAsync(json.ToJsonString(), context.RequestAborted);
            }
        }

        private static JsonObject ImageDefaults() => new() { ["Env"] = new JsonArray("FIXTURE=image"),
            ["Labels"] = new JsonObject { ["fixture.image"] = "pinned" } };

        internal CatalogInitialHostEvidence ReadFirstHeld(bool pristine)
        {
            var applied = HostEffectCheckpoint.ReadInstalledCommitment(fixture.Checkpoint);
            lock (_state)
            {
                var generation = applied.State.AppliedLaunch is not null && _backend is { } backend
                    ? backend.Serving(backend.Binding(Scope(), applied, fixture.Target, 1, 1, journal: null)) : null;
                return new(fixture.Approval, pristine, _created?.InstanceId, _backend is not null, generation);
            }
        }

        internal ValueTask<SuccessorHeldPartition?> ReadHeldAsync(CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            var snapshot = readBroker()?.Record;
            lock (_state)
            {
                if (snapshot is null || _created is not { } resident || _backend is not { } backend)
                    return ValueTask.FromResult<SuccessorHeldPartition?>(null);
                var binding = snapshot.Binding;
                return ValueTask.FromResult<SuccessorHeldPartition?>(new(binding.Scope, binding.CatalogHead,
                    binding.Applied.State.Revision, 1, 1, 1, !snapshot.Open, Scope().Commission.Devices, resident,
                    binding.Route, fixture.Target.Image, true, fixture.Target.Plan.BackendRoute, fixture.Target.Endpoint,
                    null, backend.Serving(binding)));
            }
        }

        private EnrolledSuccessorScope Scope() => new(fixture.Approval.Scope.Reservation, fixture.Startup.Authority.Catalog);

        public async ValueTask DisposeAsync()
        {
            if (_reader is not null) await _reader.DisposeAsync();
            if (_writer is not null) await _writer.DisposeAsync();
            if (_backend is not null) await _backend.DisposeAsync();
        }
    }
}
