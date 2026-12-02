using System.Diagnostics;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using Microsoft.Win32.SafeHandles;
using Arboreal.InferenceRouter.Cli;
using Arboreal.InferenceRouter.Server;
using Arboreal.InferenceRouter.Lifecycle;
using Microsoft.Extensions.DependencyInjection;

namespace Arboreal.InferenceRouter.Tests;

public sealed partial class ServingBrokerDirectSocketTests
{
    [Fact]
    public async Task BrokerTuningExclusionOrdersPendingOffersCountsAndConfirmedRelease()
    {
        using var fixture = new BrokerDiskFixture(slots: 1);
        var ledger = OpenManagerLedger(fixture, out var authority);
        var now = DateTimeOffset.UtcNow;
        var ordinary = ManagerUse(fixture.Binding, authority, 1, now);
        var acquire = Tune(ordinary, now);
        Assert.Equal(ManagerReplyKind.Accepted, ledger.OfferManager(ordinary, now).Outcome);
        Assert.Equal(TuningBrokerOutcome.Refused, ledger.AcquireTuning(acquire, now).Outcome);
        Assert.Equal(ManagerReplyKind.Known, ledger.SignalManager(new(ordinary, Delivery: null), now).Outcome);

        var alternate = acquire with { Id = Guid.CreateVersion7(now) };
        var candidates = await Task.WhenAll(Task.Run(() => ledger.AcquireTuning(acquire, now)),
            Task.Run(() => ledger.AcquireTuning(alternate, now)));
        Assert.Single(candidates, candidate => candidate.Outcome == TuningBrokerOutcome.Pending);
        var winner = candidates[0].Outcome == TuningBrokerOutcome.Pending ? acquire : alternate;
        var late = ManagerUse(fixture.Binding, authority, 2, now);
        Assert.Equal(ManagerReplyKind.Refused, ledger.OfferManager(late, now).Outcome);
        Assert.Null(ledger.BeginInitialProof(fixture.Binding, observedOpen: true));
        Assert.Equal(0, ledger.ReadManagerInventory(authority, fixture.Binding.Route)?.Slots);

        var stale = new TuningExchange(winner.Id, Guid.NewGuid(), TuningExchangeKind.Observe, null, null, 0);
        var staleUse = JoinTune(ledger, fixture.Binding, winner, stale, now);
        Assert.False(ledger.CompleteTuningExchange(staleUse, Terminal(staleUse.Accepted!),
            Idle(winner, stale) with { Challenge = Guid.NewGuid() }, count: null, now));
        Assert.Equal(TuningBrokerOutcome.Pending, ledger.ReadTuning(winner).Outcome);
        Assert.Null(ledger.ReserveTuningExchange(winner, stale, now));
        var idle = stale with { Challenge = Guid.NewGuid() };
        var idleUse = JoinTune(ledger, fixture.Binding, winner, idle, now);
        Assert.True(ledger.MayWriteTuningExchange(idleUse, now));
        Assert.True(ledger.CompleteTuningExchange(idleUse, Terminal(idleUse.Accepted!),
            Idle(winner, idle), count: null, now));
        Assert.Equal(TuningBrokerOutcome.Held, ledger.ReadTuning(winner).Outcome);
        Assert.Null(ledger.ReserveTuningExchange(winner, idle, now));

        var count = new TuningExchange(winner.Id, Guid.NewGuid(), TuningExchangeKind.Count, null, late.BodyDigest, late.BodyLength);
        var inFlight = JoinTune(ledger, fixture.Binding, winner, count, now);
        Assert.True(ledger.MayWriteTuningExchange(inFlight, now));
        Assert.Null(ledger.ClaimTuningOriginal(winner, Guid.NewGuid(), late.BodyDigest, 512, now));
        DrainAfterReopening();
        Assert.False(ledger.MayWriteTuningExchange(inFlight, now));
        Assert.Null(ledger.ReserveTuningExchange(winner, idle with { Challenge = Guid.NewGuid() }, now));
        Assert.False(ledger.CompleteTuningExchange(inFlight, Terminal(inFlight.Accepted!), null,
            new(late.BodyDigest, new string('D', 64), 32_100, 512, 32_768, 8), now));

        var final = idle with { Challenge = Guid.NewGuid(), DrainProbe = true };
        var malformed = JoinTune(ledger, fixture.Binding, winner, final, now);
        Assert.False(ledger.CompleteTuningExchange(malformed, Terminal(malformed.Accepted!),
            Idle(winner, final) with { Challenge = Guid.NewGuid() }, null, now));
        var rejectedChallenge = malformed.Tuning!.Challenge;
        var releaseProof = JoinTune(ledger, fixture.Binding, winner, final, now);
        var releaseChallenge = releaseProof.Tuning!.Challenge;
        Assert.NotEqual(rejectedChallenge, releaseChallenge);
        Assert.Equal(TuningBrokerOutcome.Draining, ledger.ReleaseTuning(winner, releaseChallenge).Outcome);
        Assert.True(ledger.CompleteTuningExchange(releaseProof, Terminal(releaseProof.Accepted!),
            Idle(winner, final with { Challenge = releaseChallenge }), null, now));
        Assert.Equal(TuningBrokerOutcome.Draining, ledger.ReleaseTuning(winner, rejectedChallenge).Outcome);
        Assert.Equal(TuningBrokerOutcome.Released, ledger.ReleaseTuning(winner, releaseChallenge).Outcome);
        Assert.Equal(TuningBrokerOutcome.Released, fixture.Ledger().AcquireTuning(winner, now).Outcome);
        Assert.Equal(1, ledger.ReadManagerInventory(authority, fixture.Binding.Route)?.Slots);
        Assert.Equal(ManagerReplyKind.Accepted, ledger.OfferManager(late, now).Outcome);

        void DrainAfterReopening()
        {
            var reopened = fixture.Ledger();
            Assert.Equal(TuningBrokerOutcome.Draining, reopened.DrainTuning(winner).Outcome);
            Assert.Equal(TuningBrokerOutcome.Draining, reopened.ReleaseTuning(winner, idle.Challenge).Outcome);
            Assert.Equal(ManagerReplyKind.Refused, reopened.OfferManager(late, now).Outcome);
            var snapshot = Assert.IsType<ServingBrokerSnapshot>(fixture.Open().Read());
            Assert.Equal(ServingBrokerRecord.TuningFormat, snapshot.Record.FormatVersion);
        }
    }

