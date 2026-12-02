using System.Collections.Immutable;
using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Arboreal.InferenceRouter.Lifecycle;
using Arboreal.InferenceRouter.Server;
using Microsoft.Extensions.DependencyInjection;

namespace Arboreal.InferenceRouter.Tests;

public sealed partial class HostClosedRouteStagingTests
{
    [Fact]
    public async Task RemoteHostAdmissionProtectedPlacementRefusesAnUnmanagedEngineWithoutChangingStandaloneMode()
    {
        if (!OperatingSystem.IsLinux()) return;
        var authority = new IngressPolicyHead();
        using var store = await OwnedPolicyStore.OpenAsync(StockPath("policy.json"), authority, initialize: true);
        var managed = new Uri("http://127.0.0.1:29001/v1");
        var uncovered = new Uri("http://127.0.0.1:29002/v1");
        var routes = new OwnedPrivatePolicy(store, [IngressDestination("managed", managed), IngressDestination("uncovered", uncovered)]);
        var profile = new ServingBackendProfile("managed-model", "tier", 8192, 1);
        var configured = RouterConfigLoader.Load(IngressRouterToml([("managed", managed, profile.CanonicalModel, profile),
            ("uncovered", uncovered, "uncovered-model", null)]));
        routes.ValidateTopology(configured, unqualifiedComposition: false);

        using var key = new StockPeerKey("offline-placement");
        var manager = new ManagerAuthorityBinding(Guid.NewGuid(), "managed-fixture", 1, Guid.NewGuid());
        var recipe = new VerifiedDispatchTarget("managed", profile.CanonicalModel, profile.Profile, new string('A', 64), managed);
        using var client = new AuthenticatedRemoteHostClient(new("https://127.0.0.1:29003"), key.Pin, manager, key.Certificate);
        var host = new InProcessHostManager([], remotes: [new(manager, [recipe], client)]);
        Assert.Throws<RouterConfigException>(() => routes.ValidateTopology(configured, unqualifiedComposition: false, host));
        var exact = RouterConfigLoader.Load(IngressRouterToml([("managed", managed, profile.CanonicalModel, profile)]));
        routes.ValidateTopology(exact, unqualifiedComposition: false, host);
        Assert.Single(host.Validate(exact));
    }

    [Fact(Timeout = 20_000)]
    public async Task ProtectedIngressFlushesScopedEventHeadersAtTheCurrentCursor()
    {
        if (!OperatingSystem.IsLinux()) return;
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = deadline.Token;
        const string model = "fixture-quiet-feed";
        await using var backend = new IngressFixtureBackend(model);
        await backend.StartAsync(ct);
        var config = RouterConfigLoader.Load("auto_switch = false\n" + IngressRouterToml([("fixture", backend.Endpoint, model, null)]));
        using var store = await OwnedPolicyStore.OpenWithGroupAuthorityAsync(StockPath("quiet-feed-policy"), new IngressPolicyHead(),
            new OwnedPrivatePolicyTests.GroupAuthority(), initialize: true, ct);
        var caller = await PrepareCallerAsync(store, "fixture-owner", ["fixture"], "quiet-feed", ct);
        var proof = Microsoft.AspNetCore.WebUtilities.WebEncoders.Base64UrlEncode(RandomNumberGenerator.GetBytes(32));
        var reader = new IngressCaller(proof, caller.Group, caller.Enrollment with
        {
            ProofSha256 = Convert.ToHexString(SHA256.HashData(Encoding.ASCII.GetBytes(proof))),
            Permissions = OwnedInferencePermission.Read,
        });
        var verifier = new ProtectedCallerVerifier([caller.Enrollment, reader.Enrollment], caller.Enrollment.Permissions);
        var composition = new OwnedPrivateServerComposition(store, [IngressDestination("fixture", backend.Endpoint)], verifier.VerifyAsync);

        using var writerKey = new StockPeerKey("quiet-feed-writer");
        using var forwarderKey = new StockPeerKey("quiet-feed-forwarder");
        var writerFence = new HostReservationScope("quiet-feed-writer", Guid.NewGuid(), Enrollment: null);
        var forwarderFence = new HostReservationScope("quiet-feed-forwarder", Guid.NewGuid(), Enrollment: null);
        var ports = IngressPorts(3);
        var writerSettings = new ProtectedWriterIngress(writerFence, new("127.0.0.1", ports[0]), new("127.0.0.1", ports[1]),
            forwarderFence.Identity, forwarderKey.Pin, 8000, 100, []);
        await using var writer = ServerApp.Build([], null, config, TimeProvider.System, ownedComposition: composition,
            protectedIngress: new ProtectedIngressWriter(writerSettings, writerKey.Certificate, config.MaxRequestBodyBytes));
        await using var forwarder = ServerApp.BuildIngressForwarder(new(1, forwarderFence, new("127.0.0.1", ports[2]), writerFence.Identity,
            new UriBuilder("https", "127.0.0.1", ports[1]).Uri, writerKey.Pin, 8000, 8, config.MaxRequestBodyBytes), forwarderKey.Certificate);
        await writer.StartAsync(ct);
        await forwarder.StartAsync(ct);
        using var direct = IngressClient(writerKey.Pin, ports[0]);
        using var forwarded = IngressClient(forwarderKey.Pin, ports[2]);

        using var completed = await IngressPostAsync(direct, model, "quiet-feed", caller, ct);
        Assert.Equal(HttpStatusCode.OK, completed.StatusCode);
        await ValidateStockBufferedAsync(completed, model, ct);
        var ticket = Assert.Single(completed.Headers.GetValues(ProtectedIngressProtocol.Ticket));
        using var status = await IngressSendAsync(forwarded, HttpMethod.Get, "/admin/status", reader, ct);
        Assert.Equal(HttpStatusCode.OK, status.StatusCode);
        var replay = await ReadIngressEventsAsync(forwarded, reader, ticket, ct);
        RequireIngressTicket(replay, ticket, "request.completed", 1);
        using var exact = await IngressSendAsync(forwarded, HttpMethod.Get, "/admin/tickets/" + ticket, reader, ct);
        Assert.Equal(HttpStatusCode.OK, exact.StatusCode);

        var cursor = writer.Services.GetRequiredService<RouterCore>().OwnedEventFeed.CurrentSeq;
        Assert.True(cursor >= replay[^1].Sequence);
        var quiet = FormattableString.Invariant($"/admin/events?since={cursor}");
        using var headerDeadline = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        foreach (var ingress in new[] { direct, forwarded })
        {
            using var reply = await IngressSendAsync(ingress, HttpMethod.Get, quiet, reader, headerDeadline.Token);
            Assert.Equal(HttpStatusCode.OK, reply.StatusCode);
            Assert.True(reply.Headers.CacheControl?.NoStore);
            Assert.Equal("text/event-stream", reply.Content.Headers.ContentType?.MediaType);
        }
        using var verified = await IngressSendAsync(forwarded, HttpMethod.Get, "/admin/status", reader, ct);
        Assert.Equal(HttpStatusCode.OK, verified.StatusCode);
        Assert.Equal(1, backend.Posts);
    }

