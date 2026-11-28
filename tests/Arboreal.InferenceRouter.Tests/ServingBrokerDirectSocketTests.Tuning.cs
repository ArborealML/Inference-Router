using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using Arboreal.InferenceRouter.Cli;
using Arboreal.InferenceRouter.Server;
using Arboreal.InferenceRouter.Lifecycle;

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

    [Fact]
    public void BrokerTuningClaimBindsOriginalOfferSocketAndRetirementBeforeNativeRead()
    {
        using var fixture = new BrokerDiskFixture(slots: 1);
        var ledger = OpenManagerLedger(fixture, out var authority);
        var now = DateTimeOffset.UtcNow;
        var offer = ManagerUse(fixture.Binding, authority, 1, now);
        var acquire = Tune(offer, now);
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
        offer = offer with { Tuning = binding };
        Assert.Equal(ManagerReplyKind.Refused, ledger.OfferManager(offer with { BodyDigest = new string('A', 64) }, now).Outcome);
        Assert.Equal(ManagerReplyKind.Accepted, ledger.OfferManager(offer, now).Outcome);
        Assert.Equal(ManagerReplyKind.Known, ledger.OfferManager(offer, now).Outcome);
        Assert.True(ledger.TryBeginManagerEffect(offer, now));
        var writer = Assert.IsType<ServingBrokerSnapshot>(fixture.Store.Read()).Record.ApplicationWriter;
        var invocation = new VerifiedInstanceInvocation(fixture.Binding.Route, offer.Operation, offer.Recipe.Endpoint,
            VerifiedInstanceInvocation.IssueSequence(), writer, binding);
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
        try
        {
            var prompt = await AirTunePromptFit.FitAsync(new(new string('0', 64), "32k", 1, 0, 1),
                model, 512, 32_097, 32_128, CountAsync, ct, cap);
            var fitted = Assert.IsType<FittedTunePrompt>(prompt);
            Assert.Equal<(int, int)>([(65_126, 32_036), (97_999, 48_241), (81_527, 40_121), (73_291, 36_061)], probes.Take(4));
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
