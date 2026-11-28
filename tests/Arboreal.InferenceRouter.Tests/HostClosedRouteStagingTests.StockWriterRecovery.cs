using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text.Json;
using Arboreal.InferenceRouter.Lifecycle;
using Arboreal.InferenceRouter.Server;
using Head = Arboreal.InferenceRouter.OperationHead;

namespace Arboreal.InferenceRouter.Tests;

public sealed partial class HostClosedRouteStagingTests
{
    [StockProcessTheory(Timeout = 165_000)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StockProcessRecoversProtectedWriterWithoutReplayingOriginalTickets(bool originalsForwarded)
    {
        Assert.Equal(0U, HeadReadV1Tests.EffectiveUid());
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(145));
        var ct = deadline.Token;
        var artifacts = StockProcessBinaries();
        var executable = Path.Combine(artifacts, "air");
        var writerFence = HostReservation.ProvisionEnrolled(StockPath("recovery-writer.reservation"), new("fixture-recovery-writer", 1));
        using var routerKey = new StockPeerKey("recovery-router");
        using var firstKey = new StockPeerKey("recovery-manager-a");
        using var secondKey = new StockPeerKey("recovery-manager-b");
        using var firstProof = new StockPeerKey("recovery-adoption-a");
        using var secondProof = new StockPeerKey("recovery-adoption-b");
        using var secondary = new HostClosedRouteStagingTests();
        var managerPorts = IngressPorts(2);
        var firstRole = new StockManagerRole(Guid.NewGuid(), writerFence.Identity, managerPorts[0], routerKey.Pin, firstKey, firstProof);
        var secondRole = new StockManagerRole(Guid.NewGuid(), writerFence.Identity, managerPorts[1], routerKey.Pin, secondKey, secondProof);
        await WithStockHostAsync(artifacts, alternate: false, firstRole, first =>
            secondary.WithStockHostAsync(artifacts, alternate: true, secondRole, second =>
                WithStockWriterHeadAsync(writerFence, (recovery, journal, head) =>
                    ExerciseAsync(first, second, recovery, journal, head), ct), ct, initialModel: QwenPairModel), ct);

        async Task ExerciseAsync(StockInstalledHost first, StockInstalledHost second, ProtectedWriterRecovery recovery,
            Func<WriterJournalSnapshot?> journal, StockChild head)
        {
            var firstPeer = Peer(first, firstKey, first.A);
            var secondPeer = Peer(second, secondKey, second.A);
            Assert.Equal(DeepSeekPairModel, first.A.Key.Model);
            Assert.Equal(QwenPairModel, second.A.Key.Model);
            Assert.NotEqual(firstPeer.Authority.Domain, secondPeer.Authority.Domain);
            Assert.DoesNotContain(secondPeer.Recipes, recipe => recipe.Model == first.A.Key.Model);
            Assert.DoesNotContain(firstPeer.Recipes, recipe => recipe.Model == second.A.Key.Model);
            await using var firstManager = StockChild.Activate(0, [first.TerminalSocket], executable, "serve", "--commissioned", first.Authority);
            await using var secondManager = StockChild.Activate(0, [second.TerminalSocket], executable, "serve", "--commissioned", second.Authority);
            using var firstControl = new AuthenticatedRemoteHostClient(firstPeer.Endpoint, firstPeer.ManagerLeafSha256,
                firstPeer.Authority, routerKey.Certificate);
            using var secondControl = new AuthenticatedRemoteHostClient(secondPeer.Endpoint, secondPeer.ManagerLeafSha256,
                secondPeer.Authority, routerKey.Certificate);
            await WaitForManagerAsync(firstControl, firstManager, first, accepts: true, ct);
            await WaitForManagerAsync(secondControl, secondManager, second, accepts: true, ct);
            var managerIdentities = new[] { firstManager.Identity(0), secondManager.Identity(0) };
            var backends = new[] { first.Initial.Identity, second.Initial.Identity };
            var firstProfile = first.Seed.ProfileFor(first.A);
            var secondProfile = second.Seed.ProfileFor(second.A);
            var routerConfig = IngressRouterToml([(first.A.Target.Engine, first.A.Target.Endpoint, first.A.Key.Model, firstProfile),
                (second.A.Target.Engine, second.A.Target.Endpoint, second.A.Key.Model, secondProfile)]);
            await WithStockIngressAsync(executable, writerFence, routerConfig,
                [IngressDestination(first.A.Target.Engine, first.A.Target.Endpoint), IngressDestination(second.A.Target.Engine, second.A.Target.Endpoint)],
                [firstPeer, secondPeer], routerKey, ExerciseIngressAsync, ct, recovery);

            async Task ExerciseIngressAsync(HttpClient direct, HttpClient forwarded, IngressCaller caller, IngressCaller other,
                IngressCutLink link, IngressRoles roles)
            {
                var original = originalsForwarded ? forwarded : direct;
                var heldBody = StockBody(first.A, "hold-inference-response", stream: true);
                // The fixture profile has more than one real serving slot. Both originals
                // use the same named thread's one-slot cap. The independent model does not.
                const string sharedThread = "held-recovery-thread";
                using var held = await IngressSendAsync(original, HttpMethod.Post, "/v1/chat/completions", caller, ct, heldBody,
                    firstProfile.Profile, sharedThread);
                await RequireRecoveryOkAsync(held, "original held request", ct);
                var heldId = Assert.Single(held.Headers.GetValues(ProtectedIngressProtocol.Ticket));
                var issued = await ReadStockBrokerAsync(first, record => HasIssuedUse(record, heldId),
                    "the original writer's exact held application", ct, firstManager, roles.Writer, head);
                var use = RequireIssuedApplication(issued.Record, heldId, first.A.Target, heldBody, first.Initial.Identity);
                await WaitAsync(() => File.ReadLines(first.ReceiptsA).Any(), "the held request's backend socket receipt",
                    ct, firstManager, roles.Writer, head);
                ValidateReceipt(first.ReceiptsA, heldBody, first.Initial, use);
                var offer = Assert.IsType<ManagerDisposition>(FindDispatch(issued.Record, heldId)).Offer;
                Assert.True(offer.RetainProofUntilAdopted);
                await WaitAsync(() => journal()?.Tickets.Single(row => row.Id == heldId).Dispatch?.Offer == offer,
                    "the original writer's exact possible-send record", ct, roles.Writer, head);

                var queuedBody = StockBody(first.A, "never-replayed", stream: true);
                using var queued = await IngressSendAsync(original, HttpMethod.Post, "/v1/chat/completions", caller, ct, queuedBody,
                    firstProfile.Profile, sharedThread);
                await RequireRecoveryOkAsync(queued, "original queued request", ct);
                var queuedId = Assert.Single(queued.Headers.GetValues(ProtectedIngressProtocol.Ticket));
                var queuedRead = await ReadTicketAsync(direct, caller, queuedId, ct);
                Assert.Equal("Queued", queuedRead.Status.State);
                Assert.Equal(sharedThread, queuedRead.Status.ThreadId);
                using (var adviceDeadline = CancellationTokenSource.CreateLinkedTokenSource(ct))
                {
                    adviceDeadline.CancelAfter(TimeSpan.FromSeconds(5));
                    while (queuedRead.Advice is null)
                    {
                        await Task.Delay(TimeSpan.FromMilliseconds(20), adviceDeadline.Token);
                        queuedRead = await ReadTicketAsync(direct, caller, queuedId, adviceDeadline.Token);
                    }
                }
                Assert.Equal("Queued", queuedRead.Status.State);
                var advice = Assert.IsType<QueueDispatchObservation>(queuedRead.Status.QueueDispatch);
                Assert.Equal("thread_concurrency_limit", advice.Reason);
                Assert.Equal(sharedThread, advice.Scope);
                var candidate = Assert.Single(advice.Alternatives);
                Assert.Equal(first.A.Target.Engine, candidate.Engine);
                Assert.Equal("not_evaluated", candidate.State);
                var mirrored = await ReadTicketAsync(forwarded, caller, queuedId, ct);
                Assert.Equal("Queued", mirrored.Status.State);
                Assert.Equal(queuedRead.Advice, mirrored.Advice);
                Assert.Equal(caller.Enrollment.Owner, other.Enrollment.Owner);
                Assert.NotEqual(caller.Group, other.Group);
                foreach (var ingress in new[] { direct, forwarded })
                {
                    using var sameOwnerStatus = await IngressSendAsync(ingress, HttpMethod.Get, "/admin/status", other, ct);
                    Assert.Equal(HttpStatusCode.OK, sameOwnerStatus.StatusCode);
                    using var hiddenQueued = await IngressSendAsync(ingress, HttpMethod.Get, "/admin/tickets/" + queuedId, other, ct);
                    Assert.Equal(HttpStatusCode.NotFound, hiddenQueued.StatusCode);
                }
                await WaitAsync(() => journal()?.Tickets.Single(row => row.Id == queuedId) is
                    { SelectedEvent: null, Activation: null, Dispatch: null, Terminal: null },
                    "the accepted original behind the held thread with no possible effect", ct, roles.Writer, head);

                var completedBody = StockBody(second.A, "terminal-before-writer-loss", stream: true);
                using var completed = await IngressSendAsync(original, HttpMethod.Post, "/v1/chat/completions", caller, ct, completedBody, secondProfile.Profile);
                await RequireRecoveryOkAsync(completed, "independent original before writer loss", ct);
                var completedId = Assert.Single(completed.Headers.GetValues(ProtectedIngressProtocol.Ticket));
                await ValidateStockStreamAsync(completed, second.A.Key.Model, new(), ct);
                var before = await ReadIngressEventsAsync(direct, caller, completedId, ct);
                var committedTerminal = Assert.Single(before, row => row.Ticket == completedId && row.Kind == "request.completed");
                var queuedEnqueue = Assert.Single(before, row => row.Ticket == queuedId);
                Assert.Equal("request.enqueued", queuedEnqueue.Kind);
                await WaitAsync(() => journal()?.Tickets.Single(row => row.Id == completedId).Terminal?.Event == committedTerminal.Sequence,
                    "the original writer's committed logical terminal", ct, roles.Writer, head);
                ValidateReceipt(second.ReceiptsA, completedBody, second.Initial);
                Assert.False(File.Exists(first.Release));
                await ReadStockBrokerAsync(first, StillHeld,
                    "the exact first socket still held after independent completion", ct, firstManager, roles.Writer, head);
                Assert.Single(File.ReadAllLines(first.ReceiptsA));

                var savedCursor = before[^1].Sequence;
                Assert.True(savedCursor > queuedEnqueue.Sequence);
                var oldWriter = roles.Writer.Identity(0);
                var oldForwarder = roles.Forwarder.Identity(0);
                await roles.Writer.StopAsync();
                Assert.NotEqual(0, await roles.Writer.WaitForExitAsync(ct));
                var staleRoot = IngressDirectory("recovery-stale-writer");
                await WriterAssetsAsync(staleRoot, roles.WriterSettings, routerConfig, roles.WriterKey, routerKey, ct);
                await using (var stale = StockChild.Start(executable, "serve", "--ingress-writer", staleRoot))
                    Assert.Equal(1, await stale.WaitForExitAsync(ct));

                var next = recovery with { Epoch = recovery.Epoch + 1,
                    IngressIdentity = ProtectedWriterRecovery.IdentityFor(writerFence.Identity, recovery.Epoch + 1) };
                var nextRoot = IngressDirectory("recovery-next-writer");
                await WriterAssetsAsync(nextRoot, roles.WriterSettings with { Recovery = next }, routerConfig, roles.WriterKey, routerKey, ct);
                await using var replacement = StockChild.Start(executable, "serve", "--ingress-writer", nextRoot);
                await WaitForRouterAsync(direct, replacement, ct);
                Assert.NotEqual(oldWriter, replacement.Identity(0));
                Assert.Equal(oldForwarder, roles.Forwarder.Identity(0));
                Assert.Equal(managerIdentities, new[] { firstManager.Identity(0), secondManager.Identity(0) });
                Assert.Equal(backends, new[] { first.Initial.Identity, second.Initial.Identity });
                using var staleCall = await IngressSendAsync(forwarded, HttpMethod.Post, "/v1/chat/completions", caller, ct, completedBody, secondProfile.Profile);
                Assert.Equal(HttpStatusCode.Forbidden, staleCall.StatusCode);
                Assert.False(staleCall.Headers.Contains(ProtectedIngressProtocol.Ticket));
                Assert.False(File.Exists(first.Release));
                Assert.Single(File.ReadAllLines(first.ReceiptsA));
                Assert.Single(File.ReadAllLines(second.ReceiptsA));

                var unresolved = await TicketAsync(direct, caller, heldId);
                Assert.Equal("writer_outcome_indeterminate", unresolved.ErrorCode);
                Assert.Equal("pending", unresolved.WriterPhysicalState);
                var cancelled = await TicketAsync(direct, caller, queuedId);
                Assert.Equal("Cancelled", cancelled.State);
                Assert.Null(cancelled.QueueDispatch);
                Assert.Equal("Completed", (await TicketAsync(direct, caller, completedId)).State);
                using var hidden = await IngressSendAsync(direct, HttpMethod.Get, "/admin/tickets/" + heldId, other, ct);
                Assert.Equal(HttpStatusCode.NotFound, hidden.StatusCode);
                using var hiddenCancel = await IngressSendAsync(direct, HttpMethod.Delete, "/admin/tickets/" + heldId, other, ct);
                Assert.Equal(HttpStatusCode.NotFound, hiddenCancel.StatusCode);
                using var cancel = await IngressSendAsync(direct, HttpMethod.Delete, "/admin/tickets/" + heldId, caller, ct);
                Assert.Equal(HttpStatusCode.NoContent, cancel.StatusCode);

                var freshBody = StockBody(first.A, "new-after-recovery", stream: true);
                using var replacementA = await IngressSendAsync(direct, HttpMethod.Post, "/v1/chat/completions", caller, ct,
                    freshBody, firstProfile.Profile);
                await RequireRecoveryOkAsync(replacementA, "fresh request on unresolved manager", ct);
                var freshA = Assert.Single(replacementA.Headers.GetValues(ProtectedIngressProtocol.Ticket));
                Assert.Equal("Queued", (await TicketAsync(direct, caller, freshA)).State);
                var independentBody = StockBody(second.A, "independent-before-release");
                using var independent = await IngressSendAsync(direct, HttpMethod.Post, "/v1/chat/completions", caller, ct,
                    independentBody, secondProfile.Profile);
                await RequireRecoveryOkAsync(independent, "independent request before old use release", ct);
                await ValidateStockBufferedAsync(independent, second.A.Key.Model, ct);
                var independentId = Assert.Single(independent.Headers.GetValues(ProtectedIngressProtocol.Ticket));
                Assert.False(File.Exists(first.Release));
                Assert.Single(File.ReadAllLines(first.ReceiptsA));
                var independentReceipts = File.ReadAllLines(second.ReceiptsA);
                Assert.Equal(2, independentReceipts.Length);
                ValidateReceiptLine(independentReceipts[^1], independentBody, second.Initial, expected: null);
                await ReadStockBrokerAsync(first, record => StillHeld(record) &&
                    journal()?.Tickets.Single(row => row.Id == heldId).Dispatch is { Proof: null },
                    "the exact first socket still held after independent recovery traffic", ct, replacement, firstManager, head);

                await File.WriteAllBytesAsync(first.Release, [], ct);
                await ValidateStockStreamAsync(replacementA, first.A.Key.Model, new(), ct);
                await WaitAsync(() => journal()?.Tickets.Single(row => row.Id == heldId).Dispatch is
                    { Proof: { Retirement: ManagerRetirement.Retired }, Acknowledged: true }, "the writer's durable exact retirement adoption",
                    ct, replacement, firstManager, head);
                var retired = await TicketAsync(direct, caller, heldId);
                Assert.Equal("writer_outcome_indeterminate", retired.ErrorCode);
                Assert.Equal("retired", retired.WriterPhysicalState);
                Assert.Empty(first.Daemon.Effects);
                Assert.Empty(second.Daemon.Effects);

                await roles.Forwarder.StopAsync();
                var nextForwarderRoot = IngressDirectory("recovery-renewed-forwarder");
                var newForwarderPort = IngressPorts(1)[0];
                var reboundForwarder = roles.ForwarderSettings with
                {
                    Ingress = roles.ForwarderSettings.Ingress with { Port = newForwarderPort },
                    WriterIngressIdentity = next.IngressIdentity,
                };
                await ForwarderAssetsAsync(nextForwarderRoot, reboundForwarder, roles.ForwarderKey, ct);
                await using var renewed = StockChild.Start(executable, "serve", "--ingress-forwarder", nextForwarderRoot);
                using var renewedHttp = IngressClient(roles.ForwarderKey.Pin, newForwarderPort);
                await WaitForRouterAsync(renewedHttp, renewed, ct);
                Assert.Equal(retired, await TicketAsync(renewedHttp, caller, heldId));
                var sentinelBody = StockBody(second.A, "renewed-ingress");
                using var sentinel = await IngressSendAsync(renewedHttp, HttpMethod.Post, "/v1/chat/completions", caller, ct,
                    sentinelBody, secondProfile.Profile);
                await RequireRecoveryOkAsync(sentinel, "renewed forwarded ingress", ct);
                await ValidateStockBufferedAsync(sentinel, second.A.Key.Model, ct);
                var sentinelId = Assert.Single(sentinel.Headers.GetValues(ProtectedIngressProtocol.Ticket));
                var after = await ReadIngressEventsAsync(renewedHttp, caller, sentinelId, ct);
                RequireIngressTicket(after, heldId, "request.failed", 1);
                RequireIngressTicket(after, queuedId, "request.cancelled", 0);
                RequireIngressTicket(after, completedId, "request.completed", 1);
                RequireIngressTicket(after, independentId, "request.completed", 1);
                RequireIngressTicket(after, freshA, "request.completed", 1);
                Assert.Contains(committedTerminal, after);
                Assert.Contains(queuedEnqueue, after);
                Assert.DoesNotContain(after, row => row.Kind == "request.waiting");
                Assert.Equal(after.Length, after.Select(row => row.Sequence).Distinct().Count());
                var resumed = await ReadIngressEventsAsync(renewedHttp, caller,
                    row => row.Ticket == sentinelId && row.Kind == "request.completed", savedCursor, ct);
                Assert.Equal(after.Where(row => row.Sequence > savedCursor).ToArray(), resumed);
                Assert.Single(resumed, row => row.Ticket == queuedId && row.Kind == "request.cancelled");

                var firstReceipts = File.ReadAllLines(first.ReceiptsA);
                var secondReceipts = File.ReadAllLines(second.ReceiptsA);
                Assert.Equal(2, firstReceipts.Length);
                Assert.Equal(3, secondReceipts.Length);
                Assert.Empty(File.ReadAllLines(first.ReceiptsB));
                Assert.Empty(File.ReadAllLines(second.ReceiptsB));
                ValidateReceiptLine(firstReceipts[0], heldBody, first.Initial, use);
                ValidateReceiptLine(firstReceipts[1], freshBody, first.Initial, expected: null);
                ValidateReceiptLine(secondReceipts[^1], sentinelBody, second.Initial, expected: null);
                var blockedDigest = Convert.ToHexStringLower(SHA256.HashData(queuedBody));
                foreach (var line in firstReceipts.Concat(secondReceipts))
                {
                    using var post = JsonDocument.Parse(line);
                    Assert.NotEqual(blockedDigest, post.RootElement.GetProperty("sha256").GetString());
                }
                await File.WriteAllLinesAsync(Path.Combine(artifacts, originalsForwarded ? "writer-restart-forwarded.proof" : "writer-restart-direct.proof"),
                    ["old " + oldWriter, "reopened " + replacement.Identity(0), "previous forwarder " + oldForwarder,
                        "renewed forwarder " + renewed.Identity(0), .. managerIdentities, "held=" + heldId, "queued=" + queuedId,
                        "completed=" + completedId, "independent=" + independentId, "original posts=1 queued posts=0",
                        FormattableString.Invariant($"original logical terminal sequence={committedTerminal.Sequence}"),
                        FormattableString.Invariant($"replayed since={savedCursor} suffix={resumed.Length}"), firstReceipts[0]], ct);

                bool StillHeld(ServingBrokerRecord record) =>
                    FindDispatch(record, heldId) is { Retirement: ManagerRetirement.Pending } disposition && disposition.Offer == offer &&
                    record.Uses.Any(current => current.Id == use.Id && IsIssuedApplication(current) && current.Terminal is null);
            }

            async Task<TicketSnapshot> TicketAsync(HttpClient ingress, IngressCaller caller, string id) =>
                (await ReadTicketAsync(ingress, caller, id, ct)).Status;

            static async Task<(TicketSnapshot Status, string? Advice)> ReadTicketAsync(
                HttpClient ingress, IngressCaller caller, string id, CancellationToken ct)
            {
                using var result = await IngressSendAsync(ingress, HttpMethod.Get, "/admin/tickets/" + id, caller, ct);
                Assert.Equal(HttpStatusCode.OK, result.StatusCode);
                using var json = JsonDocument.Parse(await result.Content.ReadAsByteArrayAsync(ct));
                var root = json.RootElement;
                Assert.Equal(id, root.GetProperty("Id").GetString());
                return (Assert.IsType<TicketSnapshot>(root.Deserialize(AirServerJson.AirServerContext.Default.TicketSnapshot)),
                    root.TryGetProperty("QueueDispatch", out var advice) ? advice.GetRawText() : null);
            }
        }
    }

