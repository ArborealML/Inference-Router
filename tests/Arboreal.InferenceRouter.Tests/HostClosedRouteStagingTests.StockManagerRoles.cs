using System.Globalization;
using System.Net;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Arboreal.InferenceRouter.Lifecycle;
using Arboreal.InferenceRouter.Server;

namespace Arboreal.InferenceRouter.Tests;

public sealed partial class HostClosedRouteStagingTests
{
    [Fact]
    public async Task StockProcessRouterConfigurationBindsTheExactInstalledRecipes()
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var secondary = new HostClosedRouteStagingTests();
        var first = await SeedStockProcessAsync(StockPath("ingress"), guard.Token);
        var second = await secondary.SeedStockProcessAsync(secondary.StockPath("ingress"), guard.Token, alternate: true);
        var primaryRecipes = first.Configuration.Catalog.Targets;
        var independent = Assert.Single(second.Configuration.Catalog.Targets, target => target.Plan == second.Initial.Plan);
        var writerFence = HostReservation.ProvisionEnrolled(StockPath("router-writer.reservation"), new("fixture-router-writer", 1));
        using var reservation = HostReservation.OpenEnrolled(writerFence);
        using var routerKey = new StockPeerKey("router-only");
        using var firstKey = new StockPeerKey("first-manager");
        using var secondKey = new StockPeerKey("second-manager");
        var firstPeer = PeerFor(first, firstKey, 29191, [.. primaryRecipes]);
        var secondPeer = PeerFor(second, secondKey, 29192, independent);
        var bootstrap = new RemoteRouterBootstrap(1, writerFence, [firstPeer, secondPeer]);
        var snapshot = JsonSerializer.Deserialize(JsonSerializer.SerializeToUtf8Bytes(bootstrap, RemoteRouterBootstrapJson.Default.RemoteRouterBootstrap),
            RemoteRouterBootstrapJson.Default.RemoteRouterBootstrap);
        Assert.True(snapshot?.IsValid());
        var targets = primaryRecipes.Select(target => (target, first.ProfileFor(target))).Append((independent, second.ProfileFor(independent)));
        var config = RouterConfigLoader.Load(RouterToml(targets));
        Assert.All(config.Engines.Values, engine => Assert.Equal(EngineLifecycleOwner.External, engine.ResolveLifecycleOwner()));
        using var firstClient = new AuthenticatedRemoteHostClient(firstPeer.Endpoint, firstPeer.ManagerLeafSha256, firstPeer.Authority, routerKey.Certificate);
        using var secondClient = new AuthenticatedRemoteHostClient(secondPeer.Endpoint, secondPeer.ManagerLeafSha256, secondPeer.Authority, routerKey.Certificate);
        var host = new InProcessHostManager([], remotes:
            [new(firstPeer.Authority, firstPeer.Recipes, firstClient), new(secondPeer.Authority, secondPeer.Recipes, secondClient)]);
        Assert.Equal(3, host.Validate(config).Count);