    [Theory]
    [InlineData(null)]
    [InlineData(600_000)]
    public async Task BrokerTuningClaimBindsOriginalOfferSocketAndRetirementBeforeNativeRead(int? hostTimeout)
    {
        using var fixture = new BrokerDiskFixture(slots: 1);
        var ledger = OpenManagerLedger(fixture, out var authority, hostTimeout ?? ManagedOperationDeadline.DefaultMilliseconds);
        var now = DateTimeOffset.UtcNow;
        var offer = ManagerUse(fixture.Binding, authority, 1, now);
        var acquire = Tune(offer, hostTimeout is null ? now.AddMinutes(-9) : now) with { ManagedOperationTimeoutMs = hostTimeout };
        Assert.Equal(TuningBrokerOutcome.Pending, ledger.AcquireTuning(acquire, now).Outcome);
        var idle = new TuningExchange(acquire.Id, Guid.NewGuid(), TuningExchangeKind.Observe, null, null, 0);
        var initial = JoinTune(ledger, fixture.Binding, acquire, idle, now);
        Assert.True(ledger.CompleteTuningExchange(initial, Terminal(initial.Accepted!), Idle(acquire, idle), null, now));
        var count = new TuningExchange(acquire.Id, Guid.NewGuid(), TuningExchangeKind.Count, null, offer.BodyDigest, offer.BodyLength);
        var counted = JoinTune(ledger, fixture.Binding, acquire, count, now);
        var proof = new TuningCountReceipt(offer.BodyDigest, new string('A', 64), 32_100, 512, 32_768, 8);
        Assert.False(ledger.CompleteTuningExchange(counted, Terminal(counted.Accepted!), null, proof with { ContextReserve = 0 }, now));
        Assert.Null(ledger.ClaimTuningOriginal(acquire, Guid.NewGuid(), offer.BodyDigest, 512, now));
        counted = JoinTune(ledger, fixture.Binding, acquire, count with { Challenge = Guid.NewGuid() }, now);
        Assert.True(ledger.CompleteTuningExchange(counted, Terminal(counted.Accepted!), null, proof, now));
        var id = Guid.NewGuid();
        Assert.Null(ledger.ClaimTuningOriginal(acquire, id, offer.BodyDigest, 511, now));
        Assert.NotNull(ledger.ClaimTuningOriginal(acquire, id, offer.BodyDigest, 512, now));
        Assert.Null(ledger.ClaimTuningOriginal(acquire, id, offer.BodyDigest, 512, now));
        var binding = new TuningSampleBinding(acquire.Id, id);
        var wrongOriginal = binding with { Request = Guid.NewGuid() };
        offer = offer with { Tuning = binding };
        if (hostTimeout is { } duration)
        {
            var expires = acquire.Expires!.Value;
            var issued = now.AddSeconds(1);
            var beyondLease = WithDeadline(offer, issued, duration) with { Deadline = expires.AddTicks(1) };
            Assert.True(beyondLease.IsValid());
            Assert.Equal(ManagerReplyKind.Refused, ledger.OfferManager(beyondLease, now).Outcome);
            var wrongHostBudget = WithDeadline(offer, now, 90_000);
            Assert.Equal(ManagerReplyKind.Refused, ledger.OfferManager(wrongHostBudget, now).Outcome);
            offer = beyondLease with { Deadline = expires };
            var nativeDigest = new string('E', 64);
            var ingress = TimeSpan.FromMinutes(14);
            var digest = ServerApp.TuningDeadlineDigest(nativeDigest, ingress, acquire);
            Assert.NotEqual(digest, ServerApp.TuningDeadlineDigest(nativeDigest, ingress, acquire with { ManagedOperationTimeoutMs = 90_000 }));
            Assert.NotEqual(digest, ServerApp.TuningDeadlineDigest(nativeDigest, ingress, acquire with
                { Authority = acquire.Authority with { Generation = acquire.Authority.Generation + 1 } }));
            Assert.NotEqual(digest, ServerApp.TuningDeadlineDigest(nativeDigest, ingress.Add(TimeSpan.FromSeconds(1)), acquire));
        }
        if (hostTimeout is null)
        {
            var expires = acquire.Expires!.Value;
            var lateLegacy = offer with { Deadline = expires.AddTicks(1) };
            var predecessorDigest = fixture.Store.Read()?.Digest;
            Assert.Null(lateLegacy.HostDeadline);
            Assert.True(lateLegacy.IsValid());
            Assert.Equal(ManagerReplyKind.Refused, ledger.OfferManager(lateLegacy, expires.AddSeconds(-1)).Outcome);
            Assert.Equal(predecessorDigest, fixture.Store.Read()?.Digest);
            offer = offer with { Deadline = expires };
        }
        Assert.Equal(TuningBrokerOutcome.Held, ledger.ReadTuning(acquire).Outcome);
        Assert.Equal(ManagerReplyKind.Refused, ledger.OfferManager(offer with { Tuning = wrongOriginal }, now).Outcome);
        Assert.Equal(ManagerReplyKind.Unknown, ledger.ReconcileManager(offer).Outcome);
        Assert.Equal(ManagerReplyKind.Refused, ledger.OfferManager(offer with { BodyDigest = new string('A', 64) }, now).Outcome);
        Assert.Equal(ManagerReplyKind.Accepted, ledger.OfferManager(offer, now).Outcome);
        if (hostTimeout is null)
        {
            // Model a legacy broker head that had already accepted this longer exact deadline.
            var store = fixture.Open();
            var head = Assert.IsType<ServingBrokerSnapshot>(store.Read());
            var window = Assert.IsType<ManagerOperationWindow>(head.Record.ManagerOperations);
            var pending = Assert.Single(window.Records);
            offer = offer with { Deadline = offer.Deadline.AddTicks(1) };
            Assert.True(store.TryAdvance(head, head.Record with
            {
                Revision = head.Record.Revision + 1,
                Predecessor = head.Digest,
                ManagerOperations = window with { Records = [pending with { Offer = offer }] },
            }));
            ledger = fixture.Ledger();
            Assert.Equal(offer, ledger.ReconcileManager(offer).Disposition?.Offer);
        }
        Assert.Equal(ManagerReplyKind.Known, ledger.OfferManager(offer, now).Outcome);
        Assert.True(ledger.TryBeginManagerEffect(offer, now));
        var writer = Assert.IsType<ServingBrokerSnapshot>(fixture.Store.Read()).Record.ApplicationWriter;
        var invocation = new VerifiedInstanceInvocation(fixture.Binding.Route, offer.Operation,
            EngineRuntime.Combine(offer.Recipe.Endpoint, "chat/completions"),
            VerifiedInstanceInvocation.IssueSequence(), writer, binding);
        var before = Assert.IsType<ServingBrokerSnapshot>(fixture.Store.Read());
        using var invalidHandle = new SafeFileHandle(-1, ownsHandle: false);
        var backend = new ServingBackendEndpoint(new("127.0.0.1", 1), invalidHandle, new(0, 0), new(0, 0), new(0, 0),
            new(offer.Recipe.Model, offer.Recipe.Tier, 32_768, 1), new UnusedSocketEvidence());
        var issuer = new ServingBrokerIssuer(ledger, fixture.Binding, backend, offer.Recipe.Endpoint, new Lock(),
            static _ => true, static _ => true, TimeSpan.FromSeconds(1));
        // Any attempt to enter the physical connector would fail the UnusedSocketEvidence fixture.
        var checkout = await issuer.CheckoutVerifiedAsync(invocation with { Tuning = wrongOriginal }, CancellationToken.None);
        Assert.Equal(VerifiedCheckoutDisposition.Unknown, checkout.Disposition);
        Assert.Null(checkout.Grant);
        Assert.Equal(before.Digest, fixture.Store.Read()?.Digest);
        Assert.Null(ledger.ReadTuningOriginal(acquire, wrongOriginal.Request));
        var sample = StartUse(ledger, fixture.Binding, invocation);
        Assert.True(ledger.IsCurrentManagerDispatch(offer, now));
        var observation = idle with { Challenge = Guid.NewGuid(), Original = id };
        Assert.Null(ledger.ReserveTuningExchange(acquire, observation, now));
        Assert.True(ledger.MarkManagerResponseEnd(offer, now));
        Assert.Equal(ManagerReplyKind.Known, ledger.SignalManager(new(offer, ManagerDelivery.Delivered), now).Outcome);
        Assert.Null(ledger.ReserveTuningExchange(acquire, observation, now));
        Assert.True(ledger.Retire(sample, Terminal(sample.Accepted!)));
        Assert.Equal(sample.Id, ledger.ReadTuningOriginal(acquire, id)?.Use);
        var observe = JoinTune(ledger, fixture.Binding, acquire, observation, now);
        Assert.Equal(sample.Id, observe.Tuning?.OriginalUse);
        Assert.True(ledger.CompleteTuningExchange(observe, Terminal(observe.Accepted!), Idle(acquire, observation), null, now));
        Assert.Equal(TuningOriginalPhase.Retired, fixture.Ledger().ReadTuningOriginal(acquire, id)?.Phase);
    }

