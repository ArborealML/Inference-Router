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
    [InlineData(false, false, true, 5)]
    [InlineData(true, false, true, 6)]
    public async Task StockProcessColdStartsCatalogFirstResident(bool standalone, bool hip, bool mixed, int cutRevision)
    {
        Assert.Equal(0U, HeadReadV1Tests.EffectiveUid());
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(125));
        var ct = guard.Token;
        var artifacts = StockProcessBinaries();
        var binary = Path.Combine(artifacts, standalone ? "Arboreal.InferenceRouter.Server" : "air");
        await SetStockOwnerAsync(_directory.FullName, 0, ct);
        StockSetMode(_directory.FullName, ScratchMode | UnixFileMode.SetGroup);

        var writerSocket = StockPath("first-ingress.sock");
        var terminalSocket = StockPath("first-terminal.sock");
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
        var fixture = BuildCatalogInitialFixture(writerSocket, hip, mixed, provisioned);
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
        await File.WriteAllBytesAsync(release, [], ct);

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
        await using var daemon = new StockFirstDaemon(fixture, terminalSocket, release, receipts, broker);
        await daemon.StartAsync(daemonSocket, daemonReaderSocket, ct);
        await using var held = new StockSocketPeer(StockPath("first-held.sock"), (accepted, cert, token) =>
            SuccessorPhysicalWitnessEndpoint.ServeHeldPartitionAsync(accepted, IngressUid, cert, scope, ReadHeldAsync, token,
                servingUid: 0, readInitial: ReadFirstHeldAsync));

        var catalogRecords = StockPath("first-catalog.records");
        var catalogFloor = StockPath("first-catalog.floor");
        var topologyFrame = new CatalogAuthorityFrame(CatalogAuthorityV2.ReadTopology, CatalogAuthorityV2.TopologyVersion,
            catalog.Scope, 0, null, catalog);
        WriteFrame(catalogRecords, topologyFrame, CatalogAuthorityJsonContext.Default.CatalogAuthorityFrame);
        var floor = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
            JsonSerializer.SerializeToUtf8Bytes(topologyFrame, CatalogAuthorityJsonContext.Default.CatalogAuthorityFrame)));
        WriteFrame(catalogFloor, new CatalogAuthorityFloor(CatalogAuthorityV2.ReadTopology, CatalogAuthorityV2.TopologyVersion,
            catalog.Scope, 0, floor), CatalogAuthorityJsonContext.Default.CatalogAuthorityFloor);
        var topology = new CatalogAuthorityStore(catalog.Scope, catalogRecords, catalogFloor);
        await using var catalogSource = new StockSocketPeer(StockPath("first-catalog-src.sock"), (accepted, cert, token) =>
            CatalogAuthorityEndpoint.ServeCommissionAsync(accepted, 0, cert, catalog.Scope,
                _ => ValueTask.FromResult<CatalogAuthoritySnapshot?>(catalog), token));
        await using var catalogHead = new StockSocketPeer(StockPath("first-catalog-head.sock"), (accepted, cert, token) =>
            CatalogAuthorityEndpoint.ServeTopologyAsync(accepted, 0, cert, catalog.Scope, topology, token));

        using var ingressKey = new StockPeerKey("first-ingress");
        using var observationKey = new StockPeerKey("first-observation");
        using var retirementKey = new StockPeerKey("first-retirement");
        var observationSocket = StockPath("first-observe.sock");
        var retirementSocket = StockPath("first-retire.sock");
        var ingressRole = await PrepareRoleAsync("first-ingress-role", IngressUid, ingressKey, ct);
        var observationRole = await PrepareRoleAsync("first-observe-role", ObserverUid, observationKey, ct);
        var retirementRole = await PrepareRoleAsync("first-retire-role", RegistrarUid, retirementKey, ct);
        var auditRoot = await PrepareRoleAsync("first-audit", IngressUid, null, ct);
        await WritePrivateAsync(auditRoot, "daemon-ingress.audit", [], IngressUid, ct);
        await WritePrivateAsync(ingressRole, "bootstrap.json", JsonSerializer.SerializeToUtf8Bytes(
            new Observer.IngressBootstrap(scope, 0, writerSocket, daemonSocket, fixture.Checkpoint,
                headPeer, 9000, auditRoot, ObserverUid, receiptsSocket, held.SuccessorPeer, FirstResident: true),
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
            File.Exists(retirementSocket), "first-resident authority sockets", ct, ingress, observation, retirement);

        var startup = new CommissionedServerBootstrap(new(catalog.Scope, catalogSource.CatalogPeer, catalogHead.CatalogPeer),
            fixture.Claim, fixture.Checkpoint, new(observationSocket, observationKey.Pin), headPeer, headPeer,
            held.SuccessorPeer, issuer, 15_000, terminalSocket, BackendUid, 10_000,
            FirstResident: new(1, fixture.Target.Key, new(receiptsSocket, ingressKey.Pin)));
        var root = await PrepareRoleAsync("first-router", 0, null, ct);
        await WritePrivateAsync(root, "bootstrap.json", JsonSerializer.SerializeToUtf8Bytes(startup,
            CommissionedServerBootstrapJson.Default.CommissionedServerBootstrap), 0, ct);
        await WritePrivateAsync(root, "router.toml", Encoding.UTF8.GetBytes(fixture.Toml), 0, ct);

        const string route = "http://127.0.0.1:29285";
        await using (var rejected = StartRouter()) Assert.Equal(1, await rejected.WaitForExitAsync(ct));
        File.Delete(terminalSocket);
        Assert.Equal(0, daemon.Attempts);
        Assert.True(ReadPristine());

        Volatile.Write(ref permit, true);
        SupervisedLaunchJournalHead cutHead;
        HostMutation original;
        await using (var cut = StartRouter())
        {
            await cutReached.Task.WaitAsync(ct);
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
                var competingTerminal = StockPath("first-competing-terminal.sock");
                var competingRoot = await PrepareRoleAsync("first-competing-router", 0, null, ct);
                await WritePrivateAsync(competingRoot, "bootstrap.json", JsonSerializer.SerializeToUtf8Bytes(
                    startup with { TerminalSocket = competingTerminal }, CommissionedServerBootstrapJson.Default.CommissionedServerBootstrap), 0, ct);
                await WritePrivateAsync(competingRoot, "router.toml", Encoding.UTF8.GetBytes(fixture.Toml), 0, ct);
                await using var competing = StockChild.Activate(0, [competingTerminal], binary,
                    "serve", "--commissioned", competingRoot, "--urls", route);
                Assert.Equal(1, await competing.WaitForExitAsync(ct));
                Assert.Equal(cutHead, operation.Read(reservation));
                Assert.Equal(0, daemon.Attempts);
            }
            await cut.StopAsync();
        }
        File.Delete(terminalSocket);
        releaseCut.TrySetResult();

        await using var active = StartRouter();
        using var http = new HttpClient { BaseAddress = new(route) };
        await WaitForRouterAsync(http, active, ct);
        Assert.Equal(2, daemon.Attempts);
        Assert.Equal(fixture.Target.Intent.CreateDigest, daemon.CreatedDigest);
        var installed = Assert.IsType<ServingBrokerSnapshot>(broker());
        Assert.True(installed.Record.Open);
        Assert.Equal(issuer, installed.Record.IssuerEpoch);
        Assert.Equal(original, installed.Record.Binding.Applied.State.AppliedLaunch?.Operation);
        Assert.Equal(2, installed.Record.Uses.Count(use => use.Phase == ServingBrokerUsePhase.ProbeCompleted));
        var terminal = Assert.IsType<SupervisedLaunchJournalHead>(successorHead.Read(reservation));
        Assert.Equal(5, terminal.Revision);
        if (cutRevision >= 5) Assert.Equal(cutHead, terminal);
        var body = StockBody(fixture.Target, "first-resident");
        using var reply = await PostStockAsync(http, fixture.Target, body, ct);
        Assert.Equal(HttpStatusCode.OK, reply.StatusCode);
        await ValidateStockBufferedAsync(reply, fixture.Target.Key.Model, ct);
        await WaitAsync(() => broker()?.Record.Uses.Count(use => use.Kind == ServingBrokerUseKind.Application &&
            use.Phase == ServingBrokerUsePhase.Retired) == 1, "native first-resident retirement", ct, active);
        var retired = Assert.Single(Assert.IsType<ServingBrokerSnapshot>(broker()).Record.Uses,
            use => use.Kind == ServingBrokerUseKind.Application);
        daemon.AssertApplicationReceipt(body, retired);
        Assert.Equal(2, daemon.Attempts);

        StockChild StartRouter() => StockChild.Activate(0, [terminalSocket], binary, "serve", "--commissioned", root, "--urls", route);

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

    private sealed class StockFirstDaemon(CatalogInitialFixture fixture, string terminal, string release, string receipts,
        Func<ServingBrokerSnapshot?> readBroker) : IAsyncDisposable
    {
        private readonly Lock _state = new();
        private static readonly string Instance = new('A', 64);
        private int _attempts;
        private HostCheckpointLaunchEffect? _created;
        private StockBackend? _backend;
        private WebApplication? _writer;
        private WebApplication? _reader;
        internal int Attempts => Volatile.Read(ref _attempts);
        internal string? CreatedDigest { get; private set; }

        internal void AssertApplicationReceipt(byte[] body, ServingBrokerUse use)
        {
            Assert.NotNull(use.Terminal);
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
            var backend = await StockBackend.StartAsync(fixture.Target, profile, terminal, release, receipts, ctx.RequestAborted);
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
            if (route is [_, "containers", "json"])
            {
                var entries = new JsonArray();
                if (resident is not null) entries.Add((JsonNode)new JsonObject { ["Id"] = resident.InstanceId,
                    ["State"] = state, ["Labels"] = create["Labels"]!.DeepClone() });
                await Reply(entries);
            }
            else if (route is [_, "containers", var instance, "json"] && resident?.InstanceId == instance)
            {
                await Reply(new JsonObject { ["Id"] = instance, ["Image"] = fixture.Target.Image.Id,
                    ["Config"] = create, ["HostConfig"] = create["HostConfig"]!.DeepClone(),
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