    private static async Task RequireRecoveryOkAsync(HttpResponseMessage response, string phase, CancellationToken ct)
    {
        if (response.StatusCode == HttpStatusCode.OK) return;
        var code = "unknown";
        try
        {
            using var body = await response.Content.ReadAsStreamAsync(ct);
            var bytes = new byte[1024];
            var length = await body.ReadAtLeastAsync(bytes, bytes.Length, throwOnEndOfStream: false, ct);
            using var json = JsonDocument.Parse(bytes.AsMemory(0, length));
            if (json.RootElement.TryGetProperty("error", out var error) &&
                error.TryGetProperty("code", out var property) && property.ValueKind == JsonValueKind.String &&
                property.GetString() is { } value && OwnedPrivatePolicy.IsIdentifier(value)) code = value;
        }
        catch (Exception error) when (error is JsonException or InvalidOperationException or IOException) { }
        throw new Xunit.Sdk.XunitException(FormattableString.Invariant($"{phase}: HTTP {(int)response.StatusCode} code={code}"));
    }

    private async Task WithStockWriterHeadAsync(HostReservationScope writer,
        Func<ProtectedWriterRecovery, Func<WriterJournalSnapshot?>, StockChild, Task> exercise, CancellationToken ct,
        StockWriterTerminalCut? terminalCut = null)
    {
        var scope = HostReservation.ProvisionEnrolled(StockPath("requests.reservation"), new("fixture-writer-requests", 1));
        Directory.CreateDirectory(scope.AuthorityDirectory);
        var genesis = WriterJournalSnapshot.Genesis(writer.Identity);
        var bytes = JsonSerializer.SerializeToUtf8Bytes(genesis, WriterJournalJson.Default.WriterJournalSnapshot);
        var expected = new ServingBrokerHead(scope, 0, Convert.ToHexString(SHA256.HashData(bytes)));
        var records = Path.Combine(scope.AuthorityDirectory, WriterRequestJournal.RecordsName);
        WriteFrame(records, genesis, WriterJournalJson.Default.WriterJournalSnapshot);
        await File.WriteAllBytesAsync(Path.Combine(scope.AuthorityDirectory, WriterRequestJournal.FenceName), [], ct);

        using var key = new StockPeerKey("writer-request-head");
        var authority = await PrepareRoleAsync("wr-head", HeadUid, key, ct, operationHead: true);
        var runtime = Directory.CreateDirectory(StockPath("wr-head-run")).FullName;
        StockSetMode(runtime, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute | UnixFileMode.GroupExecute);
        await SetStockOwnerAsync(runtime, HeadUid, ct);
        var socket = Path.Combine(runtime, Head.Program.SocketName);
        await WritePrivateAsync(authority, Head.Program.BootstrapName, JsonSerializer.SerializeToUtf8Bytes(
            new Head.OperationHeadBootstrap(1, scope, ProducerUid: 0, BrokerWriterUid: 0),
            Head.OperationHeadBootstrapJson.Default.OperationHeadBootstrap), HeadUid, ct);
        await WritePrivateAsync(authority, Head.OperationHeadStore.StateName, JsonSerializer.SerializeToUtf8Bytes(
            new OperationHeadSnapshot(1, scope, OperationHeadProtocol.Absent, null, null),
            OperationHeadJsonContext.Default.OperationHeadSnapshot), HeadUid, ct);
        await WritePrivateAsync(authority, Head.OperationHeadStore.BrokerStateName, JsonSerializer.SerializeToUtf8Bytes(
            BrokerAnchorSnapshot.FromHead(new(scope, 0, expected.Digest)), BrokerAnchorJsonContext.Default.BrokerAnchorSnapshot), HeadUid, ct);
        await WritePrivateAsync(authority, Head.OperationHeadStore.LockName, [], HeadUid, ct);
        await using var head = StockChild.StartRole(HeadUid, Path.Combine(StockProcessBinaries(), "air-operation-head"), authority, runtime);
        var anchor = OperationHeadServingBrokerAnchor.ForReader(scope, new UnixDomainSocketEndPoint(socket), key.Pin);
        await WaitAsync(() =>
        {
            try { return anchor.Read(scope) == expected; }
            catch (Exception error) when (OperationHeadTransport.IsUnavailable(error)) { return false; }
        }, "the writer request head", ct, head);
        var view = new AnchoredSnapshotFile<WriterJournalSnapshot>(scope, records, anchor,
            static () => throw new InvalidOperationException(), WriterJournalJson.Default.WriterJournalSnapshot,
            (state, revision) => state.IsValid(writer.Identity, revision), static state => state.Predecessor, readOnly: true);
        var epoch = new ProtectedWriterRecovery(scope, socket, key.Pin, 1, ProtectedWriterRecovery.IdentityFor(writer.Identity, 1));
        if (terminalCut is null)
        {
            await exercise(epoch, () => view.Read()?.Record, head);
            return;
        }
        var association = new UnixDomainSocketEndPoint(socket);
        await using var valve = new StockSocketPeer(StockPath("terminal-head-valve.sock"), (accepted, certificate, token) =>
            OperationHeadTransport.ServeAsync(accepted, requesterUid: 0, successorReaderUid: null, registrarReaderUid: null,
                brokerWriterUid: 0, brokerReaderUid: null, certificate, scope, OperationHeadProtocol.Version, OperationHeadProtocol.Timeout,
                static (_, _) => throw new InvalidOperationException("Expected a writer request head exchange."),
                (request, budget) =>
                {
                    terminalCut.Observe(request, records, budget.Token);
                    return OperationHeadTransport.ExchangeBrokerAsync(association, key.Pin, request).GetAwaiter().GetResult();
                }, token));
        await exercise(epoch with { HeadSocket = valve.CatalogPeer.SocketPath, HeadLeafSha256 = valve.CatalogPeer.LeafSha256 },
            () => view.Read()?.Record, head);
    }

    private sealed class StockWriterTerminalCut
    {
        internal string? Ticket;
        internal TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal void Observe(BrokerAnchorRequest request, string records, CancellationToken ct)
        {
            if (Volatile.Read(ref Ticket) is not { } expected || request.Next is not { } proposed || Entered.Task.IsCompleted) return;
            var slot = records + (proposed.Revision % 2 == 0 ? ".0" : ".1");
            var bytes = File.ReadAllBytes(slot).AsSpan(sizeof(int));
            Assert.Equal(proposed.Digest, Convert.ToHexString(SHA256.HashData(bytes)));
            var candidate = JsonSerializer.Deserialize(bytes, WriterJournalJson.Default.WriterJournalSnapshot);
            if (candidate?.Tickets.Any(row => row.Id == expected && row.Terminal?.State == TicketState.Completed) != true) return;
            Entered.SetResult();
            Release.Task.Wait(ct);
        }
    }
}