    [Theory(Timeout = 15_000)]
    [InlineData(1_000, "started-stream")]
    [InlineData(8_000, "started-stream")]
    [InlineData(8_000, "caller-disconnect")]
    [InlineData(8_000, "before-headers")]
    [InlineData(8_000, "before-headers-late-timer")]
    [InlineData(8_000, "held-admission-publication")]
    [InlineData(8_000, "started-stream-late-timer")]
    [InlineData(8_000, "held-upload")]
    [InlineData(8_000, "late-final-byte")]
    [InlineData(450_000, "queue-deadline")]
    public async Task WriterTuningCancelsTheClaimedHttpQueueAtTheEarlierCutoffWithoutDispatch(int ingressMs, string outcome)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        var ct = guard.Token;
        using var disk = new WriterJournalDisk();
        using var broker = new BrokerDiskFixture(slots: 1);
        using var managerKey = ManagerCertificate("deadline-tune-manager");
        using var writerKey = ManagerCertificate("deadline-tune-writer");
        var journal = disk.Open(1);
        var ledger = broker.Ledger();
        Assert.NotNull(ledger.BeginInitialProof(broker.Binding, observedOpen: false));
        OpenProbed(ledger, broker.Binding);
        var route = broker.Binding.Route;
        var authority = new ManagerAuthorityBinding(Guid.NewGuid(), route.HostGroup, route.EnrollmentGeneration, disk.Writer);
        Assert.True(ledger.BindManager(authority));
        var now = DateTimeOffset.UtcNow;
        var offer = ManagerUse(broker.Binding, authority, 1, now);
        var target = offer.Recipe;
        var lease = Tune(offer, now.AddMinutes(-9));
        var leaseMs = outcome == "queue-deadline" ? 400_000 : 2_000;
        var cutoffMs = Math.Min(ingressMs, leaseMs);
        var clock = new TuningHttpClock(lease.Expires!.Value.AddMilliseconds(-leaseMs));
        Assert.Equal(TuningBrokerOutcome.Pending, ledger.AcquireTuning(lease, now).Outcome);
        var idle = new TuningExchange(lease.Id, Guid.NewGuid(), TuningExchangeKind.Observe, null, null, 0);
        var idleUse = JoinTune(ledger, broker.Binding, lease, idle, now);
        Assert.True(ledger.CompleteTuningExchange(idleUse, Terminal(idleUse.Accepted!), Idle(lease, idle), null, now));
        var body = AirTunePromptFit.ChatBody(target.Model, "a controlled text input"u8.ToArray(), 512);
        var bodyDigest = TuningBrokerProtocol.Digest(body);
        var count = new TuningExchange(lease.Id, Guid.NewGuid(), TuningExchangeKind.Count, null, bodyDigest, body.Length);
        var countUse = JoinTune(ledger, broker.Binding, lease, count, now);
        Assert.True(ledger.CompleteTuningExchange(countUse, Terminal(countUse.Accepted!), null,
            new(bodyDigest, new string('D', 64), 1000, 512, 32_768, 8), now));

        var enrollment = new ManagerTuningEnrollment(target.Engine, target.Model, target.Tier, target.PlanDigest, lease.CapabilitySha256);
        var settings = new ManagerServingSettings(authority, "127.0.0.1", 0, writerKey.GetCertHashString(HashAlgorithmName.SHA256),
            Tuning: enrollment);
        var original = Guid.NewGuid();
        var claims = 0;
        var service = new AdoptionManager(ledger, new(authority, 0, 0, route, target, 0, 1, 32_768, 1,
            ManagedOperationTimeoutMs: 300_000), tune: Claim);
        await using var manager = ManagerTransportServer.Build(settings, managerKey, service);
        await manager.StartAsync(ct);
        using var client = new AuthenticatedRemoteHostClient(ManagerAddress(manager.Services),
            managerKey.GetCertHashString(HashAlgorithmName.SHA256), authority, writerKey);
        var host = new InProcessHostManager([], remotes: [new(authority, [target], client)]);
        var engine = new EngineDefinition
        {
            Name = target.Engine, Endpoint = target.Endpoint, ModelsEndpoint = "/v1/models", LifecycleOwner = EngineLifecycleOwner.External,
            Catalog = new Dictionary<string, EngineModelDefinition>(StringComparer.Ordinal)
            {
                [target.Model] = new() { Name = target.Model, Profile = target.Tier,
                    ServingProfiles = [new() { Name = target.Tier, MaxContext = 32_768, MaxSlots = 1 }] },
            },
        };
        using var policyStore = await OwnedPolicyStore.OpenAsync(Path.Combine(disk.Scope.AuthorityDirectory, "deadline-policy"),
            new OwnedPrivatePolicyTests.Authority(), initialize: true, ct);
        var root = new VerifiedInferenceScope("owner", OwnedInferencePermission.Inference, newRootIntent: "root");
        var group = Assert.IsType<OwnedPolicyGroup>(await policyStore.ResolveAsync(root, null, mayCreate: true, ct));
        var scope = new VerifiedInferenceScope(group.Owner, OwnedInferencePermission.Inference | OwnedInferencePermission.Tune,
            existingGroup: group.Group);
        var composition = new OwnedPrivateServerComposition(policyStore,
            [new(target.Engine, target.Endpoint, "/v1/models", "/props", PrivateDestinationCapability.Chat)], (_, _) => ValueTask.FromResult<VerifiedInferenceScope?>(scope));
        var config = new RouterConfig { OwnedPrivatePolicy = true, AutoSwitch = false,
            Engines = new Dictionary<string, EngineDefinition>(StringComparer.Ordinal) { [engine.Name] = engine } };
        using var direct = new TcpListener(IPAddress.Loopback, 0);
        using var peer = new TcpListener(IPAddress.Loopback, 0);
        direct.Start();
        peer.Start();
        var directPort = ((IPEndPoint)direct.LocalEndpoint).Port;
        var peerPort = ((IPEndPoint)peer.LocalEndpoint).Port;
        direct.Stop();
        peer.Stop();
        var ingress = new ProtectedIngressWriter(new(disk.Scope, new("127.0.0.1", directPort), new("127.0.0.1", peerPort),
            Guid.NewGuid(), managerKey.GetCertHashString(HashAlgorithmName.SHA256), ingressMs, 0, []), writerKey,
            RemoteManagerProtocol.MaximumBody, () => journal);
        using var tuning = new ProtectedWriterTuning(new(group.Owner, group.Group, enrollment), authority, target, client);
        await using var app = ServerApp.Build([], null, config, clock, hostManager: host, ownedComposition: composition,
            startDispatcher: false, protectedIngress: ingress, routerClock: clock, tuning: tuning);
        var router = app.Services.GetRequiredService<RouterCore>();
        var credential = VerifiedDispatchCredential.Capture(engine, resolvedKey: null, epoch: 1);
        var resident = new VerifiedDispatchResident(target, route, 32_768, 32_768, 1, target.Endpoint, credential, client);
        Assert.True(host.Admission.PublishRemoteVerified(resident, () => true, duringTransition: false, null));
        Assert.True(router.TryFenceTuning(lease, new(group, scope, PrivateDestinationCapability.Chat)));
        Assert.True(journal.RegisterTuning(lease));
        var expectedCutoff = clock.GetUtcNow().AddMilliseconds(cutoffMs);
        var holdPublication = outcome == "held-admission-publication";
        var expireBeforeHeaders = holdPublication || outcome is "before-headers" or "before-headers-late-timer";
        var releasePublication = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var enqueued = new TaskCompletionSource<RouterTicket>(TaskCreationOptions.RunContinuationsAsynchronously);
        router.BeforeEnqueueEligibilityForTests = ticket =>
        {
            enqueued.TrySetResult(ticket);
            if (expireBeforeHeaders) clock.AdvanceTo(cutoffMs, fireTimers: outcome != "before-headers-late-timer");
            if (holdPublication) releasePublication.Task.WaitAsync(ct).GetAwaiter().GetResult();
        };
        await app.StartAsync(ct);

