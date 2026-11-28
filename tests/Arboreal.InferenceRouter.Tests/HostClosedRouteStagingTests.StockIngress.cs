using System.Collections.Immutable;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Arboreal.InferenceRouter.Lifecycle;
using Arboreal.InferenceRouter.Server;

namespace Arboreal.InferenceRouter.Tests;

public sealed partial class HostClosedRouteStagingTests
{
    [StockProcessTheory(Timeout = 100_000)]
    [InlineData("air")]
    public async Task StockProcessForwardsTheOriginalProtectedRequestAtMostOnce(string executable)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(85));
        var ct = deadline.Token;
        await using var first = new IngressFixtureBackend("fixed-a");
        await using var second = new IngressFixtureBackend("fixed-b");
        await first.StartAsync(ct);
        await second.StartAsync(ct);
        var runner = Path.Combine(StockProcessBinaries(), executable);
        var fence = HostReservation.ProvisionEnrolled(StockPath("ingress-writer.reservation"), new("fixture-ingress-writer", 1));
        var unreachable = new UriBuilder("http", "127.0.0.1", IngressPorts(1)[0], "/v1").Uri;
        var writerConfig = IngressRouterToml([
            ("first", first.Endpoint, "fixed-a", null), ("second", second.Endpoint, "fixed-b", null), ("unreachable", unreachable, "quiet", null),
        ]);
        PrivateDestinationEnrollment[] destinations = [IngressDestination("first", first.Endpoint), IngressDestination("second", second.Endpoint),
            IngressDestination("unreachable", unreachable)];
        await WithStockIngressAsync(runner, fence, writerConfig, destinations, [], routeKey: null,
            async (direct, forwarded, caller, other, link, roles) =>
            {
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

                var waiting = IngressPostAsync(forwarded, "fixed-a", "queued-cancel", caller, ct);
                var pendingCount = 0;
                var queueWitness = await ReadIngressEventsAsync(direct, caller, row => row is { Kind: "request.enqueued", Model: "fixed-a" } &&
                    ++pendingCount == 2, ct);
                var queued = queueWitness[^1].Ticket;
                Assert.Equal(1, first.Posts);
                using var overflow = await IngressPostAsync(forwarded, "fixed-a", "overflow", caller, ct);
                Assert.Equal(HttpStatusCode.TooManyRequests, overflow.StatusCode);
                Assert.True(overflow.Headers.Contains(ProtectedIngressProtocol.Ticket));
                Assert.False(overflow.Headers.Contains(ProtectedIngressProtocol.Accepted));
                using var wrongCancel = await IngressSendAsync(forwarded, HttpMethod.Delete, "/admin/tickets/" + queued, other, ct);
                Assert.Equal(HttpStatusCode.NotFound, wrongCancel.StatusCode);
                using var cancel = await IngressSendAsync(forwarded, HttpMethod.Delete, "/admin/tickets/" + queued, caller, ct);
                Assert.Equal(HttpStatusCode.NoContent, cancel.StatusCode);
                using var cancelledQueued = await waiting.WaitAsync(ct);
                Assert.Equal((HttpStatusCode)499, cancelledQueued.StatusCode);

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
                var observed = await ReadIngressEventsAsync(direct, caller, sentinel, ct);
                Assert.Equal(observed, await ReadIngressEventsAsync(forwarded, caller, sentinel, ct));
                RequireIngressTicket(observed, original, "request.completed", 1);
                RequireIngressTicket(observed, independent, "request.completed", 1);
                RequireIngressTicket(observed, queued, "request.cancelled", 0);
                var cancelled = Assert.Single(observed, row => row.Kind == "request.cancelled" && row.Ticket != queued);
                RequireIngressTicket(observed, cancelled.Ticket, "request.cancelled", 1);
                Assert.Equal(2, first.Posts);
                Assert.Equal(2, second.Posts);
                await RequireProtectedIngressDeadlineAsync(direct, caller, ct);
                await RequireProtectedIngressDeadlineAsync(forwarded, caller, ct);
                await File.WriteAllLinesAsync(Path.Combine(StockProcessBinaries(), "protected-ingress.proof"),
                    [roles.Writer.Identity(HeadReadV1Tests.EffectiveUid()), roles.Forwarder.Identity(HeadReadV1Tests.EffectiveUid()), "direct=" + original, "forwarded=" + independent,
                        "lost=" + cancelled.Ticket, "ambiguous_peer_connections=1 incumbent_posts=2 independent_posts=2"], ct);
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
        var role = new StockManagerRole(Guid.NewGuid(), writerFence.Identity, 29197, managerRouterKey.Pin, managerKey);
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
                    var body = StockBody(host.A, "managed-forwarded");
                    using var denied = await IngressSendAsync(forwarded, HttpMethod.Post, "/v1/chat/completions", other, ct, body, serving.Profile);
                    Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
                    Assert.Empty(File.ReadAllLines(host.ReceiptsA));
                    using var received = await IngressSendAsync(forwarded, HttpMethod.Post, "/v1/chat/completions", caller, ct, body, serving.Profile);
                    Assert.Equal(HttpStatusCode.OK, received.StatusCode);
                    await ValidateStockBufferedAsync(received, host.A.Key.Model, ct);
                    var ticket = Assert.Single(received.Headers.GetValues(ProtectedIngressProtocol.Ticket));
                    ServingBrokerSnapshot? snapshot = null;
                    await WaitAsync(() => (snapshot = host.ReadBroker())?.Record.ManagerOperations?.Records.Any(state =>
                        state.Offer.Ticket == ticket && state.Offer.Kind == ManagerOfferKind.Dispatch && state.Delivery == ManagerDelivery.Delivered) == true,
                        "the exact forwarded manager application", ct, manager, roles.Writer);
                    var record = Assert.IsType<ServingBrokerSnapshot>(snapshot).Record;
                    var offer = Assert.Single(record.ManagerOperations!.Records, state => state.Offer.Ticket == ticket).Offer;
                    var use = Assert.Single(record.Uses, state => state.Kind == ServingBrokerUseKind.Application && state.ExchangeId == offer.Operation);
                    Assert.Equal(host.A.Target, offer.Recipe);
                    Assert.Equal(body.Length, offer.BodyLength);
                    Assert.Equal(Convert.ToHexString(SHA256.HashData(body)), offer.BodyDigest);
                    Assert.Equal(use.Route, offer.Route);
                    Assert.Equal(use.Invocation?.Id, offer.Operation);
                    var accepted = Assert.IsType<ServingHostAcceptedSocket>(use.Accepted);
                    Assert.Equal(use.Id, accepted.Request.UseId);
                    Assert.Equal(use.Invocation, accepted.Request.Invocation);
                    Assert.Equal(ServingBrokerIssuer.ServingIdentity(record.Binding), accepted.Request.Binding);
                    ValidateReceipt(host.ReceiptsA, body, host.Initial, use);
                    await File.WriteAllBytesAsync(host.Release, [], ct);
                    await WaitAsync(() => host.ReadBroker()?.Record.ManagerOperations?.Records.SingleOrDefault(state => state.Offer == offer) is
                        { Retirement: ManagerRetirement.Retired, IsSettled: true }, "retirement of the forwarded use", ct, manager, roles.Writer);
                    RequireIngressTicket(await ReadIngressEventsAsync(direct, caller, ticket, ct), ticket, "request.completed", 1);
                    Assert.Empty(host.Daemon.Effects);
                    await File.WriteAllLinesAsync(Path.Combine(artifacts, "protected-manager-ingress.proof"),
                        [roles.Writer.Identity(0), roles.Forwarder.Identity(0), manager.Identity(0), "ticket=" + ticket,
                            Assert.Single(File.ReadAllLines(host.ReceiptsA))], ct);
                }, ct);
        }, ct);
    }

    private async Task WithStockIngressAsync(string runner, HostReservationScope writerFence, string routerConfig,
        PrivateDestinationEnrollment[] destinations, ImmutableArray<RemoteManagerEndpoint> managers, StockPeerKey? routeKey,
        Func<HttpClient, HttpClient, IngressCaller, IngressCaller, IngressCutLink, IngressRoles, Task> exercise, CancellationToken ct)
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
            caller = await PrepareCallerAsync(store, "first-owner", allow: null, ct);
            other = await PrepareCallerAsync(store, "other-owner", allow: [], ct);
            new OwnedPrivatePolicy(store, destinations).ValidateTopology(RouterConfigLoader.Load(routerConfig), unqualifiedComposition: false);
        }
        await WriteIngressAssetAsync(authorityRoot, "head.json", JsonSerializer.SerializeToUtf8Bytes(authority.Head!,
            ProtectedIngressJson.Default.OwnedPolicyHead), ct);
        var ports = IngressPorts(3);
        var writerSettings = new ProtectedIngressWriterBootstrap(1, writerFence, new("127.0.0.1", ports[0]), new("127.0.0.1", ports[1]),
            ingressFence.Identity, forwarderKey.Pin, 5000, 100, state, authorityRoot, [caller.Enrollment, other.Enrollment], destinations, managers);
        await using var link = new IngressCutLink(ports[1]);
        var forwarderSettings = new ProtectedIngressForwarderBootstrap(1, ingressFence, new("127.0.0.1", ports[2]), writerFence.Identity,
            new UriBuilder("https", "127.0.0.1", link.Port).Uri, writerKey.Pin, 7500, 8, 128 * 1024);
        Assert.True(writerSettings.IsValid());
        Assert.True(forwarderSettings.IsValid());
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

    private static async Task<IngressCaller> PrepareCallerAsync(OwnedPolicyStore store, string owner, string[]? allow, CancellationToken ct)
    {
        const OwnedInferencePermission permissions = OwnedInferencePermission.Inference | OwnedInferencePermission.Read | OwnedInferencePermission.Cancel;
        var group = Assert.IsType<OwnedPolicyGroup>(await store.ResolveAsync(new(owner, permissions, newRootIntent: "fixture-group", allow: allow),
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
        IngressCaller caller, CancellationToken ct, byte[]? body = null, string? profile = null)
    {
        using var request = new HttpRequestMessage(method, path);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", caller.Proof);
        request.Headers.Add(ProtectedIngressProtocol.Group, caller.Group);
        if (profile is not null) request.Headers.Add("X-Inference-Profile", profile);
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

    private static Task<IngressEvent[]> ReadIngressEventsAsync(HttpClient client, IngressCaller caller, string sentinel, CancellationToken ct) =>
        ReadIngressEventsAsync(client, caller, row => row.Ticket == sentinel && row.Kind == "request.completed", ct);

    private static async Task<IngressEvent[]> ReadIngressEventsAsync(HttpClient client, IngressCaller caller,
        Func<IngressEvent, bool> reachesCutoff, CancellationToken ct)
    {
        using var response = await IngressSendAsync(client, HttpMethod.Get, "/admin/events?since=0", caller, ct);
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

    private static string IngressRouterToml(IEnumerable<(string Name, Uri Endpoint, string Model, ServingBackendProfile? Serving)> routes)
    {
        var result = new StringBuilder("owned_private_policy = true\nmax_request_body_bytes = 131072\n[scheduler]\nmax_inflight_per_engine = 1\nmax_queue_per_model = 1\n");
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
