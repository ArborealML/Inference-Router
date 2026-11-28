using System.Net;
using System.Text;
using System.Text.Json;
using Arboreal.InferenceRouter.Cli;
using Arboreal.InferenceRouter.Lifecycle;
using Arboreal.InferenceRouter.Server;

namespace Arboreal.InferenceRouter.Tests;

public sealed partial class HostClosedRouteStagingTests
{
    [StockProcessTheory(Timeout = 225_000)]
    [InlineData("air")]
    public async Task StockProcessTunesOneEnrolledResident(string executable)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(205));
        var ct = deadline.Token;
        var artifacts = StockProcessBinaries();
        var runner = Path.Combine(artifacts, executable);
        using var managerKey = new StockPeerKey("tuning-manager");
        using var managerRouterKey = new StockPeerKey("tuning-writer");
        using var signer = new StockPeerKey("tuning-manager-proof");
        using var independentKey = new StockPeerKey("independent-manager");
        using var independentSigner = new StockPeerKey("independent-manager-proof");
        using var independentFixture = new HostClosedRouteStagingTests();
        var writerFence = HostReservation.ProvisionEnrolled(StockPath("tuning-writer.reservation"), new("fixture-tuning-writer", 1));
        var managed = new StockManagerRole(Guid.NewGuid(), writerFence.Identity, 29215, managerRouterKey.Pin, managerKey,
            AdoptionKey: signer, TuningCapability: new string('D', 64), TerminalTimeoutMs: 25_000, ManagedOperationTimeoutMs: 600_000);
        var otherRole = new StockManagerRole(Guid.NewGuid(), writerFence.Identity, 29216, managerRouterKey.Pin, independentKey,
            AdoptionKey: independentSigner);

        await WithStockHostAsync(artifacts, alternate: false, managed, first =>
            independentFixture.WithStockHostAsync(artifacts, alternate: true, otherRole, second =>
                WithStockWriterHeadAsync(writerFence, (recovery, journal, _) => ExerciseAsync(first, second, recovery, journal), ct), ct,
                initialModel: QwenPairModel), ct);

        async Task ExerciseAsync(StockInstalledHost host, StockInstalledHost independent, ProtectedWriterRecovery recovery,
            Func<WriterJournalSnapshot?> writerJournal)
        {
            var firstPeer = Peer(host, managerKey, host.A);
            var secondPeer = Peer(independent, independentKey, independent.A);
            await using var firstManager = StockChild.Activate(0, [host.TerminalSocket], runner, "serve", "--commissioned", host.Authority);
            await using var secondManager = StockChild.Activate(0, [independent.TerminalSocket], runner, "serve", "--commissioned", independent.Authority);
            using var firstControl = new AuthenticatedRemoteHostClient(firstPeer.Endpoint, firstPeer.ManagerLeafSha256,
                firstPeer.Authority, managerRouterKey.Certificate);
            using var secondControl = new AuthenticatedRemoteHostClient(secondPeer.Endpoint, secondPeer.ManagerLeafSha256,
                secondPeer.Authority, managerRouterKey.Certificate);
            await WaitForManagerAsync(firstControl, firstManager, host, accepts: true, ct);
            await WaitForManagerAsync(secondControl, secondManager, independent, accepts: true, ct);
            var firstProfile = host.Seed.ProfileFor(host.A);
            var secondProfile = independent.Seed.ProfileFor(independent.A);
            var routerConfig = IngressRouterToml([(host.A.Key.Engine, host.A.Endpoint, host.A.Key.Model, firstProfile),
                (independent.A.Key.Engine, independent.A.Endpoint, independent.A.Key.Model, secondProfile)]);
            var tune = Assert.IsType<ManagerTuningEnrollment>(host.Manager?.Tuning);
            await WithStockIngressAsync(runner, writerFence, routerConfig,
                [IngressDestination(host.A.Key.Engine, host.A.Endpoint), IngressDestination(independent.A.Key.Engine, independent.A.Endpoint)],
                [firstPeer, secondPeer], managerRouterKey, ExerciseWriterAsync, ct, recovery: recovery, tune: tune);

            async Task ExerciseWriterAsync(HttpClient direct, HttpClient forwarded, IngressCaller caller, IngressCaller ordinary,
                IngressCutLink _, IngressRoles roles)
            {
                var countLog = host.ReceiptsA + ".tuning";
                var inputRoot = IngressDirectory("tuning-client");
                var configPath = Path.Combine(inputRoot, "router.toml");
                var hostPath = Path.Combine(inputRoot, "host.json");
                var proofPath = Path.Combine(inputRoot, "admission.json");
                var untrustedPath = Path.Combine(inputRoot, "untrusted.json");
                var endpoint = new UriBuilder("https", "127.0.0.1", roles.WriterSettings.Direct.Port).Uri;
                await File.WriteAllTextAsync(configPath, routerConfig, ct);
                await File.WriteAllBytesAsync(hostPath, JsonSerializer.SerializeToUtf8Bytes(new TuneHostRecord(1,
                    tune.RecipeSha256.ToLowerInvariant()), AirTuneRunJsonContext.Default.TuneHostRecord), ct);
                await File.WriteAllBytesAsync(proofPath, JsonSerializer.SerializeToUtf8Bytes(new TuneWriterEnrollment(1, endpoint,
                    roles.WriterKey.Pin, caller.Proof), TuneWriterEnrollmentJson.Default.TuneWriterEnrollment), ct);
                await File.WriteAllBytesAsync(untrustedPath, JsonSerializer.SerializeToUtf8Bytes(new TuneWriterEnrollment(1, endpoint,
                    roles.WriterKey.Pin, ordinary.Proof), TuneWriterEnrollmentJson.Default.TuneWriterEnrollment), ct);
                using (var negative = await RunToEndAsync("unenrolled", null, expectedExit: 1))
                    Assert.Equal("admission_unavailable", negative.RootElement.GetProperty("reason").GetString());
                using (var negative = await RunToEndAsync("ordinary-credential", untrustedPath, expectedExit: 1))
                    Assert.Equal("refused", negative.RootElement.GetProperty("status").GetString());
                Assert.Empty(File.ReadAllLines(countLog));
                Assert.Empty(File.ReadAllLines(host.ReceiptsA));

                var held = StockBody(host.A, "held-original-before-tuning");
                string heldTicket;
                using (var response = await IngressSendAsync(forwarded, HttpMethod.Post, "/v1/chat/completions", caller, ct, held, firstProfile.Profile))
                {
                    Assert.Equal(HttpStatusCode.OK, response.StatusCode);
                    await ValidateStockBufferedAsync(response, host.A.Key.Model, ct);
                    heldTicket = Assert.Single(response.Headers.GetValues(ProtectedIngressProtocol.Ticket));
                    await ReadStockBrokerAsync(host, record => HasIssuedUse(record, heldTicket), "ordinary physical use before tuning", ct,
                        firstManager, roles.Writer);
                    Assert.Equal("pending", await ReadWriterStateAsync(direct, heldTicket, ct));
                    using var refusal = await RunToEndAsync("busy", proofPath, expectedExit: 1);
                    Assert.Equal("admission_refused", refusal.RootElement.GetProperty("reason").GetString());
                    Assert.Empty(File.ReadAllLines(countLog));
                }
                Assert.Single(File.ReadAllLines(host.ReceiptsA));
                await File.WriteAllBytesAsync(host.Release, [], ct);
                await ReadStockBrokerAsync(host, record => FindDispatch(record, heldTicket) is { Retirement: ManagerRetirement.Retired },
                    "the broker's ordinary physical retirement", ct, firstManager, roles.Writer);
                await WaitForWriterRetirementAsync(direct, heldTicket);
                File.Delete(host.Release);

                await File.WriteAllTextAsync(host.Release + ".tuning-mode", "count-reserve-drift", ct);
                using (var invalid = await RunToEndAsync("reserve-drift", proofPath, expectedExit: 1))
                {
                    var evidence = invalid.RootElement;
                    var rejected = evidence.GetProperty("reason").GetString();
                    Assert.True(rejected == "measurement_evidence_unavailable",
                        $"Expected the reserve-drift rejection, received {rejected}. {NativePhaseCounts()}");
                    Assert.Equal("inconclusive", evidence.GetProperty("status").GetString());
                    Assert.Equal(JsonValueKind.Object, evidence.GetProperty("resident").ValueKind);
                    Assert.True(evidence.GetProperty("lease_released").GetBoolean());
                    Assert.Single(File.ReadAllLines(host.ReceiptsA));
                    var nativeCounts = ReadTuningLog("count");
                    Assert.True(nativeCounts.Length == 1, NativePhaseCounts());
                    var nativeCount = Assert.Single(nativeCounts);
                    Assert.Equal(nativeCount, Assert.Single(ReadTuningLog("count-received")));
                    Assert.Equal(nativeCount, Assert.Single(ReadTuningLog("count-reserve-drift")));
                }
                await File.WriteAllTextAsync(host.Release + ".tuning-mode", "malformed-release", ct);
                using var passed = await RunToEndAsync("singleton", proofPath, expectedExit: 0);
                var root = passed.RootElement;
                Assert.Equal("passed", root.GetProperty("status").GetString());
                Assert.True(root.GetProperty("lease_released").GetBoolean());
                var samples = root.GetProperty("samples");
                Assert.Equal(4, samples.GetArrayLength());
                Assert.All(samples.EnumerateArray(), sample =>
                {
                    Assert.Equal(1, sample.GetProperty("native").GetProperty("attempts").GetInt32());
                    Assert.True(sample.GetProperty("native").GetProperty("native_render_matches_count").GetBoolean());
                    Assert.True(sample.GetProperty("settlement").GetProperty("proved").GetBoolean());
                });
                var ends = ReadTuningLog("sample-end");
                Assert.Equal(4, ends.Length);
                var counts = ReadTuningLog("count");
                Assert.InRange(counts.Length, 5, TuningBrokerProtocol.CountLimit + 1);
                Assert.Single(ReadTuningLog("malformed-release"));
                Assert.All(ends, native => Assert.Contains(counts, count => count.Digest == native.Digest));
                var delivered = File.ReadAllLines(host.ReceiptsA);
                Assert.Equal(5, delivered.Length);
                var prepared = await ReadStockBrokerAsync(host, static record => record.Tuning is { Current: null, Released.Length: 2 },
                    "known release of the passing lease", ct, firstManager, roles.Writer);
                var lease = Assert.Single(prepared.Record.Tuning!.Released, entry =>
                    prepared.Record.ManagerOperations!.Records.Any(operation => operation.Offer.Tuning?.Lease == entry.Id));
                Assert.Equal(600_000, lease.ManagedOperationTimeoutMs);
                var offers = prepared.Record.ManagerOperations!.Records.Where(static entry => entry.Offer.Tuning is not null).ToArray();
                Assert.Equal(4, offers.Length);
                Assert.All(offers, entry =>
                {
                    Assert.Equal(ManagerRetirement.Retired, entry.Retirement);
                    var hostDeadline = Assert.IsType<ManagedOperationDeadline>(entry.Offer.HostDeadline);
                    Assert.Equal(600_000, hostDeadline.TimeoutMs);
                    Assert.True(entry.Offer.Deadline <= lease.Expires);
                    Assert.True(entry.Offer.Deadline - hostDeadline.IssuedAt <= TimeSpan.FromMilliseconds(roles.WriterSettings.DeadlineMs));
                });

                await File.WriteAllTextAsync(host.Release + ".tuning-mode", "stall", ct);
                var interruptedPath = Path.Combine(inputRoot, "interrupted.json");
                await using var interrupted = StartRun(interruptedPath, proofPath);
                await WaitAsync(() => ReadTuningLog("sample-begin").Length == 5,
                    "one interruptible native tuning original", ct, firstManager, roles.Writer, interrupted);
                await interrupted.InterruptAsync(ct);
                var waiting = IngressSendAsync(direct, HttpMethod.Post, "/v1/chat/completions", caller, ct,
                    StockBody(host.A, "ordinary-after-release"), firstProfile.Profile);
                using (var unrelated = await IngressSendAsync(direct, HttpMethod.Post, "/v1/chat/completions", caller, ct,
                           StockBody(independent.A, "independent-during-tuning"), secondProfile.Profile))
                {
                    Assert.Equal(HttpStatusCode.OK, unrelated.StatusCode);
                    await ValidateStockBufferedAsync(unrelated, independent.A.Key.Model, ct);
                }
                await WaitAsync(() => writerJournal()?.Tuning is { Draining: true, Released: false },
                    "interrupted original held behind its physical lease", ct, roles.Writer, firstManager);
                Assert.False(waiting.IsCompleted);
                Assert.Equal(6, File.ReadAllLines(host.ReceiptsA).Length);
                await File.WriteAllBytesAsync(host.Release, [], ct);
                Assert.Equal(1, await interrupted.WaitForExitAsync(ct));
                using (var evidence = JsonDocument.Parse(await File.ReadAllBytesAsync(interruptedPath, ct)))
                    Assert.NotEqual("passed", evidence.RootElement.GetProperty("status").GetString());
                using (var ordinaryResponse = await waiting.WaitAsync(ct))
                {
                    Assert.Equal(HttpStatusCode.OK, ordinaryResponse.StatusCode);
                    await ValidateStockBufferedAsync(ordinaryResponse, host.A.Key.Model, ct);
                    await WaitForWriterRetirementAsync(direct, Assert.Single(ordinaryResponse.Headers.GetValues(ProtectedIngressProtocol.Ticket)));
                }
                Assert.Equal(7, File.ReadAllLines(host.ReceiptsA).Length);
                Assert.Single(File.ReadAllLines(independent.ReceiptsA));
                Assert.Equal(5, ReadTuningLog("sample-begin").Length);
                Assert.Empty(host.Daemon.Effects);
                Assert.Empty(independent.Daemon.Effects);
                var writerIdentity = roles.Writer.Identity(0);
                var managerIdentity = firstManager.Identity(0);
                await RestartAndSettleCountAsync();
                await File.WriteAllLinesAsync(Path.Combine(artifacts, "protected-stock-tuning.proof"),
                    [writerIdentity, managerIdentity, secondManager.Identity(0),
                        "warmup=1 measured=3 native_attempts=4 upstream_originals=4 interrupted_originals=1",
                        "busy_zero_counts=true independent_progress=true physically_released=true ordinary_after_release=true",
                        "reserve_drift_zero_generation=true malformed_release_retried=true",
                        "writer_restart_held_count_settled=true original_domain_reopened=true unresolved_restart_fenced=true"], ct);

                async Task WaitForWriterRetirementAsync(HttpClient client, string ticket)
                {
                    using var settlement = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    settlement.CancelAfter(TimeSpan.FromSeconds(8));
                    while (await ReadWriterStateAsync(client, ticket, settlement.Token) != "retired")
                        await Task.Delay(TimeSpan.FromMilliseconds(25), settlement.Token);
                }

                async Task<string?> ReadWriterStateAsync(HttpClient client, string ticket, CancellationToken token)
                {
                    using var status = await IngressSendAsync(client, HttpMethod.Get, "/admin/tickets/" + ticket, caller, token);
                    Assert.Equal(HttpStatusCode.OK, status.StatusCode);
                    using var snapshot = JsonDocument.Parse(await status.Content.ReadAsByteArrayAsync(token));
                    return snapshot.RootElement.GetProperty("WriterPhysicalState").GetString();
                }

                async Task RestartAndSettleCountAsync()
                {
                    File.Delete(host.Release);
                    await File.WriteAllTextAsync(host.Release + ".tuning-mode", "hold-count", ct);
                    await using var abandoned = StartRun(Path.Combine(inputRoot, "abandoned-count.json"), proofPath);
                    await WaitAsync(() => ReadTuningLog("count-held").Length == 1, "accepted native count held before its terminal",
                        ct, firstManager, roles.Writer, abandoned);
                    var before = await ReadStockBrokerAsync(host, static record => record.Uses.Any(use => use is
                        { Kind: ServingBrokerUseKind.TuningCount, Accepted: not null }), "anchored accepted count",
                        ct, firstManager, roles.Writer);
                    var heldCount = Assert.Single(before.Record.Uses, use => use.Kind == ServingBrokerUseKind.TuningCount);
                    var acquire = Assert.IsType<TuningLease>(before.Record.Tuning?.Current).Acquire;
                    await roles.Writer.StopAsync();
                    var next = NextWriter(recovery);
                    var root = IngressDirectory("tuning-count-restored");
                    await WriterAssetsAsync(root, roles.WriterSettings with { Recovery = next }, routerConfig, roles.WriterKey, managerRouterKey, ct);
                    await using var current = StockChild.Start(runner, "serve", "--ingress-writer", root);
                    using var client = IngressClient(roles.WriterKey.Pin, roles.WriterSettings.Direct.Port);
                    await WaitForRouterAsync(client, current, ct);
                    await WaitAsync(() => writerJournal()?.Tuning is { Draining: true, Released: false } active &&
                        active.Acquire == acquire, "restored writer holding the accepted count behind its original fence", ct, current, firstManager);
                    await ReadStockBrokerAsync(host, record => record.Uses.Contains(heldCount),
                        "the same count socket remained charged across writer restart", ct, current, firstManager);
                    var eventHead = Assert.IsType<WriterJournalSnapshot>(writerJournal()).EventHead;
                    var resumed = IngressSendAsync(client, HttpMethod.Post, "/v1/chat/completions", caller, ct,
                        StockBody(host.A, "ordinary-after-count-recovery"), firstProfile.Profile);
                    await WaitAsync(() => writerJournal()?.Tickets.Any(row => row.AcceptedEvent > eventHead &&
                        row.Model == host.A.Key.Model && row is { SelectedEvent: null, Terminal: null }) == true,
                        "ordinary original queued without selection while its count remains physically held", ct, current, firstManager);
                    Assert.Equal(7, File.ReadAllLines(host.ReceiptsA).Length);
                    Assert.False(resumed.IsCompleted);
                    await File.WriteAllBytesAsync(host.Release, [], ct);
                    using (var response = await resumed.WaitAsync(ct))
                    {
                        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
                        await ValidateStockBufferedAsync(response, host.A.Key.Model, ct);
                        await WaitForWriterRetirementAsync(client, Assert.Single(response.Headers.GetValues(ProtectedIngressProtocol.Ticket)));
                    }
                    Assert.True(writerJournal()?.Tuning is { Released: true } ended && ended.Acquire == acquire);
                    Assert.Equal(8, File.ReadAllLines(host.ReceiptsA).Length);
                    Assert.Equal(5, ReadTuningLog("sample-begin").Length);
                    await File.WriteAllTextAsync(host.Release + ".tuning-mode", "stall", ct);
                    await RestartWithOutstandingAsync(current, next);
                }

                ProtectedWriterRecovery NextWriter(ProtectedWriterRecovery previous) => previous with { Epoch = previous.Epoch + 1,
                    IngressIdentity = ProtectedWriterRecovery.IdentityFor(writerFence.Identity, previous.Epoch + 1) };

                async Task RestartWithOutstandingAsync(StockChild priorWriter, ProtectedWriterRecovery priorRecovery)
                {
                    File.Delete(host.Release);
                    await using var outstanding = StartRun(Path.Combine(inputRoot, "abandoned.json"), proofPath);
                    await WaitAsync(() => ReadTuningLog("sample-begin").Length == 6, "native original at the restart cut",
                        ct, firstManager, priorWriter, outstanding);
                    var cut = await ReadStockBrokerAsync(host, static record => record.Uses.Any(use => use is
                        { Kind: ServingBrokerUseKind.Application, Accepted: not null, Invocation.Tuning: not null }),
                        "physically issued tuning socket", ct, firstManager, priorWriter);
                    var heldUse = Assert.Single(cut.Record.Uses, use => use is { Kind: ServingBrokerUseKind.Application, Invocation.Tuning: not null });
                    var lease = Assert.IsType<TuningLease>(cut.Record.Tuning?.Current).Acquire;
                    await priorWriter.StopAsync();
                    await firstManager.StopAsync();
                    File.Delete(host.TerminalSocket);
                    await using var replacementManager = StockChild.Activate(0, [host.TerminalSocket], runner, "serve", "--commissioned", host.Authority);
                    await WaitForManagerAsync(firstControl, replacementManager, host, accepts: false, ct);
                    var read = Assert.IsType<ManagerTuningReply>(await firstControl.TuneAsync(new(ManagerTuningAction.Read, lease,
                        Guid.Empty, heldUse.Invocation!.Value.Tuning!.Request), default, ct));
                    Assert.Equal(TuningOriginalPhase.Accepted, read.Original?.Phase);
                    var next = NextWriter(priorRecovery);
                    var root = IngressDirectory("tuning-restored");
                    await WriterAssetsAsync(root, roles.WriterSettings with { Recovery = next }, routerConfig, roles.WriterKey, managerRouterKey, ct);
                    await using var replacementWriter = StockChild.Start(runner, "serve", "--ingress-writer", root);
                    using var client = IngressClient(roles.WriterKey.Pin, roles.WriterSettings.Direct.Port);
                    await WaitForRouterAsync(client, replacementWriter, ct);
                    await WaitAsync(() => writerJournal()?.Tuning is { Draining: true, Released: false },
                        "restored writer's outstanding tuning fence", ct, replacementWriter, replacementManager);
                    using var unrelated = await IngressSendAsync(client, HttpMethod.Post, "/v1/chat/completions", caller, ct,
                        StockBody(independent.A, "independent-after-tune-crash"), secondProfile.Profile);
                    Assert.Equal(HttpStatusCode.OK, unrelated.StatusCode);
                    Assert.Equal(9, File.ReadAllLines(host.ReceiptsA).Length);
                    var retained = await ReadStockBrokerAsync(host, record => record.Uses.Contains(heldUse),
                        "unchanged physical use after manager replacement", ct, replacementManager, replacementWriter);
                    Assert.Equal(lease, retained.Record.Tuning?.Current?.Acquire);
                    await File.WriteAllBytesAsync(host.Release, [], ct);
                }

                async Task<JsonDocument> RunToEndAsync(string name, string? admission, int expectedExit)
                {
                    var output = Path.Combine(inputRoot, name + ".json");
                    await using var process = StartRun(output, admission);
                    var exit = await process.WaitForExitAsync(ct);
                    if (exit != expectedExit)
                    {
                        var failure = "No run artifact was written.";
                        if (File.Exists(output))
                        {
                            using var artifact = JsonDocument.Parse(await File.ReadAllBytesAsync(output, ct));
                            failure = artifact.RootElement.TryGetProperty("count_failure", out var count)
                                ? "Count failure " + count.GetRawText()
                                : FormattableString.Invariant($"Fitted bodies {artifact.RootElement.GetProperty("workload").GetArrayLength()}.");
                        }
                        Assert.Fail(FormattableString.Invariant(
                            $"The tuning process exited {exit}, expected {expectedExit}. {await process.ReadErrorsAsync()} {NativePhaseCounts()} {failure}"));
                    }
                    return JsonDocument.Parse(await File.ReadAllBytesAsync(output, ct));
                }

                StockChild StartRun(string output, string? admission) => StockChild.Start(runner,
                    ["tune", "run", "--config", configPath, "--engine", tune.Engine, "--model", tune.Model, "--profile", tune.Profile,
                        "--seed", new string('0', 64), "--max-concurrency", "1", "--host-record", hostPath, "--out", output,
                        .. admission is null ? [] : new[] { "--admission", admission }]);

                string NativePhaseCounts()
                {
                    var observed = ReadTuningLog("observe").Length;
                    var received = ReadTuningLog("count-received").Length;
                    var counted = ReadTuningLog("count").Length;
                    var started = ReadTuningLog("sample-begin").Length;
                    var drained = ReadTuningLog("drain-observe").Length;
                    var flushed = ReadTuningLog("count-response-flushed").Length;
                    var terminal = ReadTuningLog("count-terminal-sent").Length;
                    return FormattableString.Invariant(
                        $"Native observations {observed}, count bodies received {received}, count receipts {counted}, HTTP flushes {flushed}, native terminals sent {terminal}, generation starts {started}, drain observations {drained}.");
                }

                (string Id, string Digest)[] ReadTuningLog(string action)
                {
                    var rows = new List<(string Id, string Digest)>();
                    foreach (var line in File.ReadLines(countLog))
                    {
                        if (line.Length == 0 || line[^1] != '}') continue;
                        using var row = JsonDocument.Parse(line);
                        if (row.RootElement.GetProperty("action").GetString() == action)
                            rows.Add((row.RootElement.GetProperty("use").GetString()!, row.RootElement.GetProperty("sha256").GetString()!));
                    }
                    return [.. rows];
                }
            }
        }
    }
}