        var writerPin = writerKey.GetCertHashString(HashAlgorithmName.SHA256);
        using var handler = new SocketsHttpHandler { SslOptions = new()
        {
            RemoteCertificateValidationCallback = (_, cert, _, _) => cert?.GetCertHashString(HashAlgorithmName.SHA256) == writerPin,
        } };
        using var http = new HttpClient(handler, disposeHandler: false) { BaseAddress = new($"https://127.0.0.1:{directPort}") };
        using var packet = new MemoryStream();
        await BoundedJsonFrame.WriteAsync(packet,
            new(WriterTuningAction.Start, lease.Id, target.Engine, target.Model, target.Tier, target.PlanDigest, Guid.Empty, original, body.Length),
            TuningTransportJson.Default.WriterTuningRequest, RemoteManagerProtocol.MaximumMetadata, ct);
        if (outcome is "held-upload" or "late-final-byte")
        {
            using var tcp = new TcpClient();
            await tcp.ConnectAsync(IPAddress.Loopback, directPort, ct);
            await using var tls = new SslStream(tcp.GetStream());
            await tls.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
            {
                TargetHost = "127.0.0.1",
                RemoteCertificateValidationCallback = (_, cert, _, _) => cert?.GetCertHashString(HashAlgorithmName.SHA256) == writerPin,
            }, ct);
            var headers = FormattableString.Invariant($"POST {WriterTuningRequest.Path} HTTP/1.1\r\nHost: 127.0.0.1:{directPort}\r\nContent-Type: application/octet-stream\r\nContent-Length: {packet.Length + body.Length}\r\nConnection: close\r\n\r\n");
            await tls.WriteAsync(Encoding.ASCII.GetBytes(headers), ct);
            await tls.WriteAsync(packet.ToArray(), ct);
            await tls.WriteAsync(body.AsMemory(0, body.Length - 1), ct);
            await tls.FlushAsync(ct);
            // The shorter timer can be installed only after valid Start metadata was consumed.
            await WaitForTimerAsync(cutoffMs);
            var notifyTimer = outcome == "held-upload";
            clock.AdvanceTo(cutoffMs, fireTimers: notifyTimer);
            if (!notifyTimer)
            {
                await tls.WriteAsync(body.AsMemory(body.Length - 1), ct);
                await tls.FlushAsync(ct);
            }
            using var reader = new StreamReader(tls, leaveOpen: true);
            Assert.StartsWith("HTTP/1.1 408 ", await reader.ReadLineAsync(ct));
            Assert.Contains("deadline_exceeded", await reader.ReadToEndAsync(ct), StringComparison.Ordinal);
            Assert.Equal(0, Volatile.Read(ref claims));
            Assert.Equal(0, service.Effects);
            Assert.False(enqueued.Task.IsCompleted);
            Assert.Empty(journal.Read().Tickets);
            Assert.Null(ledger.ReadTuningOriginal(lease, original));
            return;
        }

        await packet.WriteAsync(body, ct);
        using var request = new HttpRequestMessage(HttpMethod.Post, WriterTuningRequest.Path) { Content = new ByteArrayContent(packet.ToArray()) };
        request.Content.Headers.ContentType = new("application/octet-stream");
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(ct);
        using var response = await SendSampleAsync();
        var ticket = await enqueued.Task.WaitAsync(ct);
        Assert.Equal(expectedCutoff, Assert.Single(journal.Read().Tickets).Deadline);
        if (expireBeforeHeaders)
        {
            var streamFlush = Assert.IsType<TaskCompletionSource<bool>>(ticket.WriterStreamFlush);
            try
            {
                Assert.Equal(HttpStatusCode.RequestTimeout, response.StatusCode);
                using var error = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(ct));
                Assert.Equal("deadline_exceeded", error.RootElement.GetProperty("error").GetProperty("code").GetString());
                if (holdPublication)
                {
                    Assert.False(response.Headers.Contains("X-Inference-Ticket"));
                    Assert.False(ticket.WriterAdmission!.Task.IsCompleted);
                    Assert.False(streamFlush.Task.IsCompleted);
                }
            }
            finally { releasePublication.TrySetResult(); }
            Assert.False(await streamFlush.Task.WaitAsync(ct));
            Assert.Equal(0, Assert.IsType<HttpStreamDelivery>(ticket.HttpDelivery).ReservedBytes);
        }
        else
        {
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Equal(TicketState.Queued, ticket.State);
            await using var stream = await response.Content.ReadAsStreamAsync(ct);
            using var reader = new StreamReader(stream, leaveOpen: true);
            Assert.StartsWith(": [router keepalive seq=0", await reader.ReadLineAsync(ct));
            Assert.Equal("", await reader.ReadLineAsync(ct));
            var remainingBody = reader.ReadToEndAsync(caller.Token);
            if (outcome == "queue-deadline")
            {
                clock.AdvanceTo(299_999);
                Assert.False(remainingBody.IsCompleted);
                Assert.Equal(TicketState.Queued, ticket.State);
                clock.AdvanceTo(300_000);
                var terminal = await remainingBody.WaitAsync(ct);
                Assert.Contains("deadline_exceeded", terminal, StringComparison.Ordinal);
                Assert.Equal(1, terminal.Split("data: [DONE]", StringSplitOptions.None).Length - 1);
            }
            else if (outcome == "caller-disconnect")
            {
                clock.AdvanceTo(500);
                Assert.False(remainingBody.IsCompleted);
                await caller.CancelAsync();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => remainingBody);
                response.Dispose();
            }
            else
            {
                clock.AdvanceTo(cutoffMs - 1);
                Assert.False(remainingBody.IsCompleted);
                if (outcome == "started-stream-late-timer")
                {
                    await WaitForTimerAsync(4_000);
                    var heartbeat = clock.CaptureCallback(TimeSpan.FromSeconds(4).Ticks);
                    clock.AdvanceTo(4_000, fireTimers: false);
                    heartbeat();
                }
                else clock.AdvanceTo(cutoffMs);
                await Assert.ThrowsAnyAsync<IOException>(() => remainingBody.WaitAsync(ct));
            }
        }
        _ = await Record.ExceptionAsync(() => ticket.CompletionTask.WaitAsync(ct));
        var row = Assert.Single(journal.Read().Tickets);
        var absoluteQueueCheck = outcome is "before-headers-late-timer" or "queue-deadline";
        Assert.Equal(absoluteQueueCheck ? TicketState.Failed : TicketState.Cancelled, row.Terminal?.State);
        Assert.Equal(absoluteQueueCheck ? "deadline_exceeded" : "cancelled", row.Terminal?.Code);
        Assert.Null(row.SelectedEvent);
        Assert.Null(row.Dispatch);
        Assert.Equal(1, Volatile.Read(ref claims));
        Assert.Equal(0, service.Effects);
        Assert.Equal(TuningOriginalPhase.Claimed, ledger.ReadTuningOriginal(lease, original)?.Phase);

        async Task<HttpResponseMessage> SendSampleAsync()
        {
            try { return await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, caller.Token); }
            catch
            {
                releasePublication.TrySetResult();
                throw;
            }
        }

        async Task WaitForTimerAsync(int milliseconds)
        {
            var due = TimeSpan.FromMilliseconds(milliseconds).Ticks;
            while (!clock.HasTimerAt(due)) await Task.Delay(1, ct);
        }

        ManagerTuningReply Claim(ManagerTuningRequest command, ReadOnlyMemory<byte> _)
        {
            Interlocked.Increment(ref claims);
            Assert.Equal(ManagerTuningAction.Claim, command.Action);
            Assert.Equal(original, command.Original);
            Assert.Equal(bodyDigest, command.BodySha256);
            var claim = ledger.ClaimTuningOriginal(lease, original, bodyDigest, command.OutputAllowance, now);
            return new(TuningBrokerOutcome.Held, Original: Assert.IsType<TuningOriginal>(claim));
        }
    }

    private sealed class TuningHttpClock(DateTimeOffset origin) : ReadinessDeadlineTests.ManualClock
    {
        public override DateTimeOffset GetUtcNow() => origin + TimeSpan.FromTicks(GetTimestamp());
    }

    [Theory(Timeout = 15_000)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WriterTuningUsesTheHeldLeaseWhenAnInventoryReadWithdrawsTheResident(bool knownDrift)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        var ct = timeout.Token;
        using var disk = new WriterJournalDisk();
        using var broker = new BrokerDiskFixture(slots: 1);
        using var managerKey = ManagerCertificate("tune-manager");
        using var writerKey = ManagerCertificate("tune-writer");
        using var adoptionKey = ManagerCertificate("tune-adoption");
        var journal = disk.Open(1);
        var ledger = broker.Ledger();
        Assert.NotNull(ledger.BeginInitialProof(broker.Binding, observedOpen: false));
        OpenProbed(ledger, broker.Binding);
        var route = broker.Binding.Route;
        var authority = new ManagerAuthorityBinding(Guid.NewGuid(), route.HostGroup, route.EnrollmentGeneration, disk.Writer);
        var now = DateTimeOffset.UtcNow;
        var target = ManagerUse(broker.Binding, authority, 1, now).Recipe;
        var signerPin = ManagerProofAuthentication.KeyDigest(adoptionKey);
        var signer = ManagerProofAuthentication.Open(adoptionKey, broker.Epoch, signerPin);
        Assert.True(ledger.BindManager(authority, signerPin));
        var enrollment = new ManagerTuningEnrollment(target.Engine, target.Model, target.Tier, target.PlanDigest, new string('B', 64));
        var settings = new ManagerServingSettings(authority, "127.0.0.1", 0, writerKey.GetCertHashString(HashAlgorithmName.SHA256),
            signerPin, Tuning: enrollment);
        var forwarded = 0;
        var nativeCounts = 0;
        await using var app = ManagerTransportServer.Build(settings, managerKey, new AdoptionManager(ledger, tune: Count), signer);
        await app.StartAsync(ct);
        using var client = new AuthenticatedRemoteHostClient(ManagerAddress(app.Services), managerKey.GetCertHashString(HashAlgorithmName.SHA256),
            authority, writerKey, signerPin);
        var host = new InProcessHostManager([], remotes: [new(authority, [target], client)]);
        var engine = new EngineDefinition
        {
            Name = target.Engine, Endpoint = target.Endpoint, ModelsEndpoint = "/v1/models",
            LifecycleOwner = EngineLifecycleOwner.External,
            Catalog = new Dictionary<string, EngineModelDefinition>(StringComparer.Ordinal)
            {
                [target.Model] = new()
                {
                    Name = target.Model, Profile = target.Tier,
                    ServingProfiles = [new() { Name = target.Tier, MaxContext = 32_768, MaxSlots = 1 }],
                },
            },
        };
        using var store = await OwnedPolicyStore.OpenAsync(Path.Combine(disk.Scope.AuthorityDirectory, "tune-policy"),
            new OwnedPrivatePolicyTests.Authority(), initialize: true, ct);
        var policy = new OwnedPrivatePolicy(store, [new(target.Engine, target.Endpoint, "/v1/models", "/props", PrivateDestinationCapability.Chat)]);
        var root = new VerifiedInferenceScope("owner", OwnedInferencePermission.Inference, newRootIntent: "root");
        var group = Assert.IsType<OwnedPolicyGroup>(await store.ResolveAsync(root, null, mayCreate: true, ct));
        var scope = new VerifiedInferenceScope("owner", OwnedInferencePermission.Inference | OwnedInferencePermission.Tune, existingGroup: group.Group);
        var authorized = new OwnedTicketPolicy(group, scope, PrivateDestinationCapability.Chat);
        var config = new RouterConfig { OwnedPrivatePolicy = true, AutoSwitch = false,
            Engines = new Dictionary<string, EngineDefinition>(StringComparer.Ordinal) { [engine.Name] = engine } };
        await using var router = new RouterCore(config, null, null, TimeProvider.System, hostManager: host,
            ownedPolicy: policy, protectedFixedPlacement: true, openWriterJournal: () => journal);
        var credential = VerifiedDispatchCredential.Capture(engine, resolvedKey: null, epoch: 1);
        var resident = new VerifiedDispatchResident(target, route, 32_768, 32_768, 1, target.Endpoint, credential, client);
        using var writer = new ProtectedWriterTuning(new(group.Owner, group.Group, enrollment), authority, target, client);
        var unavailable = await writer.ActAsync(router, journal, authorized, new(WriterTuningAction.Acquire,
            Guid.CreateVersion7(now), target.Engine, target.Model, target.Tier, target.PlanDigest, Guid.NewGuid()), [], ct);
        Assert.Equal(TuningBrokerOutcome.Refused, unavailable.Outcome);
        Assert.Null(journal.Read().Tuning);
        Assert.Equal(0, Volatile.Read(ref forwarded));
        Assert.True(host.Admission.PublishRemoteVerified(resident, () => true, duringTransition: false, null));
        var acquire = new TuningAcquire(Guid.CreateVersion7(now), new string('A', 64), authority, target, route, 1, enrollment.CapabilitySha256);
        Assert.True(router.TryFenceTuning(acquire, authorized));
        Assert.True(journal.RegisterTuning(acquire));
        Assert.Equal(TuningBrokerOutcome.Pending, ledger.AcquireTuning(acquire, now).Outcome);
        var idle = new TuningExchange(acquire.Id, Guid.NewGuid(), TuningExchangeKind.Observe, null, null, 0);
        var joined = JoinTune(ledger, broker.Binding, acquire, idle, now);
        Assert.True(ledger.CompleteTuningExchange(joined, Terminal(joined.Accepted!), Idle(acquire, idle), null, now));
        Assert.NotNull((await SubmitCountAsync(935)).Count);

        Assert.True(host.Admission.CloseVerified(resident));
        Assert.Null(router.ReadTuningResident(target, authorized));
        var whileInventoryMissing = await SubmitCountAsync(931);
        Assert.True(whileInventoryMissing.Outcome == TuningBrokerOutcome.Held && whileInventoryMissing.Count is not null,
            $"The exact count was not forwarded after inventory withdrawal ({whileInventoryMissing.Outcome}, {whileInventoryMissing.RefusalStage}).");
        Assert.Equal(2, Volatile.Read(ref forwarded));
        Assert.Equal(2, Volatile.Read(ref nativeCounts));
        Assert.False(host.Admission.ReadTuningAdvice(target.Engine, sample: null).Allowed);

        if (knownDrift)
        {
            var different = resident with { Credential = VerifiedDispatchCredential.Capture(engine, resolvedKey: null, epoch: 2) };
            Assert.True(host.Admission.PublishRemoteVerified(different, () => true, duringTransition: false, null));
            Assert.Equal(TuningRefusalStage.WriterResidentChanged, (await SubmitCountAsync(930)).RefusalStage);
            Assert.True(host.Admission.CloseVerified(different));
            Assert.Equal(TuningRefusalStage.WriterResidentChanged, (await SubmitCountAsync(930)).RefusalStage);
            Assert.Equal(2, Volatile.Read(ref forwarded));
            Assert.Equal(2, Volatile.Read(ref nativeCounts));
        }
        else
        {
            var stalePolicy = authorized with { Group = group with { Revision = group.Revision + 1 } };
            Assert.Equal(TuningRefusalStage.WriterPolicy, (await SubmitCountAsync(930, stalePolicy)).RefusalStage);
            Assert.Equal(2, Volatile.Read(ref forwarded));

            Assert.Equal(TuningBrokerOutcome.Draining, ledger.DrainTuning(acquire).Outcome);
            Assert.Null((await SubmitCountAsync(930)).Count);
            Assert.Equal(3, Volatile.Read(ref forwarded));
            Assert.Equal(2, Volatile.Read(ref nativeCounts));
            router.EndTuningFence(acquire, released: false);
            Assert.Equal(TuningBrokerOutcome.Refused, (await SubmitCountAsync(929)).Outcome);
            Assert.Equal(3, Volatile.Read(ref forwarded));
        }

        Task<ManagerTuningReply> SubmitCountAsync(int records, OwnedTicketPolicy? callerPolicy = null)
        {
            var prompt = new AirTuneTextGenerator(new string('0', 64), target.Tier, 1, 0, 1).Candidate(records, 0);
            var body = AirTunePromptFit.ChatBody(target.Model, prompt, 512);
            return writer.ActAsync(router, journal, callerPolicy ?? authorized, new(WriterTuningAction.Count, acquire.Id,
                target.Engine, target.Model, target.Tier, target.PlanDigest, Guid.NewGuid(), BodyLength: body.Length), body, ct);
        }

        ManagerTuningReply Count(ManagerTuningRequest request, ReadOnlyMemory<byte> body)
        {
            Interlocked.Increment(ref forwarded);
            Assert.Equal(ManagerTuningAction.Count, request.Action);
            Assert.Equal(512, TuningBrokerProtocol.ReadTextAllowance(body, target.Model));
            Assert.Equal(TuningBrokerProtocol.Digest(body.Span), request.BodySha256);
            var exchange = new TuningExchange(request.Acquire.Id, request.Challenge, TuningExchangeKind.Count, null,
                request.BodySha256, request.BodyLength);
            if (ledger.ReadTuning(request.Acquire).Outcome != TuningBrokerOutcome.Held)
                return new(TuningBrokerOutcome.Draining);
            var joined = JoinTune(ledger, broker.Binding, request.Acquire, exchange, DateTimeOffset.UtcNow);
            Interlocked.Increment(ref nativeCounts);
            var receipt = new TuningCountReceipt(request.BodySha256!, new string('C', 64), 32_128, 512, 32_768, 8);
            Assert.True(ledger.CompleteTuningExchange(joined, Terminal(joined.Accepted!), null, receipt, DateTimeOffset.UtcNow));
            return new(TuningBrokerOutcome.Held, Count: receipt);
        }
    }

    [Fact(Timeout = 15_000)]
    public async Task BrokerTuningAcceptsTheStockNativeFixtureCountShapesThroughTheFirstOriginalClaim()
    {
        if (!OperatingSystem.IsLinux()) return;
        const string model = "deepseek-v4.1-flash-1017-iq2-xxs";
        const int cap = 131_072;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        var ct = timeout.Token;
        var script = Path.Combine(AppContext.BaseDirectory, "CommissionedProcess", "sockets.py");
        using var renderer = Assert.IsType<Process>(Process.Start(new ProcessStartInfo("python3")
        {
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            ArgumentList = { "-I", script, "render-count", "32768" },
        }));
        using var fixture = new BrokerDiskFixture(slots: 1);
        var ledger = OpenManagerLedger(fixture, out var authority);
        var now = DateTimeOffset.UtcNow;
        var offer = ManagerUse(fixture.Binding, authority, 1, now);
        var acquire = Tune(offer with { Recipe = offer.Recipe with { Model = model, Tier = "32k" } }, now);
        Assert.Equal(TuningBrokerOutcome.Pending, ledger.AcquireTuning(acquire, now).Outcome);
        var idle = new TuningExchange(acquire.Id, Guid.NewGuid(), TuningExchangeKind.Observe, null, null, 0);
        var initial = JoinTune(ledger, fixture.Binding, acquire, idle, now);
        Assert.True(ledger.CompleteTuningExchange(initial, Terminal(initial.Accepted!), Idle(acquire, idle), null, now));
        var probes = new List<(int Bytes, int Tokens)>();
        var prefixDigests = new HashSet<string>(StringComparer.Ordinal);
        try
        {
            var prompt = await AirTunePromptFit.FitAsync(new(new string('0', 64), "32k", 1, 0, 1),
                model, 512, 32_097, 32_128, CountAsync, ct, cap);
            var fitted = Assert.IsType<FittedTunePrompt>(prompt);
            Assert.Equal<(int, int)>([(65_126, 32_036), (97_999, 48_241), (81_527, 40_121), (73_291, 36_061)], probes.Take(4));
            Assert.Equal((65_336, 32_140), probes[8]);
            Assert.Equal(32_128, fitted.Tokens);
            Assert.NotNull(ledger.ClaimTuningOriginal(acquire, Guid.NewGuid(), TuningBrokerProtocol.Digest(fitted.Body), 512, now));
        }
        finally
        {
            renderer.StandardInput.Close();
            await renderer.WaitForExitAsync(ct);
        }
        Assert.Equal(0, renderer.ExitCode);

        async Task<int> CountAsync(byte[] body, CancellationToken token)
        {
            Assert.InRange(body.Length, 1, cap);
            Assert.Equal(512, TuningBrokerProtocol.ReadTextAllowance(body, model));
            await renderer.StandardInput.WriteLineAsync(Encoding.UTF8.GetString(body).AsMemory(), token);
            await renderer.StandardInput.FlushAsync(token);
            var json = Assert.IsType<string>(await renderer.StandardOutput.ReadLineAsync(token));
            var receipt = Assert.IsType<TuningCountReceipt>(JsonSerializer.Deserialize(Encoding.UTF8.GetBytes(json),
                TuningTransportJson.Default.TuningCountReceipt));
            var exact = new TuningExchange(acquire.Id, Guid.NewGuid(), TuningExchangeKind.Count, null,
                TuningBrokerProtocol.Digest(body), body.Length);
            if (probes.Count < 9) Assert.True(prefixDigests.Add(exact.BodySha256!));
            var use = JoinTune(ledger, fixture.Binding, acquire, exact, now);
            Assert.True(ledger.CompleteTuningExchange(use, Terminal(use.Accepted!), null, receipt, now));
            probes.Add((body.Length, receipt.PromptTokens));
            return receipt.PromptTokens;
        }
    }

    [Fact]
    public void BrokerTuningAcquisitionSurvivesUnknownPublicationAndLateAbsentTombstone()
    {
        using var fixture = new BrokerDiskFixture(slots: 1);
        var ledger = OpenManagerLedger(fixture, out var authority);
        var now = DateTimeOffset.UtcNow;
        var offer = ManagerUse(fixture.Binding, authority, 1, now);
        var acquire = Tune(offer, now);
        fixture.Head.LoseReadbackOnCommit = true;
        Assert.Equal(TuningBrokerOutcome.Unknown, ledger.AcquireTuning(acquire, now).Outcome);
        fixture.Head.LoseReadback = false;
        ledger = fixture.Ledger();
        Assert.Equal(TuningBrokerOutcome.Pending, ledger.ReadTuning(acquire).Outcome);
        Assert.Equal(TuningBrokerOutcome.Pending, ledger.AcquireTuning(acquire, now).Outcome);
        Assert.Equal(ManagerReplyKind.Refused, ledger.OfferManager(offer, now).Outcome);

        var absent = acquire with { Id = Guid.CreateVersion7(now) };
        Assert.Equal(TuningBrokerOutcome.Released, ledger.FenceAbsentTuning(absent, now).Outcome);
        Assert.Equal(TuningBrokerOutcome.Released, ledger.AcquireTuning(absent, now).Outcome);
        Assert.Equal(TuningBrokerOutcome.Pending, ledger.ReadTuning(acquire).Outcome);
        var downgrade = Assert.IsType<ServingBrokerSnapshot>(fixture.Store.Read());
        using var json = JsonDocument.Parse(JsonSerializer.SerializeToUtf8Bytes(downgrade.Record,
            ServingBrokerRecordJsonContext.Default.ServingBrokerRecord));
        Assert.Equal(2, json.RootElement.GetProperty("FormatVersion").GetInt32());
        Assert.True(json.RootElement.TryGetProperty("Tuning", out _));
    }

    [Fact]
    public void BrokerTuningAnExpiredAbsentAcquireRemainsFencedAfterClockRollback()
    {
        using var fixture = new BrokerDiskFixture(slots: 1);
        var ledger = OpenManagerLedger(fixture, out var authority);
        var now = DateTimeOffset.UtcNow.AddMinutes(-11);
        var acquire = Tune(ManagerUse(fixture.Binding, authority, 1, now), now);
        Assert.Equal(TuningBrokerOutcome.Released, ledger.FenceAbsentTuning(acquire, DateTimeOffset.UtcNow).Outcome);
        var reopened = fixture.Ledger();
        Assert.Equal(TuningBrokerOutcome.Refused, reopened.AcquireTuning(acquire, now).Outcome);
        var fresh = acquire with { Id = Guid.CreateVersion7(now.AddSeconds(1)) };
        Assert.Equal(TuningBrokerOutcome.Pending, reopened.AcquireTuning(fresh, now.AddSeconds(1)).Outcome);
    }

    [Fact(Timeout = 15_000)]
    public async Task CombinedWriterReplacementStopsHeldCountConnectAndFirstWrite()
    {
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var ct = stop.Token;
        using var fixture = new BrokerDiskFixture(slots: 1);
        using var key = ManagerCertificate("tune-delegation");
        var ledger = OpenManagerLedger(fixture, out var authority);
        var commercial = Guid.NewGuid();
        var delegation = new ManagerDelegationAuthority(commercial, ManagerProofAuthentication.KeyDigest(key));
        var settings = new ManagerServingSettings(authority, "127.0.0.1", 1, new string('A', 64), new string('B', 64),
            Delegation: delegation);
        Assert.True(ledger.BindManager(authority, settings.AdoptionSignerSha256, delegation));
        var gate = new ManagerWriterGate(settings, key, ledger);
        var now = DateTimeOffset.UtcNow;
        var old = Signed(1);
        var current = Signed(2);
        Assert.Equal(old.Grant, gate.Install(old));
        var before = old.Grant.Incarnation;
        var after = current.Grant.Incarnation;
        var offer = ManagerUse(fixture.Binding, authority, 1, now);
        var original = Tune(offer, now) with { OriginWriter = before };
        Assert.Equal(TuningBrokerOutcome.Pending, ledger.AcquireTuning(original, now).Outcome);
        CompleteIdle(original, before, draining: false);
        var count = new TuningExchange(original.Id, Guid.NewGuid(), TuningExchangeKind.Count, null, offer.BodyDigest, offer.BodyLength);
        var reserved = Assert.IsType<ServingBrokerUse>(ledger.ReserveTuningExchange(original, count, now, before));
        var issued = Assert.IsType<ServingBrokerUse>(ledger.Issue(reserved));
        Assert.True(ledger.MayConnectTuningExchange(issued, now));

        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var oldSocket = new Socket(SocketType.Stream, ProtocolType.Tcp);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var heldConnect = CompleteLateConnectAsync();
        using var joinedClient = new TcpClient();
        await joinedClient.ConnectAsync((IPEndPoint)listener.LocalEndpoint, ct);
        using var joinedPeer = await listener.AcceptTcpClientAsync(ct);
        using var oldStream = new ServingBackendConnection.TuningFirstWriteStream(joinedClient.GetStream(),
            start => gate.StartTuningEffect(before, start));

        Assert.Equal(current.Grant, gate.Install(current));
        release.SetResult();
        await Assert.ThrowsAsync<ServingEffectFencedException>(() => heldConnect);
        Assert.False(listener.Pending());
        await Assert.ThrowsAsync<ServingEffectFencedException>(async () => await oldStream.WriteAsync("old-count"u8.ToArray(), ct));
        joinedClient.Client.Shutdown(SocketShutdown.Send);
        Assert.Equal(0, await joinedPeer.GetStream().ReadAsync(new byte[16], ct));
        Assert.False(ledger.MayConnectTuningExchange(issued, now));
        Assert.Equal(TuningBrokerOutcome.Unknown, ledger.DrainTuning(original, before, now).Outcome);
        Assert.True(ledger.CancelBeforeConnect(issued));

        Assert.Equal(TuningBrokerOutcome.Draining, ledger.DrainTuning(original, after, now).Outcome);
        var idle = CompleteIdle(original, after, draining: true);
        Assert.Equal(TuningBrokerOutcome.Released, ledger.ReleaseTuning(original, idle, after, now).Outcome);
        var replacement = original with { Id = Guid.CreateVersion7(now), OriginWriter = after };
        Assert.Equal(TuningBrokerOutcome.Pending, ledger.AcquireTuning(replacement, now).Outcome);
        CompleteIdle(replacement, after, draining: false);
        var nextCount = count with { Lease = replacement.Id, Challenge = Guid.NewGuid() };
        var next = JoinTune(ledger, fixture.Binding, replacement, nextCount, now, after);
        Assert.True(ledger.MayWriteTuningExchange(next, now));
        using var newClient = new TcpClient();
        await gate.StartTuningEffect(after, () => newClient.ConnectAsync((IPEndPoint)listener.LocalEndpoint, ct));
        using var accepted = await listener.AcceptTcpClientAsync(ct);
        using var stream = new ServingBackendConnection.TuningFirstWriteStream(newClient.GetStream(),
            start => gate.StartTuningEffect(after, start));
        await stream.WriteAsync("current-count"u8.ToArray(), ct);
        var received = new byte[13];
        await accepted.GetStream().ReadExactlyAsync(received, ct);
        Assert.Equal("current-count"u8.ToArray(), received);

        async Task CompleteLateConnectAsync()
        {
            await release.Task.WaitAsync(ct);
            await gate.StartTuningEffect(before, () => oldSocket.ConnectAsync(listener.LocalEndpoint, ct));
        }

        Guid CompleteIdle(TuningAcquire acquisition, ManagerWriterIncarnation writer, bool draining)
        {
            var probe = new TuningExchange(acquisition.Id, Guid.NewGuid(), TuningExchangeKind.Observe, null, null, 0,
                DrainProbe: draining);
            var use = JoinTune(ledger, fixture.Binding, acquisition, probe, now, writer);
            var challenge = use.Tuning!.Challenge;
            Assert.True(ledger.CompleteTuningExchange(use, Terminal(use.Accepted!),
                Idle(acquisition, probe with { Challenge = challenge }), null, now));
            return challenge;
        }

        SignedManagerWriterGrant Signed(long epoch)
        {
            using var privateKey = key.GetECDsaPrivateKey()!;
            var grant = new ManagerWriterGrant(authority, new(epoch, ManagerWriterIncarnation.IngressFor(authority.Writer, epoch),
                commercial, Guid.NewGuid(), new string('D', 64)), settings.RouterLeafSha256, now.AddSeconds(-1), now.AddMinutes(1));
            return new(grant, Convert.ToBase64String(privateKey.SignHash(ManagerWriterGate.Digest(grant))));
        }
    }

    [Fact]
    public void UnresolvedTuningSocketSurvivesReopenAndRequiresExactNoWriteRetirement()
    {
        using var fixture = new BrokerDiskFixture(slots: 1);
        var ledger = OpenManagerLedger(fixture, out var authority);
        var now = DateTimeOffset.UtcNow;
        var offer = ManagerUse(fixture.Binding, authority, 1, now);
        var lease = Tune(offer, now);
        Assert.Equal(TuningBrokerOutcome.Pending, ledger.AcquireTuning(lease, now).Outcome);
        var idle = new TuningExchange(lease.Id, Guid.NewGuid(), TuningExchangeKind.Observe, null, null, 0);
        var use = JoinTune(ledger, fixture.Binding, lease, idle, now);
        Assert.True(ledger.CompleteTuningExchange(use, Terminal(use.Accepted!), Idle(lease, idle), null, now));
        var count = new TuningExchange(lease.Id, Guid.NewGuid(), TuningExchangeKind.Count, null, offer.BodyDigest, offer.BodyLength);
        var reserved = Assert.IsType<ServingBrokerUse>(ledger.ReserveTuningExchange(lease, count, now));
        fixture.Head.LoseReadbackOnCommit = true;
        Assert.Null(ledger.Issue(reserved));
        fixture.Head.LoseReadback = false;
        Assert.True(ledger.CancelTuningIssueBeforeConnect(reserved));

        var held = Assert.IsType<ServingBrokerUse>(ledger.ReserveTuningExchange(lease, count with { Challenge = Guid.NewGuid() }, now));
        var issued = Assert.IsType<ServingBrokerUse>(ledger.Issue(held));
        var request = new ServingHostSocketRequest(ServingBrokerIssuer.ServingIdentity(fixture.Binding), issued.Id, issued.Kind,
            null, new(1, 2), new(10, 12), new(11, 13), new("127.0.0.1", 1234), new("127.0.0.1", 5678), issued.Tuning);
        var accepted = new ServingHostAcceptedSocket(request, 500, 501, new string('A', 64));
        var reopened = fixture.Ledger();
        Assert.Equal(TuningBrokerOutcome.Draining, reopened.DrainTuning(lease).Outcome);
        Assert.Null(reopened.BeginInitialProof(fixture.Binding, observedOpen: true));
        Assert.Null(reopened.ReserveTuningExchange(lease, idle with { Challenge = Guid.NewGuid(), DrainProbe = true }, now));
        Assert.False(reopened.RetireUnboundTuningNoRequest(issued, Terminal(accepted)));
        var exact = Terminal(accepted) with { Kind = ServingHostTerminalKind.NoRequestWritten };
        Assert.False(reopened.RetireUnboundTuningNoRequest(issued, exact with
        {
            Socket = accepted with { Request = request with { UseId = Guid.NewGuid() } },
        }));

        // The first bind reached the anchor. A replacement reader recovers exactly that
        // accepted descriptor and cannot use an uncorrelated terminal to remove it.
        fixture.Head.LoseReadbackOnCommit = true;
        Assert.Null(reopened.BindAccepted(issued, accepted));
        fixture.Head.LoseReadback = false;
        Assert.Equal(accepted, fixture.Ledger().ReadTuningBinding(issued, accepted)?.Accepted);
        Assert.True(fixture.Ledger().RetireUnboundTuningNoRequest(issued, exact));
        Assert.Equal(TuningBrokerOutcome.Draining, reopened.ReadTuning(lease).Outcome);
        Assert.Null(reopened.BeginInitialProof(fixture.Binding, observedOpen: true));
    }

    [Fact]
    public void UnhealthyDrainBeyondTheReplayBudgetCanSettleAnExactAuxiliaryUseAfterReopening()
    {
        using var fixture = new BrokerDiskFixture(slots: 1);
        var ledger = OpenManagerLedger(fixture, out var authority);
        var now = DateTimeOffset.UtcNow;
        var ordinary = ManagerUse(fixture.Binding, authority, 1, now);
        var lease = Tune(ordinary, now);
        Assert.Equal(TuningBrokerOutcome.Pending, ledger.AcquireTuning(lease, now).Outcome);
        var probe = new TuningExchange(lease.Id, Guid.NewGuid(), TuningExchangeKind.Observe, null, null, 0);
        var baseline = JoinTune(ledger, fixture.Binding, lease, probe, now);
        Assert.True(ledger.CompleteTuningExchange(baseline, Terminal(baseline.Accepted!), Idle(lease, probe), null, now));
        Assert.Equal(TuningBrokerOutcome.Draining, ledger.DrainTuning(lease).Outcome);
        probe = probe with { DrainProbe = true };
        var used = new HashSet<Guid> { baseline.Tuning!.Challenge };
        for (var index = 0; index < TuningBrokerProtocol.ChallengeLimit + 1; index++)
        {
            probe = probe with { Challenge = Guid.NewGuid() };
            var malformed = JoinTune(ledger, fixture.Binding, lease, probe, now);
            Assert.True(used.Add(malformed.Tuning!.Challenge));
            Assert.False(ledger.CompleteTuningExchange(malformed, Terminal(malformed.Accepted!), null, null, now));
        }

        var accepted = JoinTune(ledger, fixture.Binding, lease, probe with { Challenge = Guid.NewGuid() }, now);
        Assert.True(used.Add(accepted.Tuning!.Challenge));
        var reopened = fixture.Ledger();
        Assert.Equal(TuningBrokerOutcome.Draining, reopened.ReadTuning(lease).Outcome);
        Assert.Equal(ManagerReplyKind.Refused, reopened.OfferManager(ordinary, now).Outcome);
        Assert.Null(reopened.ReserveTuningExchange(lease, probe, now));
        Assert.False(reopened.CompleteTuningExchange(accepted, Terminal(baseline.Accepted!), null, null, now));
        Assert.Equal(TuningBrokerOutcome.Draining, reopened.ReleaseTuning(lease, accepted.Tuning.Challenge).Outcome);
        Assert.False(reopened.CompleteTuningExchange(accepted, Terminal(accepted.Accepted!), null, null, now));

        var healthy = JoinTune(reopened, fixture.Binding, lease, probe, now);
        var challenge = healthy.Tuning!.Challenge;
        Assert.True(used.Add(challenge));
        Assert.True(reopened.CompleteTuningExchange(healthy, Terminal(healthy.Accepted!),
            Idle(lease, probe with { Challenge = challenge }), null, now));
        Assert.Equal(TuningBrokerOutcome.Draining, reopened.ReleaseTuning(lease, accepted.Tuning.Challenge).Outcome);
        Assert.Equal(TuningBrokerOutcome.Released, reopened.ReleaseTuning(lease, challenge).Outcome);
        Assert.Equal(1, reopened.ReadManagerInventory(authority, fixture.Binding.Route)?.Slots);
        Assert.Equal(ManagerReplyKind.Accepted, reopened.OfferManager(ordinary, now).Outcome);
    }

    [Fact]
    public void CombinedTuningDoesNotReuseCommercialOverflowOrAddLegacyWireFields()
    {
        Assert.Equal(128, (int)OwnedInferencePermission.CommercialOverflow);
        Assert.Equal(256, (int)OwnedInferencePermission.Tune);
        var group = Guid.NewGuid().ToString("N");
        var scope = new VerifiedInferenceScope("owner", OwnedInferencePermission.Inference | OwnedInferencePermission.CommercialInference |
            OwnedInferencePermission.CommercialOverflow, existingGroup: group);
        var target = new ManagerTuningEnrollment("managed", "model", "tier", new string('A', 64), new string('B', 64));
        Assert.False(new ProtectedWriterTuningGrant("owner", group, target).Allows(scope));
        using var fixture = new BrokerDiskFixture(slots: 1);
        _ = OpenManagerLedger(fixture, out var authority);
        var now = DateTimeOffset.UtcNow;
        var offer = ManagerUse(fixture.Binding, authority, 1, now);
        using var legacy = JsonDocument.Parse(JsonSerializer.SerializeToUtf8Bytes(offer, RemoteManagerJson.Default.ManagerOffer));
        Assert.False(legacy.RootElement.TryGetProperty("Tuning", out _));
        Assert.False(legacy.RootElement.TryGetProperty("Authorization", out _));
        var acquire = Tune(offer, now);
        Assert.True(new WriterTuningReservation(acquire, 1).IsValid(authority.Writer, 1, Guid.Empty));
        var commercial = Guid.NewGuid();
        var origin = new ManagerWriterIncarnation(1, ManagerWriterIncarnation.IngressFor(authority.Writer, 1), commercial,
            Guid.NewGuid(), new string('C', 64));
        var reservation = new WriterTuningReservation(acquire with { OriginWriter = origin }, 1);
        Assert.True(reservation.IsValid(authority.Writer, 2, commercial));
        Assert.False(reservation.IsValid(authority.Writer, 2, Guid.NewGuid()));
        Assert.False((reservation with { Epoch = 2 }).IsValid(authority.Writer, 2, commercial));
    }

    private static TuningAcquire Tune(ManagerOffer offer, DateTimeOffset now) =>
        new(Guid.CreateVersion7(now), new string('A', 64), offer.Authority, offer.Recipe, offer.Route!.Value,
            offer.CredentialEpoch, new string('B', 64));

    private static TuningIdleEvidence Idle(TuningAcquire acquire, TuningExchange exchange) =>
        new(exchange.Challenge, acquire.CapabilitySha256, new string('A', 64), 0, 0, 32_768, 1, acquire.Route.RouteIncarnation, ContextReserve: 8);

    private static ServingBrokerUse JoinTune(ServingBrokerLedger ledger, ServingBrokerBinding binding,
        TuningAcquire acquire, TuningExchange exchange, DateTimeOffset now, ManagerWriterIncarnation? writer = null)
    {
        var use = Assert.IsType<ServingBrokerUse>(ledger.ReserveTuningExchange(acquire, exchange, now, writer));
        var issued = Assert.IsType<ServingBrokerUse>(ledger.Issue(use));
        var request = new ServingHostSocketRequest(ServingBrokerIssuer.ServingIdentity(binding), use.Id, use.Kind,
            null, new(1, 2), new(10, 12), new(11, 13), new("127.0.0.1", 1234), new("127.0.0.1", 5678), issued.Tuning);
        return Assert.IsType<ServingBrokerUse>(ledger.BindAccepted(issued, new(request, 500, 501, new string('A', 64))));
    }
}