        RemoteManagerEndpoint PeerFor(StockSeed seed, StockPeerKey key, int port, params CheckedEnrolledTarget[] targets)
        {
            var enrollment = seed.Scope.Reservation.Enrollment!;
            return new(new(Guid.NewGuid(), enrollment.Group, enrollment.Generation, writerFence.Identity),
                new UriBuilder("https", "127.0.0.1", port).Uri, key.Pin, [.. targets.Select(target => target.Target)]);
        }
    }

    [Fact]
    public async Task StockProcessManagerEvidenceRejectsSwappedAcceptedSocketsRoutesAndBodies()
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var seed = await SeedStockProcessAsync(StockPath("ingress"), guard.Token);
        var target = Assert.Single(seed.Configuration.Catalog.Targets, candidate => candidate.Plan == seed.Initial.Plan).Target;
        var scope = seed.Scope.Reservation;
        var enrollment = scope.Enrollment!;
        var route = new VerifiedInstanceRoute(enrollment.Group, enrollment.Generation, target.Engine, target.PlanDigest,
            seed.Initial.InstanceId, new string('A', 64), seed.Checkpoint.State.Epoch, RouteIncarnation: 1);
        var binding = new ServingBrokerBinding(scope, seed.Scope.Commission.Head, seed.Checkpoint, route, new string('B', 64), 1);
        var backend = new StockBackendIdentity(new(10, 20), new(11, 21), new(1, 2), new(3, new("127.0.0.1", 1234), 5, 6));
        var authority = new ManagerAuthorityBinding(Guid.NewGuid(), enrollment.Group, enrollment.Generation, Guid.NewGuid());
        var operation = RemoteManagerProtocol.OperationFor(authority, 1);
        const string ticket = "fixture-ticket";
        var body = "original"u8.ToArray();
        var offer = new ManagerOffer(authority, operation, 1, ticket, ManagerOfferKind.Dispatch, target, route, 1, body.Length,
            Convert.ToHexString(SHA256.HashData(body)), DateTimeOffset.UtcNow.AddMinutes(1));
        var disposition = new ManagerDisposition(offer, ManagerEffect.Ended, ManagerDelivery.Delivered, ManagerRetirement.Pending, false, null, null);
        var invocation = new VerifiedInstanceInvocation(route, operation, target.Endpoint, 1, Guid.NewGuid());
        var exclusion = StockExclusion(binding, backend);
        var id = Guid.NewGuid();
        var accepted = new ServingHostAcceptedSocket(new(exclusion.Binding, id, ServingBrokerUseKind.Application, invocation,
            backend.Namespace, backend.Handler, backend.Worker, new("127.0.0.1", 1235), backend.Listener.Bound), 41, 42, exclusion.Digest);
        var use = new ServingBrokerUse(id, route, ServingBrokerUseKind.Application, operation, invocation, ServingBrokerUsePhase.Issued, accepted);
        var record = new ServingBrokerRecord(ServingBrokerRecord.CurrentFormat, scope, 1, null, Guid.NewGuid(), binding, Open: true,
            Close: null, [use], ManagerOperations: new(authority, 0, 1, [disposition]));
        Assert.Equal(use, RequireIssuedApplication(record, ticket, target, body, backend));
        Assert.ThrowsAny<Xunit.Sdk.XunitException>(() => RequireIssuedApplication(record, ticket, target, "Original"u8, backend));
        Assert.ThrowsAny<Xunit.Sdk.XunitException>(() => RequireIssuedApplication(record with
        {
            ManagerOperations = new(authority, 0, 1, [disposition with { Offer = offer with { Route = route with { RouteIncarnation = 2 } } }]),
        }, ticket, target, body, backend));
        Assert.ThrowsAny<Xunit.Sdk.XunitException>(() => RequireIssuedApplication(record with
        {
            Uses = [use with { Accepted = accepted with { Request = accepted.Request with { Invocation = invocation with { Id = Guid.NewGuid() } } } }],
        }, ticket, target, body, backend));
    }

    [StockProcessTheory(Timeout = 165_000)]
    [InlineData("air")]
    public Task StockProcessRoutesThroughTwoIndependentManagerLeaves(string executable) =>
        WithStockManagerRolesAsync(executable, crashDuringUse: false);

    [StockProcessTheory(Timeout = 165_000)]
    [InlineData("air")]
    public Task StockProcessPreservesUnconfirmedManagerUseAcrossRestart(string executable) =>
        WithStockManagerRolesAsync(executable, crashDuringUse: true);

    [StockProcessTheory(Timeout = 165_000)]
    [InlineData("air", "fd-first")]
    [InlineData("air", "native-first")]
    [InlineData("air", "cancel")]
    public Task StockProcessSeparatesTerminalPrerequisitesForTheOriginalSuccessor(string executable, string cut) =>
        WithStockManagerRolesAsync(executable, crashDuringUse: false, terminalCut: cut);

    private async Task WithStockManagerRolesAsync(string executable, bool crashDuringUse, string? terminalCut = null)
    {
        Assert.True(OperatingSystem.IsLinux() && RuntimeInformation.ProcessArchitecture == Architecture.X64);
        Assert.Equal(0U, HeadReadV1Tests.EffectiveUid());
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(145));
        var ct = guard.Token;
        var artifacts = Environment.GetEnvironmentVariable("AIR_STOCK_PROCESS_BINARIES") ?? throw new InvalidOperationException();
        var binary = Path.Combine(artifacts, executable);
        using var routerKey = new StockPeerKey("router-only");
        using var firstKey = new StockPeerKey("first-manager");
        using var secondKey = new StockPeerKey("second-manager");
        using var secondary = new HostClosedRouteStagingTests();
        var writerFence = HostReservation.ProvisionEnrolled(StockPath("router-writer.reservation"), new("fixture-router-writer", 1));
        var firstRole = new StockManagerRole(Guid.NewGuid(), writerFence.Identity, 29191, routerKey.Pin, firstKey,
            ManagedOperationTimeoutMs: 600_000);
        var secondRole = new StockManagerRole(Guid.NewGuid(), writerFence.Identity, 29192, routerKey.Pin, secondKey,
            ManagedOperationTimeoutMs: 90_000);
        await WithStockHostAsync(artifacts, alternate: false, firstRole, first =>
            secondary.WithStockHostAsync(artifacts, alternate: true, secondRole, second => ExerciseRolesAsync(first, second), ct), ct);

        async Task ExerciseRolesAsync(StockInstalledHost first, StockInstalledHost second)
        {
            var firstPeer = Peer(first, firstKey, first.A, first.B);
            var secondPeer = Peer(second, secondKey, second.A);
            var routerDirectory = await PrepareRoleAsync("router-only", 0, null, ct);
            await WritePrivateAsync(routerDirectory, "bootstrap.json", JsonSerializer.SerializeToUtf8Bytes(
                new RemoteRouterBootstrap(1, writerFence, [firstPeer, secondPeer]), RemoteRouterBootstrapJson.Default.RemoteRouterBootstrap), 0, ct);
            await WritePrivateAsync(routerDirectory, "router.toml", Encoding.UTF8.GetBytes(RouterToml(
                [(first.A, first.Seed.ProfileFor(first.A)), (first.B, first.Seed.ProfileFor(first.B)), (second.A, second.Seed.ProfileFor(second.A))])), 0, ct);
            await WritePrivateAsync(routerDirectory, "router-certificate.pem", Encoding.UTF8.GetBytes(routerKey.Certificate.ExportCertificatePem()), 0, ct);
            await WritePrivateAsync(routerDirectory, "router-key.pem", Encoding.UTF8.GetBytes(routerKey.PrivateKey), 0, ct);

            await using var firstManager = StartManager(first);
            using var firstControl = OpenControl(firstPeer);
            var firstInventory = await WaitForManagerAsync(firstControl, firstManager, first, accepts: true, ct);
            Assert.Equal(firstRole.ManagedOperationTimeoutMs, firstInventory.ManagedOperationTimeoutMs);
            var authority = firstPeer.Authority;
            var delayed = new ManagerOffer(authority, RemoteManagerProtocol.OperationFor(authority, 5), 5, "delayed",
                ManagerOfferKind.Activate, first.B.Target, Route: null, CredentialEpoch: 1, BodyLength: 2,
                new string('D', 64), DateTimeOffset.UtcNow.AddMinutes(1));
            var tombstone = await firstControl.SignalAsync(new(delayed, Delivery: null), ct);
            Assert.True(tombstone is { Outcome: ManagerReplyKind.Known, Disposition: { Effect: ManagerEffect.NoEffect, IsSettled: true } });
            Assert.Equal(tombstone, await firstControl.OfferActivationAsync(delayed, ct));
            Assert.Equal(ManagerReplyKind.Conflict, (await firstControl.OfferActivationAsync(delayed with { BodyLength = 3 }, ct))?.Outcome);
            var stale = authority with { Writer = Guid.NewGuid() };
            Assert.Equal(ManagerReplyKind.Refused, (await firstControl.OfferActivationAsync(delayed with
            {
                Authority = stale, Operation = RemoteManagerProtocol.OperationFor(stale, delayed.Sequence),
            }, ct))?.Outcome);
            Assert.Empty(first.Daemon.Effects);
            await using var legacy = StockChild.StartRole(BackendUid, "env", "-u", "FIXTURE_FAIL", "FIXTURE_PORT=18123",
                "FIXTURE_MODEL=fixture-model", "python3", "-I", Path.Combine(artifacts, "fake-upstream.py"));
            Assert.Contains("listening", await legacy.ReadReadyAsync(ct), StringComparison.Ordinal);
            const string entry = "http://127.0.0.1:29190";
            await using var router = StockChild.Start(binary, "serve", "--manager-router", routerDirectory, "--urls", entry);
            using var http = new HttpClient { BaseAddress = new Uri(entry), Timeout = Timeout.InfiniteTimeSpan };
            await WaitForRouterAsync(http, router, ct);
            var duplicateDirectory = await PrepareRoleAsync("router-copy", 0, null, ct);
            foreach (var file in new[] { "bootstrap.json", "router.toml", "router-certificate.pem", "router-key.pem" })
                await WritePrivateAsync(duplicateDirectory, file, await File.ReadAllBytesAsync(Path.Combine(routerDirectory, file), ct), 0, ct);
            using (var duplicateDeadline = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                duplicateDeadline.CancelAfter(TimeSpan.FromSeconds(8));
                await using var duplicate = StockChild.Start(binary, "serve", "--manager-router", duplicateDirectory,
                    "--urls", "http://127.0.0.1:29193");
                Assert.Equal(1, await duplicate.WaitForExitAsync(duplicateDeadline.Token));
            }

            var cancelIncumbent = terminalCut == "cancel";
            var incumbentTerminal = cancelIncumbent ? "request.cancelled" : "request.completed";
            var markerFile = new FileInfo(first.ReceiptsA + ".terminal-cut");
            if (terminalCut is not null)
                await WritePrivateAsync(markerFile.DirectoryName!, markerFile.Name, [], BackendUid, ct);
            var bodyA = StockBody(first.A, terminalCut is null ? "held-original" : "terminal-cut-" + terminalCut, stream: cancelIncumbent);
            using var replyA = await PostStockAsync(http, first.A, bodyA, ct);
            var ticketA = Assert.Single(replyA.Headers.GetValues("X-Inference-Ticket"));
            if (!replyA.IsSuccessStatusCode)
            {
                var evidence = await DescribeStockTransitionAsync(http, ticketA, first.Seed, first.Operation, first.Journal,
                    first.ReadBroker, first.Daemon);
                throw new Xunit.Sdk.XunitException(FormattableString.Invariant($"The standalone incumbent returned {(int)replyA.StatusCode}. {evidence}"));
            }
            Task? incumbentStream = null;
            if (cancelIncumbent)
            {
                var prefix = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                incumbentStream = ValidateStockStreamAsync(replyA, first.A.Key.Model, prefix, ct, expectCancelled: true);
                if (await Task.WhenAny(prefix.Task, incumbentStream).WaitAsync(ct) == incumbentStream) await incumbentStream;
            }
            else await ValidateStockBufferedAsync(replyA, first.A.Key.Model, ct);
            var initialBroker = await ReadStockBrokerAsync(first, record => HasIssuedUse(record, ticketA),
                "anchored incumbent application use", ct, firstManager, router);
            var aUse = RequireIssuedApplication(initialBroker.Record, ticketA, first.A.Target, bodyA, first.Initial.Identity);
            ValidateReceipt(first.ReceiptsA, bodyA, first.Initial, aUse);
            var aOffer = Assert.Single(initialBroker.Record.ManagerOperations!.Records, state => state.Offer.Ticket == ticketA).Offer;
            Assert.True(aOffer.Sequence > delayed.Sequence);
            RequireFullHostBudget(aOffer, 600_000);

            var bodyB = StockBody(first.B, "queued-original", stream: true);
            using var replyB = await PostStockAsync(http, first.B, bodyB, ct);
            Assert.Equal(HttpStatusCode.OK, replyB.StatusCode);
            Assert.Equal("text/event-stream", replyB.Content.Headers.ContentType?.MediaType);
            var firstPayload = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var streamLifetime = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var streamed = ValidateStockStreamAsync(replyB, first.B.Key.Model, firstPayload, streamLifetime.Token);
            var ticketB = await ReadQueuedTicketAsync(http, first.B, ct);
            Assert.Equal(ticketB, Assert.Single(replyB.Headers.GetValues("X-Inference-Ticket")));
            await WaitAsync(() => first.ReadBroker()?.Record.Close is { Conclusive: false },
                "sealed first manager with its original application still held", ct, firstManager, router);
            Assert.Empty(first.Daemon.Effects);
            Assert.Empty(File.ReadAllLines(first.ReceiptsB));
            Assert.False(firstPayload.Task.IsCompleted);

            if (cancelIncumbent)
            {
                using var cancelled = await http.DeleteAsync("/admin/tickets/" + ticketA, ct);
                Assert.Equal(HttpStatusCode.NoContent, cancelled.StatusCode);
                await incumbentStream!.WaitAsync(ct);
            }

            string? heldEvidence = null;
            if (terminalCut is not null)
            {
                await WaitAsync(() => new FileInfo(markerFile.FullName).Length > 0, "controlled terminal prerequisite", ct, firstManager, router);
                using var marker = JsonDocument.Parse(await File.ReadAllBytesAsync(markerFile.FullName, ct));
                var cut = marker.RootElement;
                var accepted = Assert.IsType<ServingHostAcceptedSocket>(aUse.Accepted);
                var fdHeld = terminalCut == "native-first";
                Assert.Equal(aUse.Id, cut.GetProperty("Use").GetGuid());
                Assert.Equal(accepted.AcceptedInode, cut.GetProperty("Inode").GetUInt64());
                Assert.Equal(accepted.AcceptedCookie, cut.GetProperty("Cookie").GetUInt64());
                Assert.Equal(fdHeld ? "native-sent" : "fd-closed", cut.GetProperty("Stage").GetString());
                var descriptor = FormattableString.Invariant($"socket:[{accepted.AcceptedInode}]");
                var peerDescriptors = Directory.EnumerateFileSystemEntries(FormattableString.Invariant($"/proc/{accepted.Request.Handler.ProcessId}/fd"));
                Assert.Equal(fdHeld, peerDescriptors.Any(path => new FileInfo(path).LinkTarget == descriptor));
                var held = await ReadStockBrokerAsync(first, record => FindDispatch(record, ticketA) is
                        { Retirement: ManagerRetirement.Pending } && HasIssuedUse(record, ticketA),
                    "the original use is still issued while one prerequisite is held", ct, firstManager, router);
                Assert.Equal(aUse, RequireIssuedApplication(held.Record, ticketA, first.A.Target, bodyA, first.Initial.Identity));
                Assert.True(held.Record.Close is { Conclusive: false });
                Assert.False(File.Exists(first.Release));
                heldEvidence = FormattableString.Invariant($"mode=controlled cut={terminalCut} use={aUse.Id} socket_inode={accepted.AcceptedInode} held_revision={held.Record.Revision} expected_fd_held={fdHeld} retirement=pending");
            }

            var crash = crashDuringUse ? await RestartWithUnconfirmedUseAsync() : null;
            await using var recoveringManager = crash?.Restarted;

            // Start the other manager only once the first backend is independently
            // known to be sealed. Both residents have the same canonical model.
            await using var secondManager = StartManager(second);
            using var secondControl = OpenControl(secondPeer);
            var secondInventory = await WaitForManagerAsync(secondControl, secondManager, second, accepts: true, ct);
            Assert.Equal(secondRole.ManagedOperationTimeoutMs, secondInventory.ManagedOperationTimeoutMs);
            var independentBody = StockBody(second.A, "held-original-independent");
            using var independent = await PostStockAsync(http, second.A, independentBody, ct);
            Assert.Equal(HttpStatusCode.OK, independent.StatusCode);
            await ValidateStockBufferedAsync(independent, second.A.Key.Model, ct);
            var independentTicket = Assert.Single(independent.Headers.GetValues("X-Inference-Ticket"));
            var independentBroker = await ReadStockBrokerAsync(second, record => HasIssuedUse(record, independentTicket),
                "anchored independent application use", ct, secondManager, router);
            var independentUse = RequireIssuedApplication(independentBroker.Record, independentTicket, second.A.Target,
                independentBody, second.Initial.Identity);
            var independentOffer = Assert.Single(independentBroker.Record.ManagerOperations!.Records, disposition =>
                disposition.Offer.Ticket == independentTicket && disposition.Offer.Kind == ManagerOfferKind.Dispatch).Offer;
            RequireFullHostBudget(independentOffer, 90_000);
            ValidateReceipt(second.ReceiptsA, independentBody, second.Initial, independentUse);
            await File.WriteAllBytesAsync(second.Release, [], ct);
            await WaitAsync(() => second.ReadBroker()?.Record.ManagerOperations?.Records.SingleOrDefault(disposition =>
                    disposition.Offer == independentOffer) is { IsSettled: true, Retirement: ManagerRetirement.Retired },
                "independent operation retirement before releasing the first domain", ct, secondManager, router);
            var independentCutoff = await AssertRequestDispositionsAsync(http, ticketA, independentTicket, ct, incumbentTerminal);
            Assert.Empty(second.Daemon.Effects);
            Assert.Empty(first.Daemon.Effects);
            Assert.False(firstPayload.Task.IsCompleted);
            using var legacyRequest = new StringContent("""{"model":"fixture-model","messages":[{"role":"user","content":"forward"}]}""",
                Encoding.UTF8, "application/json");
            using var legacyReply = await http.PostAsync("/v1/chat/completions", legacyRequest, ct);
            Assert.Equal(HttpStatusCode.OK, legacyReply.StatusCode);
            using var forwarded = JsonDocument.Parse(await legacyReply.Content.ReadAsByteArrayAsync(ct));
            Assert.Equal("fixture-model", forwarded.RootElement.GetProperty("model").GetString());
            Assert.Equal("fixture-ok", forwarded.RootElement.GetProperty("choices")[0].GetProperty("message").GetProperty("content").GetString());
            Assert.Empty(first.Daemon.Effects);
            Assert.Empty(second.Daemon.Effects);

            if (crash is not null)
            {
                var anchored = await ReadStockBrokerAsync(first, static _ => true, "stable recovered manager broker", ct,
                    crash.Restarted, router);
                Assert.Equal(crash.Broker.Digest, anchored.Digest);
                Assert.Equal(aUse, Assert.Single(anchored.Record.Uses, use => use.Kind == ServingBrokerUseKind.Application));
                Assert.True(anchored.Record.Close is { Conclusive: false });
                Assert.Equal(first.Seed.Checkpoint, HostEffectCheckpoint.ReadInstalledCommitment(first.Seed.CheckpointPath));
                Assert.Equal(first.Seed.OperationHead, first.Operation.Read(first.Seed.Scope.Reservation));
                first.Initial.RequireKernelWitness(BackendUid);
                Assert.Equal(0, first.Daemon.MutationAttempts);
                Assert.False(File.Exists(first.Release));
                Assert.Empty(File.ReadAllLines(first.ReceiptsB));
                Assert.Single(File.ReadAllLines(first.ReceiptsA));
                Assert.False(firstPayload.Task.IsCompleted);
                await File.WriteAllLinesAsync(Path.Combine(artifacts, "manager-crash-cut.proof"),
                [
                    "router " + router.Identity(0), "killed_manager " + crash.KilledIdentity,
                    "reopened_manager " + crash.Restarted.Identity(0), "independent_manager " + secondManager.Identity(0),
                    FormattableString.Invariant($"held={ticketA} queued={ticketB} independent={independentTicket} terminal_seq={independentCutoff}"),
                    FormattableString.Invariant($"use={aUse.Id} operation={crash.Application.Offer.Operation} activation={crash.Activation.Offer.Operation} broker_revision={anchored.Record.Revision}"),
                    "incumbent " + Assert.Single(File.ReadAllLines(first.ReceiptsA)),
                    "independent " + Assert.Single(File.ReadAllLines(second.ReceiptsA)),
                    "incumbent_posts=1 successor_posts=0 cutoff=unconfirmed daemon_effects=0 exact_replay=known changed_body=refused",
                ], ct);
                await streamLifetime.CancelAsync();
                await streamed.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                return;
            }

            await File.WriteAllBytesAsync(first.Release, [], ct);
            try
            {
                if (await Task.WhenAny(firstPayload.Task, streamed).WaitAsync(ct) == streamed) await streamed;
            }
            catch (Exception error)
            {
                var evidence = await DescribeStockTransitionAsync(http, ticketB, first.Seed, first.Operation, first.Journal,
                    first.ReadBroker, first.Daemon);
                throw new Xunit.Sdk.XunitException($"The original standalone successor failed ({error.GetType().Name}). {evidence}");
            }
            Assert.Equal(StockExpectedEffects, first.Daemon.Effects);
            var finalBackend = Assert.IsType<StockBackend>(first.Daemon.Successor);
            var successorBroker = await ReadStockBrokerAsync(first, record => HasIssuedUse(record, ticketB),
                "anchored successor application use", ct, firstManager, router);
            var bUse = RequireIssuedApplication(successorBroker.Record, ticketB, first.B.Target, bodyB, finalBackend.Identity);
            ValidateReceipt(first.ReceiptsB, bodyB, finalBackend, bUse);
            await File.WriteAllBytesAsync(first.ReleaseSuccessor, [], ct);
            await streamed.WaitAsync(ct);
            var cutoff = await AssertRequestDispositionsAsync(http, ticketA, ticketB, ct, incumbentTerminal);

            var splitHead = await ReadStockBrokerAsync(first, record => FindDispatch(record, ticketB) is
                { Delivery: ManagerDelivery.Delivered, Retirement: ManagerRetirement.Retired, IsSettled: true },
                "anchored successor delivery and physical retirement", ct, firstManager, router);
            var completed = Assert.IsType<ManagerDisposition>(FindDispatch(splitHead.Record, ticketB));
            if (terminalCut is not null)
                Assert.Equal(ManagerRetirement.Retired, FindDispatch(splitHead.Record, ticketA)?.Retirement);
            var activation = Assert.Single(splitHead.Record.ManagerOperations!.Records, state =>
                state.Offer.Kind == ManagerOfferKind.Activate && state.Effect == ManagerEffect.Ready).Offer;
            Assert.Equal(ticketB, activation.Ticket);
            RequireFullHostBudget(activation, 600_000);
            RequireFullHostBudget(completed.Offer, 600_000);
            Assert.NotEqual(activation.Operation, completed.Offer.Operation);
            Assert.True(activation.HostDeadline!.IssuedAt <= completed.Offer.HostDeadline!.IssuedAt);
            Assert.Equal(bUse.ExchangeId, completed.Offer.Operation);
            Assert.Equal(bUse.Invocation?.Id, completed.Offer.Operation);

            var firstIdentity = firstManager.Identity(0);
            await firstManager.StopAsync();
            File.Delete(first.TerminalSocket);
            await using var restarted = StartManager(first);
            await WaitForManagerAsync(firstControl, restarted, first, accepts: false, ct);
            Assert.Equal(new ManagerOfferReply(ManagerReplyKind.Known, completed), await firstControl.ReconcileAsync(completed.Offer, ct));
            var reopened = await ReadStockBrokerAsync(first, static _ => true, "stable restarted successor broker", ct, restarted, router);
            Assert.Equal(splitHead.Digest, reopened.Digest);
            Assert.Single(File.ReadAllLines(first.ReceiptsB));
            Assert.Equal(StockExpectedEffects, first.Daemon.Effects);
            await File.WriteAllLinesAsync(Path.Combine(artifacts, terminalCut is null ? "manager-roles.proof" : $"terminal-{terminalCut}.proof"),
            [
                "router " + router.Identity(0), "manager_a " + firstIdentity,
                "manager_b " + secondManager.Identity(0), "reopened_a " + restarted.Identity(0),
                FormattableString.Invariant($"incumbent={ticketA} successor={ticketB} independent={independentTicket} terminal_seq={cutoff} independent_terminal_seq={independentCutoff}"),
                "initial " + Assert.Single(File.ReadAllLines(first.ReceiptsA)),
                "successor " + Assert.Single(File.ReadAllLines(first.ReceiptsB)),
                "independent " + Assert.Single(File.ReadAllLines(second.ReceiptsA)),
                "effects_a=" + string.Join(',', first.Daemon.Effects) + " effects_b=0 disposition=delivered_and_retired replay=0",
                heldEvidence ?? "mode=controlled",
                "activation " + DescribeHostBudget(activation) + " ready=true",
                "successor_dispatch " + DescribeHostBudget(completed.Offer) + " first_output=true physical_retirement=true",
                "independent_dispatch " + DescribeHostBudget(independentOffer) + " physical_retirement=true",
            ], ct);

            async Task<StockManagerCrashCut> RestartWithUnconfirmedUseAsync()
            {
                var committed = await ReadStockBrokerAsync(first, record => FindDispatch(record, ticketA) is
                        { Delivery: ManagerDelivery.Delivered, Retirement: ManagerRetirement.Pending } && HasIssuedUse(record, ticketA),
                    "accepted incumbent delivery with physical use still pending", ct, firstManager, router);
                var window = Assert.IsType<ManagerOperationWindow>(committed.Record.ManagerOperations);
                var application = Assert.Single(window.Records, record => record.Offer.Ticket == ticketA);
                var activation = Assert.Single(window.Records, record => record.Offer.Ticket == ticketB);
                Assert.Equal(aUse, RequireIssuedApplication(committed.Record, ticketA, first.A.Target, bodyA, first.Initial.Identity));
                Assert.Equal(ManagerDelivery.Delivered, application.Delivery);
                Assert.False(application.IsSettled);
                Assert.Equal(ManagerRetirement.Pending, application.Retirement);
                Assert.Equal(ManagerOfferKind.Activate, activation.Offer.Kind);
                Assert.Equal(ManagerEffect.Possible, activation.Effect);
                Assert.True(committed.Record.Close is { Conclusive: false });
                first.Initial.RequireKernelWitness(BackendUid);
                var identity = firstManager.Identity(0);
                await firstManager.StopAsync();
                File.Delete(first.TerminalSocket);
                var restartedManager = StartManager(first);
                try
                {
                    await WaitForManagerAsync(firstControl, restartedManager, first, accepts: false, ct);
                    var expected = new ManagerOfferReply(ManagerReplyKind.Known, application);
                    Assert.Equal(expected, await firstControl.ReconcileAsync(application.Offer, ct));
                    var changedBody = StockBody(first.A, "held-replayed");
                    Assert.Equal(bodyA.Length, changedBody.Length);
                    Assert.Equal(new ManagerOfferReply(ManagerReplyKind.Refused), await ManagerDispatchWireFixture.OfferAsync(
                        firstPeer.Endpoint, firstPeer.ManagerLeafSha256, routerKey.Certificate, application.Offer, changedBody, ct));
                    Assert.Equal(expected, await ManagerDispatchWireFixture.OfferAsync(
                        firstPeer.Endpoint, firstPeer.ManagerLeafSha256, routerKey.Certificate, application.Offer, bodyA, ct));
                    Assert.Equal(new ManagerOfferReply(ManagerReplyKind.Known, activation),
                        await firstControl.OfferActivationAsync(activation.Offer, ct));
                    var crashReadback = await ReadStockBrokerAsync(first, static _ => true, "stable reopened cutoff broker", ct,
                        restartedManager, router);
                    Assert.Equal(committed.Digest, crashReadback.Digest);
                    return new(committed, application, activation, identity, restartedManager);
                }
                catch
                {
                    await restartedManager.DisposeAsync();
                    throw;
                }
            }
        }

        StockChild StartManager(StockInstalledHost host) => StockChild.Activate(0, [host.TerminalSocket], binary,
            "serve", "--commissioned", host.Authority);

        AuthenticatedRemoteHostClient OpenControl(RemoteManagerEndpoint peer) =>
            new(peer.Endpoint, peer.ManagerLeafSha256, peer.Authority, routerKey.Certificate);
    }

    private static void RequireFullHostBudget(ManagerOffer offer, int milliseconds)
    {
        var policy = Assert.IsType<ManagedOperationDeadline>(offer.HostDeadline);
        Assert.Equal(milliseconds, policy.TimeoutMs);
        Assert.Equal(policy.IssuedAt.AddMilliseconds(milliseconds), offer.Deadline);
    }

    private static string DescribeHostBudget(ManagerOffer offer) => FormattableString.Invariant(
        $"operation={offer.Operation:N} issued_at={offer.HostDeadline?.IssuedAt:O} deadline={offer.Deadline:O} host_timeout_ms={offer.HostDeadline?.TimeoutMs}");

    private sealed record StockManagerCrashCut(ServingBrokerSnapshot Broker, ManagerDisposition Application,
        ManagerDisposition Activation, string KilledIdentity, StockChild Restarted);

    private static ManagerDisposition? FindDispatch(ServingBrokerRecord record, string ticket) =>
        record.ManagerOperations?.Records.SingleOrDefault(state => state.Offer.Ticket == ticket && state.Offer.Kind == ManagerOfferKind.Dispatch);

    private static bool IsIssuedApplication(ServingBrokerUse use) =>
        use is { Kind: ServingBrokerUseKind.Application, Phase: ServingBrokerUsePhase.Issued, Accepted: not null };

    private static bool HasIssuedUse(ServingBrokerRecord record, string ticket) => FindDispatch(record, ticket) is { Offer.Operation: var operation } &&
        record.Uses.Any(use => IsIssuedApplication(use) && use.ExchangeId == operation && use.Invocation?.Id == operation);

    private static ServingBrokerUse RequireIssuedApplication(ServingBrokerRecord record, string ticket,
        VerifiedDispatchTarget expectedRecipe, ReadOnlySpan<byte> body, StockBackendIdentity backend)
    {
        var offer = Assert.IsType<ManagerDisposition>(FindDispatch(record, ticket)).Offer;
        Assert.Equal(expectedRecipe, offer.Recipe);
        Assert.Equal(body.Length, offer.BodyLength);
        Assert.Equal(Convert.ToHexString(SHA256.HashData(body)), offer.BodyDigest);
        var use = Assert.Single(record.Uses, IsIssuedApplication);
        var invocation = Assert.IsType<VerifiedInstanceInvocation>(use.Invocation);
        Assert.Equal(offer.Operation, use.ExchangeId);
        Assert.Equal(offer.Operation, invocation.Id);
        Assert.Equal(record.Binding.Route, use.Route);
        Assert.Equal(use.Route, invocation.Route);
        Assert.Equal(use.Route, offer.Route);
        Assert.Null(use.Terminal);

        var accepted = Assert.IsType<ServingHostAcceptedSocket>(use.Accepted);
        Assert.NotEqual(0UL, accepted.AcceptedInode);
        Assert.True(accepted.AcceptedCookie is > 0 and < ulong.MaxValue);
        Assert.Single(record.Uses, candidate => candidate.Accepted?.AcceptedCookie == accepted.AcceptedCookie);
        Assert.Equal(use.Id, accepted.Request.UseId);
        Assert.Equal(use.Kind, accepted.Request.Kind);
        Assert.Equal(invocation, accepted.Request.Invocation);
        var exclusion = StockExclusion(record.Binding, backend);
        Assert.True(exclusion.IsValid());
        Assert.Equal(exclusion.Binding, accepted.Request.Binding);
        Assert.Equal(exclusion.Digest, accepted.ExclusionDigest);
        Assert.True(exclusion.Binds(accepted.Request));
        return use;
    }

    private static ServingHostExclusion StockExclusion(ServingBrokerBinding binding, StockBackendIdentity backend) =>
        new(ServingBrokerIssuer.ServingIdentity(binding), backend.Namespace, backend.Handler, backend.Worker, backend.Listener.Bound,
            backend.Listener, binding.Applied.State.Revision, binding.Route.ServingIncarnation);

    private static async Task<ServingBrokerSnapshot> ReadStockBrokerAsync(StockInstalledHost host,
        Func<ServingBrokerRecord, bool> matches, string step, CancellationToken ct, params StockChild[] processes)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(8));
        ServingBrokerSnapshot? snapshot = null;
        try
        {
            await WaitAsync(() => (snapshot = host.ReadBroker()) is { } current && current.Record.Scope == host.Seed.Scope.Reservation &&
                current.Record.ManagerOperations?.Authority == host.Manager?.Authority && matches(current.Record), step, deadline.Token, processes);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new Xunit.Sdk.XunitException($"No anchored evidence was read for {step}.");
        }
        return Assert.IsType<ServingBrokerSnapshot>(snapshot);
    }

    private static async Task<ManagerRouteInventory> WaitForManagerAsync(AuthenticatedRemoteHostClient control, StockChild manager,
        StockInstalledHost host, bool accepts, CancellationToken ct)
    {
        while (true)
        {
            try { await manager.RequireRunningAsync("authenticated manager readiness"); }
            catch (InvalidOperationException error)
            {
                var broker = ReadStockDiagnostic(() => host.ReadBroker()?.Record is { } record
                    ? FormattableString.Invariant($"revision={record.Revision}/open={record.Open}/manager_bound={record.ManagerOperations is not null}/probes={record.Uses.Count(use => use.Phase == ServingBrokerUsePhase.ProbeCompleted)}")
                    : null);
                var checkpoint = ReadStockDiagnostic(() => HostEffectCheckpoint.ReadInstalledState(host.Seed.CheckpointPath).Phase.ToString());
                throw new Xunit.Sdk.XunitException($"The manager exited before authenticated readiness. expected_accepting={accepts} checkpoint={checkpoint} broker={broker} {error.Message}");
            }
            if (await control.ReadInventoryAsync(ct) is { } inventory && inventory.AcceptingOperations == accepts &&
                (inventory.Route is not null) == accepts) return inventory;
            await Task.Delay(30, ct);
        }
    }

    private static RemoteManagerEndpoint Peer(StockInstalledHost host, StockPeerKey key, params CheckedEnrolledTarget[] targets)
    {
        var manager = Assert.IsType<ManagerServingSettings>(host.Manager);
        return new(manager.Authority, new UriBuilder("https", manager.BindAddress, manager.Port).Uri, key.Pin,
            [.. targets.Select(target => target.Target)], manager.AdoptionSignerSha256);
    }

    private static string RouterToml(IEnumerable<(CheckedEnrolledTarget Target, ServingBackendProfile Profile)> targets)
    {
        var toml = new StringBuilder("auto_switch = true\n");
        foreach (var (target, profile) in targets) Append(target, profile);
        toml.AppendLine("""
            [engine.fixture]
            kind = "openai-compatible"
            endpoint = "http://127.0.0.1:18123/v1"
            remote = true
            models_endpoint = "/v1/models"

            [engine.fixture.catalog."fixture-model"]
            """);
        return toml.ToString();

        void Append(CheckedEnrolledTarget target, ServingBackendProfile profile)
        {
            var path = $"engine.{target.Key.Engine}.catalog.\"{target.Key.Model}\"";
            toml.AppendLine(CultureInfo.InvariantCulture, $"[engine.{target.Key.Engine}]");
            toml.AppendLine(CultureInfo.InvariantCulture, $"kind = \"openai-compatible\"\nendpoint = \"{target.Endpoint.AbsoluteUri}\"\nlifecycle_owner = \"external\"");
            toml.AppendLine(CultureInfo.InvariantCulture, $"[{path}]\ndefault_profile = \"{profile.Profile}\"");
            toml.AppendLine(CultureInfo.InvariantCulture, $"[[{path}.serving]]\nname = \"{profile.Profile}\"");
            toml.AppendLine(CultureInfo.InvariantCulture, $"max_context = {profile.Context}\nmax_slots = {profile.Slots}");
        }
    }
}