    [StockProcessTheory(Timeout = 100_000)]
    [InlineData("air")]
    public async Task StockProcessForwardsTheOriginalProtectedRequestAtMostOnce(string executable)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(85));
        var ct = deadline.Token;
        await using var first = new IngressFixtureBackend("fixed-a");
        await using var second = new IngressFixtureBackend("fixed-b");
        await using var blocked = new IngressFixtureBackend("different-model");
        await first.StartAsync(ct);
        await second.StartAsync(ct);
        await blocked.StartAsync(ct);
        var runner = Path.Combine(StockProcessBinaries(), executable);
        var fence = HostReservation.ProvisionEnrolled(StockPath("ingress-writer.reservation"), new("fixture-ingress-writer", 1));
        var unreachable = new UriBuilder("http", "127.0.0.1", IngressPorts(1)[0], "/v1").Uri;
        var writerConfig = "auto_switch = false\n" + IngressRouterToml([
            ("first", first.Endpoint, "fixed-a", null), ("second", second.Endpoint, "fixed-b", null),
            ("unreachable", unreachable, "quiet", null), ("blocked", blocked.Endpoint, "await-readiness", null),
        ]);
        PrivateDestinationEnrollment[] destinations = [IngressDestination("first", first.Endpoint), IngressDestination("second", second.Endpoint),
            IngressDestination("unreachable", unreachable), IngressDestination("blocked", blocked.Endpoint)];
        await WithStockIngressAsync(runner, fence, writerConfig, destinations, [], routeKey: null,
            async (direct, forwarded, caller, other, link, roles) =>
            {
                var overflows = await Task.WhenAll(ObserveChunkedOverflowAsync(direct, caller, ct),
                    ObserveChunkedOverflowAsync(forwarded, caller, ct));
                Assert.All(overflows, overflow =>
                {
                    Assert.Equal(HttpStatusCode.RequestEntityTooLarge, overflow.Status);
                    Assert.Contains("\"code\":\"request_body_too_large\"", overflow.Body, StringComparison.Ordinal);
                });
                Assert.Equal(0, first.Posts + second.Posts);
                using var forged = await IngressPostAsync(forwarded, "fixed-b", "ignored", caller with { Group = other.Group }, ct);
                Assert.Equal(HttpStatusCode.Forbidden, forged.StatusCode);
                Assert.Equal(0, second.Posts);

                var held = IngressPostAsync(direct, "fixed-a", "hold", caller, ct);
                await first.Held.Task.WaitAsync(ct);
                using var admitted = await IngressPostAsync(forwarded, "fixed-b", "independent", caller, ct);
                Assert.Equal(HttpStatusCode.OK, admitted.StatusCode);
                var independent = Assert.Single(admitted.Headers.GetValues(ProtectedIngressProtocol.Ticket));
                Assert.False(admitted.Headers.Contains(ProtectedIngressProtocol.Accepted));
                await ValidateStockBufferedAsync(admitted, "fixed-b", ct);
                Assert.Equal(1, first.Posts);
                Assert.Equal(1, second.Posts);

                using var hidden = await IngressSendAsync(forwarded, HttpMethod.Get, "/admin/tickets/" + independent, other, ct);
                Assert.Equal(HttpStatusCode.NotFound, hidden.StatusCode);
                using var visible = await IngressSendAsync(direct, HttpMethod.Get, "/admin/tickets/" + independent, caller, ct);
                Assert.Equal(HttpStatusCode.OK, visible.StatusCode);
                using var forwardedVisible = await IngressSendAsync(forwarded, HttpMethod.Get, "/admin/tickets/" + independent, caller, ct);
                Assert.Equal(HttpStatusCode.OK, forwardedVisible.StatusCode);
                Assert.Equal(await visible.Content.ReadAsStringAsync(ct), await forwardedVisible.Content.ReadAsStringAsync(ct));

                var waiting = IngressPostAsync(forwarded, "fixed-a", "queued-cancel", caller, ct);
                var queued = await ReadNthModelTicketAsync(direct, caller, "fixed-a", count: 2, ct);
                Assert.Equal(1, first.Posts);
                using var overflow = await IngressPostAsync(forwarded, "fixed-a", "overflow", caller, ct);
                Assert.Equal(HttpStatusCode.TooManyRequests, overflow.StatusCode);
                Assert.True(overflow.Headers.Contains(ProtectedIngressProtocol.Ticket));
                Assert.False(overflow.Headers.Contains(ProtectedIngressProtocol.Accepted));
                foreach (var ingress in new[] { direct, forwarded })
                {
                    using var refusedStream = await IngressSendAsync(ingress, HttpMethod.Post, "/v1/chat/completions", caller, ct,
                        """{"model":"fixed-a","stream":true,"messages":[{"role":"user","content":"stream-overflow"}]}"""u8.ToArray());
                    Assert.Equal(HttpStatusCode.TooManyRequests, refusedStream.StatusCode);
                    Assert.Equal("application/json", refusedStream.Content.Headers.ContentType?.MediaType);
                    Assert.True(refusedStream.Headers.Contains(ProtectedIngressProtocol.Ticket));
                    Assert.False(refusedStream.Headers.Contains(ProtectedIngressProtocol.Accepted));
                    Assert.False(refusedStream.Headers.Contains(ProtectedIngressProtocol.Refused));
                }
                using var wrongCancel = await IngressSendAsync(forwarded, HttpMethod.Delete, "/admin/tickets/" + queued, other, ct);
                Assert.Equal(HttpStatusCode.NotFound, wrongCancel.StatusCode);
                using var cancel = await IngressSendAsync(forwarded, HttpMethod.Delete, "/admin/tickets/" + queued, caller, ct);
                Assert.Equal(HttpStatusCode.NoContent, cancel.StatusCode);
                using var cancelledQueued = await waiting.WaitAsync(ct);
                Assert.Equal((HttpStatusCode)499, cancelledQueued.StatusCode);

                var directWaiting = IngressPostAsync(direct, "fixed-a", "direct-queued-cancel", caller, ct);
                var directQueued = await ReadNthModelTicketAsync(forwarded, caller, "fixed-a", count: 3, ct);
                using var deniedDirectCancel = await IngressSendAsync(direct, HttpMethod.Delete, "/admin/tickets/" + directQueued, other, ct);
                Assert.Equal(HttpStatusCode.NotFound, deniedDirectCancel.StatusCode);
                using var directCancel = await IngressSendAsync(direct, HttpMethod.Delete, "/admin/tickets/" + directQueued, caller, ct);
                Assert.Equal(HttpStatusCode.NoContent, directCancel.StatusCode);
                using var cancelledDirect = await directWaiting.WaitAsync(ct);
                Assert.Equal((HttpStatusCode)499, cancelledDirect.StatusCode);

                first.Release.TrySetResult();
                using var completed = await held.WaitAsync(ct);
                Assert.Equal(HttpStatusCode.OK, completed.StatusCode);
                await ValidateStockBufferedAsync(completed, "fixed-a", ct);
                var original = Assert.Single(completed.Headers.GetValues(ProtectedIngressProtocol.Ticket));

                await roles.RequireDuplicateAndStaleRefusalsAsync(runner, caller, ct);
                Assert.Equal(1, second.Posts);

                var opens = link.Opened;
                link.ArmCut();
                var pending = IngressPostAsync(forwarded, "fixed-a", "lose", caller, ct);
                await first.Lost.Task.WaitAsync(ct);
                link.CutArmedConnection();
                using var unknown = await pending.WaitAsync(ct);
                Assert.Equal(HttpStatusCode.BadGateway, unknown.StatusCode);
                using var refusal = JsonDocument.Parse(await unknown.Content.ReadAsByteArrayAsync(ct));
                Assert.Equal("ingress_acceptance_unknown", refusal.RootElement.GetProperty("error").GetProperty("code").GetString());
                Assert.False(unknown.Headers.Contains(ProtectedIngressProtocol.Ticket));
                Assert.Equal(opens + 1, link.Opened);
                await first.LostCancelled.Task.WaitAsync(ct);

                using var after = await IngressSendAsync(forwarded, HttpMethod.Post, "/v1/chat/completions", caller, ct,
                    """{"model":"fixed-b","stream":true,"messages":[{"role":"user","content":"event-cutoff"}]}"""u8.ToArray());
                Assert.Equal(HttpStatusCode.OK, after.StatusCode);
                Assert.Equal("text/event-stream", after.Content.Headers.ContentType?.MediaType);
                var delivered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                await ValidateStockStreamAsync(after, "fixed-b", delivered, ct);
                Assert.True(delivered.Task.IsCompletedSuccessfully);
                var sentinel = Assert.Single(after.Headers.GetValues(ProtectedIngressProtocol.Ticket));
                Assert.Equal(caller.Group, Assert.Single(after.Headers.GetValues(ProtectedIngressProtocol.Group)));
                Assert.Equal(ProtectedIngressProtocol.CostVersion, Assert.Single(after.Headers.GetValues(ProtectedIngressProtocol.CostProtocol)));
                using var receipt = await IngressSendAsync(forwarded, HttpMethod.Get, "/admin/tickets/" + sentinel, caller, ct);
                Assert.Equal(HttpStatusCode.OK, receipt.StatusCode);
                using var receiptBody = JsonDocument.Parse(await receipt.Content.ReadAsByteArrayAsync(ct));
                var scopeCost = receiptBody.RootElement.GetProperty("InferenceCost");
                Assert.Equal(sentinel, scopeCost.GetProperty("Attempt").GetString());
                Assert.Equal("local", scopeCost.GetProperty("Kind").GetString());
                Assert.Equal(0m, scopeCost.GetProperty("Amount").GetDecimal());
                var observed = await ReadIngressEventsAsync(direct, caller, sentinel, ct);
                Assert.Equal(observed, await ReadIngressEventsAsync(forwarded, caller, sentinel, ct));
                RequireIngressTicket(observed, original, "request.completed", 1);
                RequireIngressTicket(observed, independent, "request.completed", 1);
                RequireIngressTicket(observed, queued, "request.cancelled", 0);
                RequireIngressTicket(observed, directQueued, "request.cancelled", 0);
                var cancelled = Assert.Single(observed, row => row.Kind == "request.cancelled" && row.Ticket != queued && row.Ticket != directQueued);
                RequireIngressTicket(observed, cancelled.Ticket, "request.cancelled", 1);
                Assert.Equal(2, first.Posts);
                Assert.Equal(2, second.Posts);
                await RequireProtectedIngressDeadlineAsync(direct, caller, ct);
                var forwardedDeadline = await RequireForwardedQueueDeadlineAsync(direct, forwarded, caller, blocked, link, roles, ct);
                await roles.RequirePeerReceiptAndTruncationAsync(runner, caller, ct);
                await RequireBoundedIngressConnectionsAsync(direct, forwarded, caller, first, second, link, roles, ct);
                var beforeRejectedAnswer = second.Posts;
                using var rejectedAnswer = await IngressPostAsync(forwarded, "fixed-b", "backend-error", caller, ct);
                Assert.Equal(HttpStatusCode.BadGateway, rejectedAnswer.StatusCode);
                Assert.True(rejectedAnswer.Headers.Contains(ProtectedIngressProtocol.Ticket));
                Assert.False(rejectedAnswer.Headers.Contains(ProtectedIngressProtocol.Accepted));
                using var upstreamError = JsonDocument.Parse(await rejectedAnswer.Content.ReadAsByteArrayAsync(ct));
                Assert.Equal("engine_error", upstreamError.RootElement.GetProperty("error").GetProperty("code").GetString());
                Assert.Equal(beforeRejectedAnswer + 1, second.Posts);
                await File.WriteAllLinesAsync(Path.Combine(StockProcessBinaries(), "protected-ingress.proof"),
                    [roles.Writer.Identity(HeadReadV1Tests.EffectiveUid()), roles.Forwarder.Identity(HeadReadV1Tests.EffectiveUid()), "direct=" + original, "forwarded=" + independent,
                        "lost=" + cancelled.Ticket, "ambiguous_peer_connections=1 incumbent_posts=2 independent_posts=2",
                        "chunked_413=both scoped_cancel=both partial_upload_posts=0 pre_protocol_timeouts=both slow_reader_cancelled=true",
                        "idle_reuse=both ambiguous_response_dispositions_refused=true started_truncation_aborted=true", forwardedDeadline], ct);
            }, ct);
    }

    [StockProcessTheory(Timeout = 155_000)]
    [InlineData("air")]
    public async Task StockProcessForwardsToAnExactManagedPrivateRecipe(string executable)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(135));
        var ct = deadline.Token;
        var artifacts = StockProcessBinaries();
        var runner = Path.Combine(artifacts, executable);
        using var managerKey = new StockPeerKey("managed-ingress");
        using var managerRouterKey = new StockPeerKey("managed-writer");
        var writerFence = HostReservation.ProvisionEnrolled(StockPath("managed-writer.reservation"), new("fixture-managed-writer", 1));
        var role = new StockManagerRole(Guid.NewGuid(), writerFence.Identity, 29197, managerRouterKey.Pin, managerKey,
            ManagedOperationTimeoutMs: 600_000);
        await WithStockHostAsync(artifacts, alternate: false, role, async host =>
        {
            var peer = Peer(host, managerKey, host.A);
            await using var manager = StockChild.Activate(0, [host.TerminalSocket], runner, "serve", "--commissioned", host.Authority);
            using var control = new AuthenticatedRemoteHostClient(peer.Endpoint, peer.ManagerLeafSha256, peer.Authority, managerRouterKey.Certificate);
            await WaitForManagerAsync(control, manager, host, accepts: true, ct);
            var serving = host.Seed.ProfileFor(host.A);
            var routerConfig = IngressRouterToml([(host.A.Key.Engine, host.A.Endpoint, host.A.Key.Model, serving)]);
            await WithStockIngressAsync(runner, writerFence, routerConfig,
                [IngressDestination(host.A.Key.Engine, host.A.Endpoint)], [peer], managerRouterKey,
                async (direct, forwarded, caller, other, _, roles) =>
                {
                    var body = StockBody(host.A, "held-original-managed-forwarded");
                    using var denied = await IngressSendAsync(forwarded, HttpMethod.Post, "/v1/chat/completions", other, ct, body, serving.Profile);
                    Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
                    Assert.Empty(File.ReadAllLines(host.ReceiptsA));
                    var first = await DeliverAndRetireAsync(forwarded, body, expectedPosts: 1);
                    File.Delete(host.Release);
                    var second = await DeliverAndRetireAsync(direct, StockBody(host.A, "held-original-managed-direct"), expectedPosts: 2);
                    Assert.NotEqual(first.Id, second.Id);
                    Assert.NotEqual(first.Receipt, second.Receipt);
                    var events = await ReadIngressEventsAsync(direct, caller, second.Id, ct);
                    RequireIngressTicket(events, first.Id, "request.completed", 1);
                    RequireIngressTicket(events, second.Id, "request.completed", 1);
                    Assert.Empty(host.Daemon.Effects);
                    await File.WriteAllLinesAsync(Path.Combine(artifacts, "protected-manager-ingress.proof"),
                        [roles.Writer.Identity(0), roles.Forwarder.Identity(0), manager.Identity(0), "forwarded=" + first.Id,
                            first.Receipt, "forwarded_dispatch " + DescribeHostBudget(first.Offer), "direct=" + second.Id,
                            second.Receipt, "direct_dispatch " + DescribeHostBudget(second.Offer)], ct);

                    async Task<(string Id, string Receipt, ManagerOffer Offer)> DeliverAndRetireAsync(HttpClient ingress, byte[] payload, int expectedPosts)
                    {
                        using var received = await IngressSendAsync(ingress, HttpMethod.Post, "/v1/chat/completions", caller, ct, payload, serving.Profile);
                        Assert.Equal(HttpStatusCode.OK, received.StatusCode);
                        await ValidateStockBufferedAsync(received, host.A.Key.Model, ct);
                        var ticket = Assert.Single(received.Headers.GetValues(ProtectedIngressProtocol.Ticket));
                        var snapshot = await ReadStockBrokerAsync(host, record => FindDispatch(record, ticket) is
                            { Delivery: ManagerDelivery.Delivered, Retirement: ManagerRetirement.Pending } && HasIssuedUse(record, ticket),
                            "the exact protected ingress application", ct, manager, roles.Writer);
                        var offer = Assert.IsType<ManagerDisposition>(FindDispatch(snapshot.Record, ticket)).Offer;
                        var policy = Assert.IsType<ManagedOperationDeadline>(offer.HostDeadline);
                        Assert.Equal(600_000, policy.TimeoutMs);
                        Assert.True(offer.Deadline > policy.IssuedAt);
                        Assert.True(offer.Deadline - policy.IssuedAt <= TimeSpan.FromMilliseconds(roles.WriterSettings.DeadlineMs));
                        var use = RequireIssuedApplication(snapshot.Record, ticket, host.A.Target, payload, host.Initial.Identity);
                        var receipts = File.ReadAllLines(host.ReceiptsA);
                        Assert.Equal(expectedPosts, receipts.Length);
                        ValidateReceiptLine(receipts[^1], payload, host.Initial, use);
                        await File.WriteAllBytesAsync(host.Release, [], ct);
                        await ReadStockBrokerAsync(host, record => FindDispatch(record, ticket) is
                            { Retirement: ManagerRetirement.Retired, IsSettled: true } retired && retired.Offer == offer,
                            "retirement of the protected ingress use", ct, manager, roles.Writer);
                        return (ticket, receipts[^1], offer);
                    }
                }, ct);
        }, ct);
    }

    private async Task WithStockIngressAsync(string runner, HostReservationScope writerFence, string routerConfig,
        PrivateDestinationEnrollment[] destinations, ImmutableArray<RemoteManagerEndpoint> managers, StockPeerKey? routeKey,
        Func<HttpClient, HttpClient, IngressCaller, IngressCaller, IngressCutLink, IngressRoles, Task> exercise, CancellationToken ct,
        ProtectedWriterRecovery? recovery = null, ManagerTuningEnrollment? tune = null)
    {
        using var writerKey = new StockPeerKey("ingress-writer");
        using var forwarderKey = new StockPeerKey("ingress-forwarder");
        var ingressFence = HostReservation.ProvisionEnrolled(StockPath("forwarder.reservation"), new("fixture-forwarder", 1));
        var writerRoot = IngressDirectory("ingress-writer");
        var forwarderRoot = IngressDirectory("ingress-forwarder");
        var authorityRoot = IngressDirectory("policy-authority");
        var stateRoot = IngressDirectory("policy-state");
        var state = Path.Combine(stateRoot, "policy.json");
        var authority = new IngressPolicyHead();
        IngressCaller caller, other;
        using (var store = await OwnedPolicyStore.OpenAsync(state, authority, initialize: true, cancellationToken: ct))
        {
            caller = await PrepareCallerAsync(store, "first-owner", allow: null, rootIntent: "fixture-group", ct, tuning: tune is not null);
            other = recovery is null
                ? await PrepareCallerAsync(store, "other-owner", allow: [], rootIntent: "fixture-group", ct)
                : await PrepareCallerAsync(store, caller.Enrollment.Owner, allow: null, rootIntent: "fixture-second-group", ct);
            new OwnedPrivatePolicy(store, destinations).ValidateTopology(RouterConfigLoader.Load(routerConfig), unqualifiedComposition: false);
        }
        await WriteIngressAssetAsync(authorityRoot, "head.json", JsonSerializer.SerializeToUtf8Bytes(authority.Head!,
            ProtectedIngressJson.Default.OwnedPolicyHead), ct);
        var ports = IngressPorts(3);
        var deadline = recovery is null ? 5_000 : 30_000;
        var writerSettings = new ProtectedIngressWriterBootstrap(1, writerFence, new("127.0.0.1", ports[0]), new("127.0.0.1", ports[1]),
            ingressFence.Identity, forwarderKey.Pin, deadline, 100, state, authorityRoot, [caller.Enrollment, other.Enrollment], destinations, managers,
            Recovery: recovery, Tuning: tune is not null ? new(caller.Enrollment.Owner, caller.Group, tune) : null);
        await using var link = new IngressCutLink(ports[1]);
        var forwarderSettings = new ProtectedIngressForwarderBootstrap(1, ingressFence, new("127.0.0.1", ports[2]), writerFence.Identity,
            new UriBuilder("https", "127.0.0.1", link.Port).Uri, writerKey.Pin, deadline + 2_500, 8, 128 * 1024, recovery?.IngressIdentity);
        Assert.True(writerSettings.IsValid());
        Assert.True(forwarderSettings.IsValid());
        if (recovery is not null && !managers.IsEmpty)
            Assert.False((writerSettings with { Managers = managers.SetItem(0, managers[0] with { AdoptionSignerSha256 = null }) }).IsValid());
        if (!managers.IsEmpty)
        {
            await using var uncovered = new IngressFixtureBackend("uncovered");
            await uncovered.StartAsync(ct);
            var unplacedRoot = IngressDirectory("unplaced-writer");
            var unplaced = IngressRouterToml([("unplaced", uncovered.Endpoint, "uncovered", null)], includeRouterSettings: false);
            var mixedSettings = writerSettings with { Destinations = [.. destinations, IngressDestination("unplaced", uncovered.Endpoint)] };
            await WriterAssetsAsync(unplacedRoot, mixedSettings, routerConfig + unplaced,
                writerKey, routeKey, ct);
            using var refuse = CancellationTokenSource.CreateLinkedTokenSource(ct);
            refuse.CancelAfter(TimeSpan.FromSeconds(8));
            await using var incompleteWriter = StockChild.Start(runner, "serve", "--ingress-writer", unplacedRoot);
            Assert.Equal(1, await incompleteWriter.WaitForExitAsync(refuse.Token));
            Assert.Equal(0, uncovered.Posts + uncovered.Probes);
        }
        await WriterAssetsAsync(writerRoot, writerSettings, routerConfig, writerKey, routeKey, ct);
        await ForwarderAssetsAsync(forwarderRoot, forwarderSettings, forwarderKey, ct);
        await using var writer = StockChild.Start(runner, "serve", "--ingress-writer", writerRoot);
        await using var forwarder = StockChild.Start(runner, "serve", "--ingress-forwarder", forwarderRoot);
        using var direct = IngressClient(writerKey.Pin, ports[0]);
        using var forwarded = IngressClient(forwarderKey.Pin, ports[2]);
        await WaitForRouterAsync(direct, writer, ct);
        await WaitForRouterAsync(forwarded, forwarder, ct);
        var roles = new IngressRoles(this, writer, forwarder, writerSettings, forwarderSettings, routerConfig, writerKey, forwarderKey, routeKey);
        await exercise(direct, forwarded, caller, other, link, roles);
    }

    private static async Task<IngressCaller> PrepareCallerAsync(OwnedPolicyStore store, string owner, string[]? allow,
        string rootIntent, CancellationToken ct, bool tuning = false)
    {
        var permissions = OwnedInferencePermission.Inference | OwnedInferencePermission.Read | OwnedInferencePermission.Cancel;
        if (tuning) permissions |= OwnedInferencePermission.Tune;
        var group = Assert.IsType<OwnedPolicyGroup>(await store.ResolveAsync(new(owner, permissions, newRootIntent: rootIntent, allow: allow),
            null, mayCreate: true, ct));
        var proof = Microsoft.AspNetCore.WebUtilities.WebEncoders.Base64UrlEncode(RandomNumberGenerator.GetBytes(32));
        var enrollment = new ProtectedCallerEnrollment(Convert.ToHexString(SHA256.HashData(Encoding.ASCII.GetBytes(proof))), owner,
            group.Group, permissions, allow, null);
        return new(proof, group.Group, enrollment);
    }

    private sealed record IngressCaller(string Proof, string Group, ProtectedCallerEnrollment Enrollment);
    private sealed class IngressPolicyHead : IOwnedPolicyHeadAuthority
    {
        internal OwnedPolicyHead? Head { get; private set; }
        public ValueTask<OwnedPolicyHead?> ReadAsync(CancellationToken ct) => ValueTask.FromResult(Head);
        public ValueTask<bool> CompareAndCommitAsync(OwnedPolicyHead? previous, OwnedPolicyHead proposed, CancellationToken ct)
        {
            if (Head != previous) return ValueTask.FromResult(false);
            Head = proposed;
            return ValueTask.FromResult(true);
        }
    }

    private static Task<HttpResponseMessage> IngressPostAsync(HttpClient http, string model, string input, IngressCaller caller, CancellationToken ct) =>
        IngressSendAsync(http, HttpMethod.Post, "/v1/chat/completions", caller, ct,
            Encoding.UTF8.GetBytes($$"""{"model":"{{model}}","messages":[{"role":"user","content":"{{input}}"}]}"""));

    private static async Task<HttpResponseMessage> IngressSendAsync(HttpClient http, HttpMethod method, string path,
        IngressCaller caller, CancellationToken ct, byte[]? body = null, string? profile = null, string? thread = null,
        long? requiredContext = null)
    {
        using var request = new HttpRequestMessage(method, path);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", caller.Proof);
        if (caller.Group.Length != 0) request.Headers.Add(ProtectedIngressProtocol.Group, caller.Group);
        if (profile is not null) request.Headers.Add("X-Inference-Profile", profile);
        if (thread is not null) request.Headers.Add("X-Inference-Thread", thread);
        if (requiredContext is { } minimum)
            request.Headers.Add("X-Inference-Required-Context", minimum.ToString(System.Globalization.CultureInfo.InvariantCulture));
        if (body is not null)
        {
            request.Content = new ByteArrayContent(body);
            request.Content.Headers.ContentType = new("application/json");
        }
        return await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
    }

    private static async Task RequireProtectedIngressDeadlineAsync(HttpClient client, IngressCaller caller, CancellationToken ct)
    {
        using var response = await IngressPostAsync(client, "quiet", "no-deadline-option", caller, ct);
        Assert.Equal(HttpStatusCode.RequestTimeout, response.StatusCode);
        using var error = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(ct));
        Assert.Equal("deadline_exceeded", error.RootElement.GetProperty("error").GetProperty("code").GetString());
    }

    private static async Task<string> RequireForwardedQueueDeadlineAsync(HttpClient direct, HttpClient forwarded, IngressCaller caller,
        IngressFixtureBackend backend, IngressCutLink link, IngressRoles roles, CancellationToken ct)
    {
        const string model = "await-readiness";
        Assert.InRange(roles.WriterSettings.DeadlineMs, 1, (int)QueuedRequest.DefaultProtectedQueueTime.TotalMilliseconds - 1);
        Assert.True(backend.Probes > 0);
        var started = Stopwatch.GetTimestamp();
        var opened = link.Opened;
        var responseTask = IngressPostAsync(forwarded, model, "no-deadline-option", caller, ct);
        var original = await ReadNthModelTicketAsync(direct, caller, model, count: 1, ct);
        await RequirePublishedQueuePlaceAsync(direct, caller, model, responseTask, ct);
        Assert.False(responseTask.IsCompleted);
        using var response = await responseTask.WaitAsync(ct);
        var elapsed = Stopwatch.GetElapsedTime(started);
        Assert.True(elapsed < QueuedRequest.DefaultProtectedQueueTime);
        Assert.Equal(HttpStatusCode.RequestTimeout, response.StatusCode);
        Assert.Equal(original, Assert.Single(response.Headers.GetValues(ProtectedIngressProtocol.Ticket)));
        Assert.False(response.Headers.Contains(ProtectedIngressProtocol.Accepted));
        using var error = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(ct));
        Assert.Equal("deadline_exceeded", error.RootElement.GetProperty("error").GetProperty("code").GetString());
        Assert.Equal("the protected request deadline expired", error.RootElement.GetProperty("error").GetProperty("message").GetString());
        Assert.Equal(opened + 1, link.Opened);
        Assert.Equal(0, backend.Posts);

        await ReadIngressEventsAsync(direct, caller, row => row.Ticket == original && row.Kind == "request.cancelled", ct);
        using var originalStatus = await IngressSendAsync(direct, HttpMethod.Get, "/admin/tickets/" + original, caller, ct);
        originalStatus.EnsureSuccessStatusCode();
        using var snapshot = JsonDocument.Parse(await originalStatus.Content.ReadAsByteArrayAsync(ct));
        Assert.Equal("Cancelled", snapshot.RootElement.GetProperty("State").GetString());
        Assert.Equal("cancelled", snapshot.RootElement.GetProperty("ErrorCode").GetString());
        Assert.Equal(0, await ReadIngressQueueDepthAsync(direct, caller, model, ct));

        // With max_queue_per_model set to one, the same model can queue this new ticket
        // only once the original has given up its queue place.
        var next = IngressPostAsync(forwarded, model, "after-protected-deadline", caller, ct);
        var replacement = await ReadNthModelTicketAsync(direct, caller, model, count: 2, ct);
        Assert.NotEqual(original, replacement);
        await RequirePublishedQueuePlaceAsync(direct, caller, model, next, ct);
        using var cancel = await IngressSendAsync(direct, HttpMethod.Delete, "/admin/tickets/" + replacement, caller, ct);
        Assert.Equal(HttpStatusCode.NoContent, cancel.StatusCode);
        using var cancelled = await next.WaitAsync(ct);
        Assert.Equal((HttpStatusCode)499, cancelled.StatusCode);
        var events = await ReadIngressEventsAsync(direct, caller, row => row.Ticket == replacement && row.Kind == "request.cancelled", ct);
        RequireIngressTicket(events, original, "request.cancelled", 0);
        RequireIngressTicket(events, replacement, "request.cancelled", 0);
        Assert.Equal([original, replacement], events.Where(row => row.Model == model && row.Kind == "request.enqueued").Select(row => row.Ticket));
        Assert.Equal(0, await ReadIngressQueueDepthAsync(direct, caller, model, ct));
        Assert.Equal(opened + 2, link.Opened);
        Assert.Equal(0, backend.Posts);
        return FormattableString.Invariant($"forwarded_deadline={original} elapsed_ms={(long)elapsed.TotalMilliseconds} original_posts=0 queue_reclaimed=true");
    }

    private static async Task RequirePublishedQueuePlaceAsync(HttpClient direct, IngressCaller caller, string model,
        Task<HttpResponseMessage> pending, CancellationToken ct)
    {
        // The scoped status omits a ticket until its enqueue event has finished publishing.
        while (await ReadIngressQueueDepthAsync(direct, caller, model, ct) != 1)
        {
            if (pending.IsCompleted)
            {
                using var response = await pending;
                Assert.Fail($"The forwarded request ended with {(int)response.StatusCode} before its queue place was visible. " +
                    await response.Content.ReadAsStringAsync(ct));
            }
            await Task.Delay(TimeSpan.FromMilliseconds(10), ct);
        }
    }

    private static async Task<int> ReadIngressQueueDepthAsync(HttpClient direct, IngressCaller caller, string model, CancellationToken ct)
    {
        using var response = await IngressSendAsync(direct, HttpMethod.Get, "/admin/status", caller, ct);
        response.EnsureSuccessStatusCode();
        using var status = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(ct));
        return status.RootElement.GetProperty("QueueDepths").TryGetProperty(model, out var depth) ? depth.GetInt32() : 0;
    }

    private static async Task<(HttpStatusCode Status, string Body)> ObserveChunkedOverflowAsync(HttpClient client,
        IngressCaller caller, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/v1/chat/completions")
        {
            Content = new IngressChunkedContent(new byte[(128 * 1024) + 1]),
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", caller.Proof);
        request.Headers.Add(ProtectedIngressProtocol.Group, caller.Group);
        request.Headers.TransferEncodingChunked = true;
        request.Content.Headers.ContentType = new("application/json");
        using var reply = await client.SendAsync(request, ct);
        return (reply.StatusCode, await reply.Content.ReadAsStringAsync(ct));
    }

    private sealed class IngressChunkedContent(byte[] bytes) : HttpContent
    {
        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) => stream.WriteAsync(bytes).AsTask();
        protected override bool TryComputeLength(out long length) { length = 0; return false; }
    }

    private static Task<IngressEvent[]> ReadIngressEventsAsync(HttpClient client, IngressCaller caller, string sentinel, CancellationToken ct) =>
        ReadIngressEventsAsync(client, caller, row => row.Ticket == sentinel && row.Kind == "request.completed", ct);

    private static async Task<string> ReadNthModelTicketAsync(HttpClient client, IngressCaller caller, string model, int count, CancellationToken ct)
    {
        var pending = 0;
        var records = await ReadIngressEventsAsync(client, caller,
            row => row.Kind == "request.enqueued" && row.Model == model && ++pending == count, ct);
        return records[^1].Ticket;
    }

    private static Task<IngressEvent[]> ReadIngressEventsAsync(HttpClient client, IngressCaller caller,
        Func<IngressEvent, bool> reachesCutoff, CancellationToken ct) =>
        ReadIngressEventsAsync(client, caller, reachesCutoff, since: 0, ct);

    private static async Task<IngressEvent[]> ReadIngressEventsAsync(HttpClient client, IngressCaller caller,
        Func<IngressEvent, bool> reachesCutoff, long since, CancellationToken ct)
    {
        using var response = await IngressSendAsync(client, HttpMethod.Get,
            FormattableString.Invariant($"/admin/events?since={since}"), caller, ct);
        response.EnsureSuccessStatusCode();
        using var reader = new StreamReader(await response.Content.ReadAsStreamAsync(ct));
        var result = new List<IngressEvent>();
        while (await reader.ReadLineAsync(ct) is { } line)
        {
            if (!line.StartsWith("data: ", StringComparison.Ordinal)) continue;
            using var json = JsonDocument.Parse(line[6..]);
            if (!json.RootElement.TryGetProperty("TicketId", out var id) || id.GetString() is not { } ticket ||
                json.RootElement.GetProperty("Kind").GetString() is not { } kind) continue;
            var model = json.RootElement.TryGetProperty("Model", out var modelName) ? modelName.GetString() : null;
            var row = new IngressEvent(json.RootElement.GetProperty("Seq").GetInt64(), ticket, kind, model);
            result.Add(row);
            if (reachesCutoff(row)) return [.. result];
        }
        throw new InvalidOperationException("The scoped event stream did not reach the completion cutoff.");
    }

    private sealed record IngressEvent(long Sequence, string Ticket, string Kind, string? Model);

    private static void RequireIngressTicket(IngressEvent[] events, string ticket, string terminal, int selected)
    {
        var records = events.Where(row => row.Ticket == ticket).ToArray();
        Assert.Single(records, row => row.Kind == "request.enqueued");
        Assert.Equal(selected, records.Count(row => row.Kind == "request.selected"));
        Assert.Equal(terminal, Assert.Single(records, row => row.Kind is "request.completed" or "request.failed" or "request.cancelled").Kind);
    }

    private static string IngressRouterToml(IEnumerable<(string Name, Uri Endpoint, string Model, ServingBackendProfile? Serving)> routes,
        bool includeRouterSettings = true)
    {
        var result = new StringBuilder();
        if (includeRouterSettings)
            result.Append("owned_private_policy = true\nmax_request_body_bytes = 131072\n[scheduler]\nmax_inflight_per_engine = 1\nmax_queue_per_model = 1\n");
        foreach (var (name, endpoint, model, serving) in routes)
        {
            result.AppendLine(System.Globalization.CultureInfo.InvariantCulture, $"[engine.{name}]\nkind = \"openai-compatible\"\nendpoint = \"{endpoint}\"\nlifecycle_owner = \"external\"\nmodels_endpoint = \"/v1/models\"");
            var catalog = $"engine.{name}.catalog.\"{model}\"";
            result.AppendLine(System.Globalization.CultureInfo.InvariantCulture, $"[{catalog}]");
            if (serving is null) continue;
            result.AppendLine(System.Globalization.CultureInfo.InvariantCulture, $"default_profile = \"{serving.Profile}\"\n[[{catalog}.serving]]\nname = \"{serving.Profile}\"\nmax_context = {serving.Context}\nmax_slots = {serving.Slots}");
        }
        return result.ToString();
    }

    private static PrivateDestinationEnrollment IngressDestination(string name, Uri endpoint) =>
        new(name, endpoint, "/v1/models", "/props", PrivateDestinationCapability.Chat);

    private static string StockProcessBinaries() => Environment.GetEnvironmentVariable("AIR_STOCK_PROCESS_BINARIES") ?? throw new InvalidOperationException();
}
