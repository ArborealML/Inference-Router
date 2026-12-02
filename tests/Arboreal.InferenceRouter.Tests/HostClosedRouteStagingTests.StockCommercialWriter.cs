using System.Collections.Concurrent;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using Arboreal.InferenceRouter.Lifecycle;
using Arboreal.InferenceRouter.Server;

namespace Arboreal.InferenceRouter.Tests;

public sealed partial class HostClosedRouteStagingTests
{
    [StockProcessTheory(Timeout = 165_000)]
    [InlineData("air")]
    public async Task StockProcessCombinesManagedAndMeteredWriter(string executable)
    {
        Assert.Equal(0U, HeadReadV1Tests.EffectiveUid());
        using var cutoff = new CancellationTokenSource(TimeSpan.FromSeconds(145));
        var ct = cutoff.Token;
        var artifacts = StockProcessBinaries();
        var binary = Path.Combine(artifacts, executable);
        var writerFence = HostReservation.ProvisionEnrolled(StockPath("commercial-writer.reservation"), new("fixture-commercial-writer", 1));
        var forwarderFence = HostReservation.ProvisionEnrolled(StockPath("commercial-forwarder.reservation"), new("fixture-commercial-forwarder", 1));
        using var writerKey = new StockPeerKey("commercial-writer");
        using var forwarderKey = new StockPeerKey("commercial-forwarder");
        using var routerKey = new StockPeerKey("commercial-router");
        using var managerKey = new StockPeerKey("commercial-manager");
        using var adoptionKey = new StockPeerKey("commercial-adoption");
        using var delegator = new StockPeerKey("commercial-delegator");
        using var authorityTls = new StockPeerKey("commercial-authority");
        using var providerRoot = DirectChatTransportTests.CreateExternalRoot();
        using var providerTls = DirectChatTransportTests.CreateExternalLeaf(providerRoot, "localhost");
        await using var provider = new StockPaidCapture(providerTls);
        await using var authority = new DirectChatTransportTests.ExternalCommercialAuthority(StockPath("commercial-authority.sock"), authorityTls.Certificate)
        { ManagerGrantCertificate = delegator.Certificate };
        await authority.ChangeCredentialsAsync([new("fixture", "example", 1)], ct);
        var ports = IngressPorts(5);
        var role = new StockManagerRole(Guid.NewGuid(), writerFence.Identity, ports[0], routerKey.Pin, managerKey, adoptionKey,
            new(authority.Domain, ManagerProofAuthentication.KeyDigest(delegator.Certificate)), delegator);
        var terminalCut = new StockWriterTerminalCut();
        await WithStockHostAsync(artifacts, alternate: false, role, host => WithStockWriterHeadAsync(writerFence,
            (recovery, readJournal, head) => ExerciseAsync(host, recovery, readJournal, head), ct, terminalCut), ct);

        async Task ExerciseAsync(StockInstalledHost host, ProtectedWriterRecovery recovery, Func<WriterJournalSnapshot?> readJournal, StockChild head)
        {
            var peer = Peer(host, managerKey, host.A, host.B);
            var profileA = host.Seed.ProfileFor(host.A);
            var profileB = host.Seed.ProfileFor(host.B);
            Assert.NotEqual(host.A.Key.Engine, host.B.Key.Engine);
            await using var manager = StockChild.Activate(0, [host.TerminalSocket], binary, "serve", "--commissioned", host.Authority);
            using var control = new AuthenticatedRemoteHostClient(peer.Endpoint, peer.ManagerLeafSha256, peer.Authority, routerKey.Certificate);
            await WaitForManagerAsync(control, manager, host, accepts: true, ct);
            var configText = "auto_switch = true\n" + IngressRouterToml([(host.A.Key.Engine, host.A.Endpoint, host.A.Key.Model, profileA),
                (host.B.Key.Engine, host.B.Endpoint, host.B.Key.Model, profileB)]) +
                DirectChatTransportTests.MeteredDeclaration(provider.Endpoint, root: false) + """
                [commercial_provider.fixture.limits]
                account_limit = 1
                [commercial_provider.fixture.model.narrow]
                request_id = "request-narrow"
                served_id = "actual"
                equivalence = "fixture-revision"
                max_context = 1
                [logical_model.paid-shared]
                placements = [{engine = "fixture", model = "narrow"}, {engine = "fixture", model = "public"}]
                """;
            var config = RouterConfigLoader.Load(configText);
            var root = IngressDirectory("combined-writer");
            var callerOwner = "metered-owner";
            var permissions = OwnedInferencePermission.Inference | OwnedInferencePermission.Read |
                OwnedInferencePermission.Cancel | OwnedInferencePermission.CommercialInference;
            var spendingKey = RandomNumberGenerator.GetBytes(32);
            CommercialBudget[] budgets = [new("fixture-cap", new(CommercialScopeKind.Account, "example"), 100)];
            const string period = "fixture-period";
            var declaration = config.CommercialProviders["fixture"];
            var tariff = new CommercialTariff(declaration, "max_completion_tokens", 1024, 2, 12, 16, 2, 3);
            IngressCaller caller, freeOnly, readOnly, financialReader, inferenceOnly;
            IngressCaller? piInference = null;
            string unrelatedGroup;
            OwnedPolicyGroup group;
            Guid storeId;
            using (var policy = await OwnedPolicyStore.OpenWithGroupAuthorityAsync(Path.Combine(root, "policy"), authority.Policy,
                authority.Groups, initialize: true, ct))
            {
                group = Assert.IsType<OwnedPolicyGroup>(await policy.ResolveAsync(new(callerOwner, permissions, newRootIntent: "fixture-group"),
                    null, mayCreate: true, ct));
                storeId = policy.Identity;
                caller = Caller(permissions);
                freeOnly = Caller(permissions & ~OwnedInferencePermission.CommercialInference);
                readOnly = Caller(OwnedInferencePermission.Read);
                financialReader = Caller(OwnedInferencePermission.Read | OwnedInferencePermission.CommercialInference);
                inferenceOnly = Caller(OwnedInferencePermission.Inference);
                unrelatedGroup = Assert.IsType<OwnedPolicyGroup>(await policy.ResolveAsync(new(callerOwner, OwnedInferencePermission.Read,
                    newRootIntent: "unrelated-read-group"), null, mayCreate: true, ct)).Group;
                authority.Enrollment = new CommercialSpendEnrollment(policy, group, period, spendingKey, [tariff], budgets,
                    config.CommercialProviders.Values, enrolledHttps: true).Stamp;
            }
            var grant = new CommercialSensitivityGrant(Guid.NewGuid(), group.Owner, group.Group);
            const string freshIntent = "fresh-root";
            var newRoot = Caller(OwnedInferencePermission.CreateRoot | OwnedInferencePermission.Read |
                OwnedInferencePermission.EscalateSensitivity, freshIntent);
            var human = new CommercialSensitivityGrant(Guid.NewGuid(), group.Owner, Group: null,
                HumanLowering: true, NewRootIntent: freshIntent);
            var settings = new CommercialManagedIngress(new(writerFence, new("127.0.0.1", ports[1]), new("127.0.0.1", ports[2]),
                forwarderFence.Identity, forwarderKey.Pin, 40_000, 100, [peer], recovery), writerKey.Pin, routerKey.Pin, [grant, human]);
            await WritePrivateAsync(root, "router.toml", Encoding.UTF8.GetBytes(configText), 0, ct);
            await WriteKeyAsync("writer", writerKey);
            await WriteKeyAsync("router", routerKey);
            await SetWriterEnrollmentAsync(settings);
            var forwarderRoot = IngressDirectory("combined-forwarder");
            var forward = new ProtectedIngressForwarderBootstrap(1, forwarderFence, new("127.0.0.1", ports[3]), writerFence.Identity,
                new UriBuilder("https", "127.0.0.1", ports[2]).Uri, writerKey.Pin, 42_000, 8, 128 * 1024, recovery.IngressIdentity);
            await ForwarderAssetsAsync(forwarderRoot, forward, forwarderKey, ct);
            await using var forwarder = StockChild.Start(binary, "serve", "--ingress-forwarder", forwarderRoot);
            await using var writer = StockChild.Start(binary, "serve", "--commercial-authority", root);
            using var direct = IngressClient(writerKey.Pin, ports[1]);
            using var forwarded = IngressClient(forwarderKey.Pin, ports[3]);
            await WaitForRouterAsync(direct, writer, ct);
            await WaitForRouterAsync(forwarded, forwarder, ct);
            var oldSigned = Assert.Single(Assert.IsType<SignedManagerWriterGrant[]>(authority.LatestManagerGrants));
            Assert.Equal((group.Revision, false, "confirmed"), await ReadSensitivityAsync(direct));
            Assert.Equal((group.Revision, false, "confirmed"), await ReadSensitivityAsync(forwarded));
            using (var forbidden = await IngressSendAsync(forwarded, HttpMethod.Post, "/admin/policy/root", readOnly with { Group = "" }, ct))
                Assert.Equal(HttpStatusCode.Forbidden, forbidden.StatusCode);
            var fresh = await BindRootAsync(forwarded);
            Assert.NotEqual(group.Group, fresh.Group);
            Assert.False(fresh.Sensitive);
            Assert.Equal("confirmed", fresh.AdmissionState);
            Assert.Equal(fresh, await BindRootAsync(direct));
            var resumed = newRoot with { Group = fresh.Group };
            piInference = Caller(OwnedInferencePermission.Inference, existingGroup: fresh.Group, allow: [host.B.Key.Engine]);
            Assert.Equal((fresh.Revision, false, "confirmed"), await ReadSensitivityAsync(direct, resumed));
            using (var wrongRoot = await IngressSendAsync(direct, HttpMethod.Get, "/admin/status", resumed with { Group = group.Group }, ct))
                Assert.Equal(HttpStatusCode.Forbidden, wrongRoot.StatusCode);
            using (var raise = await IngressSendAsync(forwarded, HttpMethod.Post, "/admin/policy/sensitivity", resumed, ct,
                Mutation("fresh-raise", fresh.Revision, sensitive: true)))
                Assert.Equal(HttpStatusCode.OK, raise.StatusCode);
            Assert.Equal((fresh.Revision + 1, true, "confirmed"), await ReadSensitivityAsync(direct, resumed));
            foreach (var ingress in new[] { direct, forwarded })
            {
                using var wrongGroup = await IngressSendAsync(ingress, HttpMethod.Get, "/admin/status", readOnly with { Group = unrelatedGroup }, ct);
                Assert.Equal(HttpStatusCode.Forbidden, wrongGroup.StatusCode);
                using var wrongPermission = await IngressSendAsync(ingress, HttpMethod.Get, "/admin/status", inferenceOnly, ct);
                Assert.Equal(HttpStatusCode.Forbidden, wrongPermission.StatusCode);
            }

            using (var unpaid = await IngressSendAsync(forwarded, HttpMethod.Post, "/v1/chat/completions", freeOnly, ct, PaidBody()))
                Assert.Equal(HttpStatusCode.Forbidden, unpaid.StatusCode);
            Assert.Equal(0, authority.CredentialReads);
            Assert.Empty(provider.Requests);

            var heldBody = StockBody(host.A, "hold-inference-response", stream: true);
            using var held = await IngressSendAsync(direct, HttpMethod.Post, "/v1/chat/completions", caller, ct, heldBody, profileA.Profile);
            await RequireRecoveryOkAsync(held, "first held manager request", ct);
            var firstId = Ticket(held);
            var issued = await ReadStockBrokerAsync(host, record => HasIssuedUse(record, firstId), "held managed socket", ct, manager, writer);
            var firstUse = RequireIssuedApplication(issued.Record, firstId, host.A.Target, heldBody, host.Initial.Identity);
            await WaitAsync(() => File.ReadLines(host.ReceiptsA).Any(), "held socket receipt", ct, manager, writer);
            ValidateReceipt(host.ReceiptsA, heldBody, host.Initial, firstUse);
            var paid = IngressSendAsync(forwarded, HttpMethod.Post, "/v1/chat/completions", caller, ct, PaidBody());
            await authority.AccountCommitEntered.Task.WaitAsync(ct);
            WriterTicketRecord? prepared = null;
            await WaitAsync(() => (prepared = readJournal()?.Tickets.SingleOrDefault(row => row.Commercial is { } use && row.SelectedEvent is null &&
                use.Session == oldSigned.Grant.Incarnation.CommercialEpoch && use.Account == "example" && use.Provider == "fixture")) is not null,
                "anchored paid original before account arm", ct, writer, head);
            Assert.Null((await ReadCombinedTicketAsync(direct, prepared!.Id)).DestinationTrust);
            Assert.False(File.Exists(host.Release));
            Assert.Empty(provider.Requests);
            authority.ReleaseAccountCommit.SetResult();
            using var paidResponse = await paid.WaitAsync(ct);
            await RequireRecoveryOkAsync(paidResponse, "metered forwarded request while manager held", ct);
            using var paidStream = new StreamReader(await paidResponse.Content.ReadAsStreamAsync(ct));
            await ReadPaidEventAsync(paidStream, terminal: false, ct);
            var paidId = Ticket(paidResponse);
            Assert.Equal("commercial", (await ReadCombinedTicketAsync(direct, paidId)).DestinationTrust);
            Assert.Equal("private", (await ReadCombinedTicketAsync(forwarded, firstId)).DestinationTrust);
            await WaitAsync(() => readJournal()?.Tickets.Any(row => row.Id == paidId && row.Commercial is not null && row.Terminal is null) == true,
                "paid prefix without a logical terminal", ct, writer, head);
            Assert.False(File.Exists(host.Release));

            await File.WriteAllBytesAsync(host.Release, [], ct);
            await ValidateStockStreamAsync(held, host.A.Key.Model, new(), ct);
            var retiredFirst = await ReadStockBrokerAsync(host,
                record => FindDispatch(record, firstId) is { Retirement: ManagerRetirement.Retired },
                "first manager retirement while paid tail held", ct, manager, writer);
            var heldPaid = RequireHeldPaidAttempt();
            var secondBody = StockBody(host.A, "manager-progress-while-paid-held");
            using var second = await IngressSendAsync(forwarded, HttpMethod.Post, "/v1/chat/completions", caller, ct, secondBody, profileA.Profile);
            const string secondPhase = "manager request while metered use held";
            await RequireRecoveryOkAsync(second, second.StatusCode == HttpStatusCode.OK
                ? secondPhase : await DescribeSecondFailureAsync(second, secondPhase), ct);
            await ValidateStockBufferedAsync(second, host.A.Key.Model, ct);
            var secondId = Ticket(second);
            Assert.Equal(heldPaid.Attempt, RequireHeldPaidAttempt().Attempt);
            Assert.Equal(2, File.ReadAllLines(host.ReceiptsA).Length);
            Volatile.Write(ref terminalCut.Ticket, paidId);
            var paidTerminal = ReadPaidEventAsync(paidStream, terminal: true, ct);
            try
            {
                provider.ReleaseTail.SetResult();
                await terminalCut.Entered.Task.WaitAsync(ct);
                var beforeCommit = Assert.IsType<WriterJournalSnapshot>(readJournal());
                Assert.Null(beforeCommit.Tickets.Single(row => row.Id == paidId).Terminal);
                await Assert.ThrowsAsync<TimeoutException>(() => paidTerminal.WaitAsync(TimeSpan.FromMilliseconds(150), ct));
            }
            finally { terminalCut.Release.TrySetResult(); }
            await paidTerminal;
            Assert.Null(await paidStream.ReadLineAsync(ct));
            await WaitAsync(() => readJournal()?.Tickets.Any(row => row.Id == paidId && row.Terminal?.State == TicketState.Completed) == true,
                "paid logical terminal before final wire completion", ct, writer, head);
            WriterTicketRecord? paidRow = null;
            await WaitAsync(() => (paidRow = readJournal()?.Tickets.SingleOrDefault(row => row.Id == paidId))?.Commercial?.Disposition ==
                WriterCommercialDisposition.AccountRetired,
                "exact account retirement", ct, writer, head);
            await CheckScopedOperatorAsync(binary, group.Group, storeId, paidId, ports[3], forwarderKey.Pin,
                financialReader.Proof, readOnly.Proof, unrelatedGroup, ct);
            var paidPost = Assert.Single(provider.Requests);
            Assert.Contains("Authorization: Bearer external-fixture-token", paidPost.Head, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("X-Inference-", paidPost.Head, StringComparison.OrdinalIgnoreCase);
            Assert.Equal("requested", ReadStockModel(paidPost.Body));
            var paidUse = Assert.IsType<WriterCommercialUse>(paidRow?.Commercial);
            Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(paidPost.Body)), paidUse.ProjectionSha256);
            Assert.Contains(DirectChatTransportTests.ReadCommercialJournal(root, "example").Attempts,
                entry => entry.Attempt == paidUse.Attempt && entry.BindingStamp == paidUse.BindingStamp && entry.UpstreamRetired);

            File.Delete(host.Release);
            using var duringCut = await IngressSendAsync(direct, HttpMethod.Post, "/v1/chat/completions", caller, ct, heldBody, profileA.Profile);
            await RequireRecoveryOkAsync(duringCut, "managed use during writer loss", ct);
            var cutId = Ticket(duringCut);
            var beforeCut = await ReadStockBrokerAsync(host, record => HasIssuedUse(record, cutId), "manager use at writer cut", ct, manager, writer);
            var oldOffer = Assert.IsType<ManagerDisposition>(FindDispatch(beforeCut.Record, cutId)).Offer;
            Assert.Equal(oldSigned.Grant.Incarnation, oldOffer.Authorization?.Writer);
            WriterManagerUse? offered = null;
            await WaitAsync(() => (offered = readJournal()?.Tickets.SingleOrDefault(row => row.Id == cutId)?.Dispatch)?.Offer == oldOffer,
                "exact anchored managed offer at writer cut", ct, manager, writer, head);
            Assert.Equal(Convert.ToHexString(SHA256.HashData(BoundedJsonFrame.Encode(oldOffer, RemoteManagerJson.Default.ManagerOffer,
                RemoteManagerProtocol.MaximumMetadata))), offered?.FrameSha256);

            var armedHandshake = provider.PauseNextHandshake(allowIncompleteTls: true);
            using var orphanedPaid = await IngressSendAsync(forwarded, HttpMethod.Post, "/v1/chat/completions", caller, ct,
                PaidBody(model: "paid-shared"));
            await RequireRecoveryOkAsync(orphanedPaid, "paid original armed before writer loss", ct);
            await armedHandshake.Entered.Task.WaitAsync(ct);
            var orphanId = Ticket(orphanedPaid);
            WriterCommercialUse? armedUse = null;
            await WaitAsync(() => readJournal()?.Tickets.SingleOrDefault(row => row.Id == orphanId) is
                { SelectedEvent: not null, Terminal: null, Commercial: { Disposition: WriterCommercialDisposition.Pending } use } &&
                (armedUse = use) is not null, "exact possibly armed paid original at writer cut", ct, writer, head);
            var orphanUse = Assert.IsType<WriterCommercialUse>(armedUse);
            Assert.Equal("public", orphanUse.ModelVariant);
            var armedRecord = Assert.Single(DirectChatTransportTests.ReadCommercialJournal(root, "example").Attempts,
                entry => entry.Attempt == orphanUse.Attempt && entry.BindingStamp == orphanUse.BindingStamp);
            Assert.Equal(CommercialSpendPhase.Armed, armedRecord.Phase);
            Assert.False(armedRecord.UpstreamRetired);
            Assert.Single(provider.Requests);
            var previous = writer.Identity(0);
            await writer.StopAsync();
            Assert.NotEqual(0, await writer.WaitForExitAsync(ct));
            armedHandshake.Release.SetResult();
            await armedHandshake.NoApplicationData.Task.WaitAsync(ct);
            await WaitAsync(() => !authority.HasWriter, "loss of the previous commercial lease", ct, manager, head);
            var successor = recovery with { Epoch = recovery.Epoch + 1,
                IngressIdentity = ProtectedWriterRecovery.IdentityFor(writerFence.Identity, recovery.Epoch + 1) };
            await SetWriterEnrollmentAsync(settings with { Ingress = settings.Ingress with { Recovery = successor } });
            await using var replacement = StockChild.Start(binary, "serve", "--commercial-authority", root);
            await WaitForRouterAsync(direct, replacement, ct);
            Assert.NotEqual(previous, replacement.Identity(0));
            using (var staleIngress = await IngressSendAsync(forwarded, HttpMethod.Post, "/v1/chat/completions", caller, ct, PaidBody()))
            {
                Assert.Equal(HttpStatusCode.Forbidden, staleIngress.StatusCode);
                Assert.False(staleIngress.Headers.Contains(ProtectedIngressProtocol.Ticket));
            }
            var previousForwarder = forwarder.Identity(0);
            await forwarder.StopAsync();
            var renewedRoot = IngressDirectory("combined-forwarder-next");
            await ForwarderAssetsAsync(renewedRoot, forward with
            {
                Ingress = forward.Ingress with { Port = ports[4] }, WriterIngressIdentity = successor.IngressIdentity,
            }, forwarderKey, ct);
            await using var renewed = StockChild.Start(binary, "serve", "--ingress-forwarder", renewedRoot);
            using var renewedIngress = IngressClient(forwarderKey.Pin, ports[4]);
            await WaitForRouterAsync(renewedIngress, renewed, ct);
            Assert.Equal(fresh with { Revision = fresh.Revision + 1, Sensitive = true }, await BindRootAsync(direct));
            Assert.Equal((fresh.Revision + 1, true, "confirmed"), await ReadSensitivityAsync(renewedIngress, resumed));
            var current = Assert.Single(Assert.IsType<SignedManagerWriterGrant[]>(authority.LatestManagerGrants)).Grant.Incarnation;
            var rebased = await ReadStockBrokerAsync(host, record => record.ManagerOperations?.WriterGrant?.Incarnation == current,
                "new durable manager delegation", ct, replacement, manager);
            var window = Assert.IsType<ManagerOperationWindow>(rebased.Record.ManagerOperations);
            var staleSequence = window.HighestSequence + 17;
            var stale = oldOffer with { Sequence = staleSequence, Operation = RemoteManagerProtocol.OperationFor(peer.Authority, staleSequence),
                Ticket = "stale-control", Deadline = DateTimeOffset.UtcNow.AddMinutes(1) };
            Assert.True(stale.IsValid() && stale.BindsDispatchBody(heldBody));
            Assert.Equal(ManagerReplyKind.Fenced, (await ManagerDispatchWireFixture.OfferAsync(peer.Endpoint, peer.ManagerLeafSha256,
                routerKey.Certificate, stale, heldBody, ct)).Outcome);
            var activationBody = StockBody(host.B, "stale-activation-control", stream: true);
            var staleActivation = stale with
            {
                Sequence = staleSequence + 1, Operation = RemoteManagerProtocol.OperationFor(peer.Authority, staleSequence + 1),
                Kind = ManagerOfferKind.Activate, Route = null, Recipe = host.B.Target, BodyLength = activationBody.Length,
                BodyDigest = Convert.ToHexString(SHA256.HashData(activationBody)),
            };
            Assert.True(staleActivation.IsValid());
            Assert.Equal(ManagerReplyKind.Fenced, (await control.OfferActivationAsync(staleActivation, ct))?.Outcome);
            Assert.Equal(ManagerReplyKind.Fenced, (await control.SignalAsync(new(stale, null, CurrentWriter: oldSigned.Grant.Incarnation), ct))?.Outcome);
            var unchanged = await ReadStockBrokerAsync(host, record => record.ManagerOperations?.WriterGrant?.Incarnation == current,
                "stale operation window readback", ct, replacement, manager);
            Assert.Equal(window.HighestSequence, unchanged.Record.ManagerOperations?.HighestSequence);
            Assert.Empty(host.Daemon.Effects);
            Assert.Single(provider.Requests);

            var oldStatus = await ReadCombinedTicketAsync(direct, cutId);
            Assert.Equal("writer_outcome_indeterminate", oldStatus.ErrorCode);
            Assert.Equal("pending", oldStatus.WriterPhysicalState);
            Assert.Equal("private", oldStatus.DestinationTrust);
            var paidCompleted = await ReadCombinedTicketAsync(direct, paidId);
            Assert.Equal("Completed", paidCompleted.State);
            Assert.Equal("commercial", paidCompleted.DestinationTrust);
            var paidUnknown = await ReadCombinedTicketAsync(direct, orphanId);
            Assert.Equal("writer_outcome_indeterminate", paidUnknown.ErrorCode);
            Assert.Equal("quarantined", paidUnknown.WriterPhysicalState);
            Assert.Equal("paid-shared", paidUnknown.Model);
            Assert.Equal("public", paidUnknown.ModelVariant);
            Assert.Contains(DirectChatTransportTests.ReadCommercialJournal(root, "example").Attempts,
                entry => entry.Attempt == armedRecord.Attempt && entry.BindingStamp == armedRecord.BindingStamp &&
                    entry.Phase == CommercialSpendPhase.Armed && !entry.UpstreamRetired);
            await File.WriteAllBytesAsync(host.Release, [], ct);
            await WaitAsync(() => readJournal()?.Tickets.Any(row => row.Id == cutId && row.Dispatch is
                { Acknowledged: true, Proof.Retirement: ManagerRetirement.Retired }) == true, "retired old exact use with the new writer", ct, replacement, manager, head);
            Assert.Equal("retired", (await ReadCombinedTicketAsync(direct, cutId)).WriterPhysicalState);
            Assert.Equal(3, File.ReadAllLines(host.ReceiptsA).Length);

            authority.ConfirmNoPaidWrite(new(armedRecord.Attempt, orphanUse.Account, armedRecord.BindingStamp, "fixture-no-paid-write",
                Final: true, NeverSent: true, UpstreamRetired: true, new(0, 0, 0, 0), RateHoldTicks: 0));
            await WaitAsync(() => readJournal()?.Tickets.SingleOrDefault(row => row.Id == orphanId) is { Commercial: null },
                "matching account no-use receipt adopted without replay", ct, replacement, head);
            Assert.Single(provider.Requests);

            var sentinel = await QualifySensitivityAsync(replacement, manager);
            await QualifyHumanLoweringAsync();
            var evidence = await ReadIngressEventsAsync(direct, caller, sentinel, ct);
            RequireIngressTicket(evidence, firstId, "request.completed", 1);
            RequireIngressTicket(evidence, secondId, "request.completed", 1);
            RequireIngressTicket(evidence, paidId, "request.completed", 1);
            RequireIngressTicket(evidence, cutId, "request.failed", 1);
            RequireIngressTicket(evidence, orphanId, "request.failed", 1);
            Assert.Equal(evidence.Length, evidence.Select(row => row.Sequence).Distinct().Count());
            await File.WriteAllLinesAsync(Path.Combine(artifacts, "combined-protected-writer.proof"),
                [previous, replacement.Identity(0), manager.Identity(0), previousForwarder, renewed.Identity(0),
                    "manager=" + firstId, "paid=" + paidId, "manager_during_paid=" + secondId,
                    "writer_cut=" + cutId, "armed_paid_cut=" + orphanId,
                    "metered account retirement transferred", "stale activation, dispatch and cancellation fenced"], ct);

            WriterCommercialUse RequireHeldPaidAttempt()
            {
                Assert.False(provider.ReleaseTail.Task.IsCompleted);
                Assert.Single(provider.Requests);
                var paidRecord = Assert.IsType<WriterTicketRecord>(readJournal()?.Tickets.SingleOrDefault(row => row.Id == paidId));
                Assert.Null(paidRecord.Terminal);
                var use = Assert.IsType<WriterCommercialUse>(paidRecord.Commercial);
                var account = Assert.Single(DirectChatTransportTests.ReadCommercialJournal(root, "example").Attempts,
                    row => row.Attempt == use.Attempt && row.BindingStamp == use.BindingStamp);
                Assert.False(account.UpstreamRetired);
                return use;
            }

            async Task<string> DescribeSecondFailureAsync(HttpResponseMessage response, string phase)
            {
                var ticket = response.Headers.TryGetValues(ProtectedIngressProtocol.Ticket, out var values)
                    ? values.SingleOrDefault() : null;
                var record = readJournal()?.Tickets.SingleOrDefault(row => row.Id == ticket);
                var broker = ReadStockDiagnostic(() =>
                {
                    if (host.ReadBroker()?.Record is not { } snapshot) return null;
                    var row = ticket is null ? null : FindDispatch(snapshot, ticket);
                    var exact = record?.Dispatch?.Offer;
                    var socket = exact is not null && snapshot.Uses.Any(use => use.ExchangeId == exact.Operation && use.Accepted is not null);
                    return FormattableString.Invariant(
                        $"revision={snapshot.Revision} first_retirement={FindDispatch(snapshot, firstId)?.Retirement} effect={row?.Effect} retirement={row?.Retirement} delivery={row?.Delivery} cancelled={row?.CancelRequested} accepted_socket={socket} grant_current={snapshot.ManagerOperations?.WriterGrant?.Incarnation == oldSigned.Grant.Incarnation}");
                });
                var inventory = await control.ReadInventoryAsync(ct);
                var paidLiability = readJournal()?.Tickets.SingleOrDefault(row => row.Id == paidId)?.Commercial;
                var nativeApplicationCount = File.ReadLines(host.ReceiptsA).Count();
                return FormattableString.Invariant(
                    $"{phase} ticket={ticket} selected={record?.SelectedEvent is not null} writer_offer={record?.Dispatch?.Offer.Operation} sequence={record?.Dispatch?.Offer.Sequence} writer_proof={record?.Dispatch?.Proof?.Retirement} destination_private={record?.Engine == host.A.Key.Engine} first_anchor={retiredFirst.Record.Revision} broker[{broker}] manager_route_matches={inventory?.Route == firstUse.Route} manager_slots={inventory?.AvailableSlots} native_requests={nativeApplicationCount} paid_attempt={paidLiability?.Attempt} same_paid_attempt={paidLiability?.Attempt == heldPaid.Attempt} paid_http_requests={provider.Requests.Count}");
            }

            async Task<string> QualifySensitivityAsync(StockChild replacement, StockChild manager)
            {
                var handshake = provider.PauseNextHandshake();
                var revoked = IngressSendAsync(direct, HttpMethod.Post, "/v1/chat/completions", caller, ct, PaidBody(stream: false));
                await handshake.Entered.Task.WaitAsync(ct);
                var hold = authority.Groups.HoldNext(group.Group);
                try
                {
                    authority.SendSensitivity(storeId, grant, "mark-sensitive", group.Revision);
                    await hold.Entered.Task.WaitAsync(ct);
                    var beat = authority.HeartbeatReceipts;
                    await WaitAsync(() => authority.HeartbeatReceipts >= beat + 3, "heartbeat during held sensitivity CAS", ct, replacement, manager);
                    Assert.False(authority.SensitivityApplied.Task.IsCompleted);
                    handshake.Release.SetResult();
                    await handshake.NoApplicationData.Task.WaitAsync(ct);
                    using var refused = await revoked.WaitAsync(ct);
                    Assert.Equal(HttpStatusCode.ServiceUnavailable, refused.StatusCode);
                    Assert.Single(provider.Requests);
                }
                finally { hold.Release.TrySetResult(); }
                var applied = await authority.SensitivityApplied.Task.WaitAsync(ct);
                Assert.Equal(group.Revision + 1, applied.Revision);
                Assert.Equal((applied.Revision, true, "confirmed"), await ReadSensitivityAsync(direct));
                Assert.Equal((applied.Revision, true, "confirmed"), await ReadSensitivityAsync(renewedIngress));
                var previousReads = authority.CredentialReads;
                using var denied = await IngressSendAsync(direct, HttpMethod.Post, "/v1/chat/completions", caller, ct, PaidBody());
                Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
                Assert.Equal(previousReads, authority.CredentialReads);

                var successorBody = StockBody(host.B, "current-epoch-private", stream: true);
                using var privateNow = await IngressSendAsync(renewedIngress, HttpMethod.Post, "/v1/chat/completions", caller, ct, successorBody, profileB.Profile);
                await RequireRecoveryOkAsync(privateNow, "current writer activation after sensitivity escalation", ct);
                await ValidateStockStreamAsync(privateNow, host.B.Key.Model, new(), ct);
                var successorTicket = Ticket(privateNow);
                await WaitAsync(() => readJournal()?.Tickets.Any(row => row.Id == successorTicket && row.Activation?.Offer.Authorization?.Writer == current &&
                    row.Dispatch?.Offer.Authorization?.Writer == current) == true, "current writer activation and dispatch", ct, replacement, manager, head);
                Assert.Equal(["stop", "vacant", "create", "start"], host.Daemon.Effects);
                Assert.Single(File.ReadAllLines(host.ReceiptsB));
                Assert.Single(provider.Requests);
                return successorTicket;
            }

            async Task QualifyHumanLoweringAsync()
            {
                var revision = fresh.Revision + 1;
                var intentBody = Mutation("fresh-lower", revision, sensitive: false);
                const string intentPath = "/admin/policy/sensitivity/intent";
                using (var forged = await IngressSendAsync(renewedIngress, HttpMethod.Post, "/admin/policy/sensitivity", resumed, ct, intentBody))
                    Assert.Equal(HttpStatusCode.Forbidden, forged.StatusCode);
                using (var readCannotSubmit = await IngressSendAsync(renewedIngress, HttpMethod.Post, intentPath, readOnly, ct, intentBody))
                    Assert.Equal(HttpStatusCode.Forbidden, readCannotSubmit.StatusCode);
                using (var stale = await IngressSendAsync(direct, HttpMethod.Post, intentPath, resumed, ct,
                    Mutation("already-stale", revision - 1, sensitive: false)))
                    Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);
                Assert.Empty(authority.LoweringIntents);
                foreach (var ingress in new[] { direct, renewedIngress })
                {
                    using var requestIntent = await IngressSendAsync(ingress, HttpMethod.Post, intentPath, resumed, ct, intentBody);
                    Assert.Equal(HttpStatusCode.Accepted, requestIntent.StatusCode);
                    var outcome = JsonSerializer.Deserialize(await requestIntent.Content.ReadAsByteArrayAsync(ct),
                        AirServerJson.AirServerContext.Default.OwnedLoweringIntent);
                    Assert.Equal(new OwnedLoweringIntent("fresh-lower", storeId, fresh.Group, revision, Sensitive: false), outcome);
                }
                var approved = Assert.Single(authority.LoweringIntents);
                Assert.Equal(new(storeId, human.Id, callerOwner, fresh.Group, "fresh-lower", revision, Sensitive: false), approved);
                Assert.Equal((revision, true, "confirmed"), await ReadSensitivityAsync(direct, resumed));
                Assert.False(authority.LoweringApplied.Task.IsCompleted);

                authority.SendSensitivity(storeId, grant, "wrong-privilege", group.Revision + 1, sensitive: false);
                authority.SendSensitivity(storeId, human, "wrong-group", group.Revision + 1, sensitive: false, group.Group);
                authority.SendSensitivity(storeId, human, "wrong-revision", revision - 1, sensitive: false, fresh.Group);
                var heldLowering = authority.Groups.HoldNext(fresh.Group);
                try
                {
                    authority.ApproveLowering(approved);
                    await heldLowering.Entered.Task.WaitAsync(ct);
                    Assert.Equal((revision, true, "pending"), await ReadSensitivityAsync(direct, resumed));
                    Assert.False(authority.LoweringApplied.Task.IsCompleted);
                }
                finally { heldLowering.Release.TrySetResult(); }
                var lowered = await authority.LoweringApplied.Task.WaitAsync(ct);
                Assert.Equal("fresh-lower", lowered.Command.Operation);
                Assert.Equal(revision + 1, lowered.Revision);
                Assert.Equal((revision + 1, false, "confirmed"), await ReadSensitivityAsync(renewedIngress, resumed));
                Assert.Equal((group.Revision + 1, true, "confirmed"), await ReadSensitivityAsync(direct));
                using var replay = await IngressSendAsync(direct, HttpMethod.Post, intentPath, resumed, ct, intentBody);
                Assert.Equal(HttpStatusCode.Accepted, replay.StatusCode);
                Assert.Single(authority.LoweringIntents);

                var credentialReads = authority.CredentialReads;
                var privateProof = Assert.IsType<IngressCaller>(piInference);
                var samples = new[]
                {
                    (Direct: true, Payload: PrivatePiChatSamples.Initial(host.B.Key.Model), Thread: "pi-turn"),
                    (Direct: false, Payload: PrivatePiChatSamples.Continuation(host.B.Key.Model), Thread: "pi-turn"),
                    (Direct: false, Payload: PrivatePiChatSamples.Summary(host.B.Key.Model), Thread: "pi-summary"),
                };
                var privateWrites = File.ReadAllLines(host.ReceiptsB).Length;
                foreach (var (useDirect, json, thread) in samples)
                {
                    var payload = Encoding.UTF8.GetBytes(json);
                    using var result = await IngressSendAsync(useDirect ? direct : renewedIngress, HttpMethod.Post,
                        "/v1/chat/completions", privateProof, ct, payload, thread: thread, requiredContext: profileB.Context);
                    await RequireRecoveryOkAsync(result, "Pi text chat after approved lowering", ct);
                    await ValidateStockStreamAsync(result, host.B.Key.Model, new(), ct);
                    var ticket = Ticket(result);
                    await WaitAsync(() => readJournal()?.Tickets.Any(row => row.Id == ticket && row.Engine == host.B.Key.Engine &&
                        row.Commercial is null && row.Dispatch?.Proof?.Retirement == ManagerRetirement.Retired) == true,
                        "one retired private Pi invocation", ct, replacement, manager, head);
                    Assert.Equal(++privateWrites, File.ReadAllLines(host.ReceiptsB).Length);
                }
                foreach (var payload in new[] { PaidBody(), Encoding.UTF8.GetBytes(PrivatePiChatSamples.Initial("public")) })
                {
                    using var noPaidRoute = await IngressSendAsync(renewedIngress, HttpMethod.Post, "/v1/chat/completions",
                        privateProof, ct, payload);
                    Assert.Equal(HttpStatusCode.Forbidden, noPaidRoute.StatusCode);
                    Assert.False(noPaidRoute.Headers.Contains(ProtectedIngressProtocol.Ticket));
                }
                Assert.Equal(credentialReads, authority.CredentialReads);
                Assert.Single(provider.Requests);
            }

            async Task<OwnedRootBinding> BindRootAsync(HttpClient ingress)
            {
                using var response = await IngressSendAsync(ingress, HttpMethod.Post, "/admin/policy/root", newRoot, ct);
                Assert.Equal(HttpStatusCode.OK, response.StatusCode);
                var bound = Assert.IsType<OwnedRootBinding>(JsonSerializer.Deserialize(await response.Content.ReadAsByteArrayAsync(ct),
                    AirServerJson.AirServerContext.Default.OwnedRootBinding));
                Assert.Equal(bound.Group, Assert.Single(response.Headers.GetValues(ProtectedIngressProtocol.Group)));
                Assert.Equal(storeId, bound.PolicyStore);
                return bound;
            }

            async Task<(long Revision, bool Sensitive, string? AdmissionState)> ReadSensitivityAsync(HttpClient ingress,
                IngressCaller? reader = null)
            {
                using var reply = await IngressSendAsync(ingress, HttpMethod.Get, "/admin/status", reader ?? readOnly, ct);
                Assert.Equal(HttpStatusCode.OK, reply.StatusCode);
                Assert.True(reply.Headers.CacheControl?.NoStore);
                using var body = JsonDocument.Parse(await reply.Content.ReadAsByteArrayAsync(ct));
                var effective = body.RootElement.GetProperty("Policy").GetProperty("Effective");
                Assert.Equal(storeId, effective.GetProperty("PolicyStore").GetGuid());
                return (effective.GetProperty("Revision").GetInt64(), effective.GetProperty("Sensitive").GetBoolean(),
                    effective.GetProperty("AdmissionState").GetString());
            }

            async Task<TicketSnapshot> ReadCombinedTicketAsync(HttpClient ingress, string id)
            {
                using var result = await IngressSendAsync(ingress, HttpMethod.Get, "/admin/tickets/" + id, caller, ct);
                Assert.Equal(HttpStatusCode.OK, result.StatusCode);
                return Assert.IsType<TicketSnapshot>(JsonSerializer.Deserialize(await result.Content.ReadAsByteArrayAsync(ct),
                    AirServerJson.AirServerContext.Default.TicketSnapshot));
            }

            async Task SetWriterEnrollmentAsync(CommercialManagedIngress managed)
            {
                var enrollment = new CommercialServerEnrollment(1, authority.Domain, Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(configText))),
                    new(authority.Endpoint, authorityTls.Pin, 10_000), callerOwner, group.Group, period, spendingKey,
                    [caller.Enrollment, freeOnly.Enrollment, readOnly.Enrollment, financialReader.Enrollment, inferenceOnly.Enrollment, newRoot.Enrollment,
                        .. piInference is { } pi ? new[] { pi.Enrollment } : []],
                    [.. config.Engines.Values.Select(engine => new CommercialPrivateEnrollment(engine.Name, engine.Endpoint.AbsoluteUri,
                        engine.ModelsEndpoint, EngineRuntime.ServingProbePath(engine), engine.Name == host.B.Key.Engine
                            ? PrivateDestinationCapability.Chat | PrivateDestinationCapability.PiTextChat : PrivateDestinationCapability.Chat))],
                    [new(declaration.Name, declaration.ChatUri.AbsoluteUri, ["127.0.0.1"], tariff.OutputCapField, tariff.MaxProjectedBytes,
                        tariff.InputTokensPerByte, tariff.InputTemplateTokens, tariff.MaxOutputTokens, tariff.MaximumCacheMicroUsd,
                        tariff.MaximumFeesMicroUsd, providerRoot.RawData)], budgets, [], Managed: managed);
                Assert.True(managed.IsValid());
                var bytes = JsonSerializer.SerializeToUtf8Bytes(enrollment, CommercialServerJson.Default.CommercialServerEnrollment);
                authority.Manifest = Convert.ToHexString(SHA256.HashData(bytes));
                authority.ApprovedManagedWriter = managed.OpenFor(managed.Ingress.Recovery!);
                await File.WriteAllBytesAsync(Path.Combine(root, "commercial.json"), bytes, ct);
                StockSetMode(Path.Combine(root, "commercial.json"), UnixFileMode.UserRead | UnixFileMode.UserWrite);
            }

            async Task WriteKeyAsync(string name, StockPeerKey key)
            {
                await WritePrivateAsync(root, name + "-certificate.pem", Encoding.UTF8.GetBytes(key.Certificate.ExportCertificatePem()), 0, ct);
                await WritePrivateAsync(root, name + "-key.pem", Encoding.UTF8.GetBytes(key.PrivateKey), 0, ct);
            }

            IngressCaller Caller(OwnedInferencePermission granted, string? rootIntent = null, string? existingGroup = null,
                string[]? allow = null)
            {
                var proof = Microsoft.AspNetCore.WebUtilities.WebEncoders.Base64UrlEncode(RandomNumberGenerator.GetBytes(32));
                var existing = rootIntent is null ? existingGroup ?? group.Group : null;
                return new(proof, existing ?? "", new(Convert.ToHexString(SHA256.HashData(Encoding.ASCII.GetBytes(proof))), group.Owner,
                    existing, granted, allow, null, rootIntent));
            }
        }

        static string Ticket(HttpResponseMessage response) => Assert.Single(response.Headers.GetValues(ProtectedIngressProtocol.Ticket));
        static byte[] Mutation(string operation, long revision, bool sensitive) => Encoding.UTF8.GetBytes(FormattableString.Invariant(
            $$"""{"operation":"{{operation}}","expectedRevision":{{revision}},"sensitive":{{(sensitive ? "true" : "false")}}}"""));
        static byte[] PaidBody(bool stream = true, string model = "public") => Encoding.UTF8.GetBytes(
            $$"""{"model":"{{model}}","stream":{{(stream ? "true" : "false")}},"max_completion_tokens":10,"messages":[{"role":"user","content":"metered-writer-fixture"}]}""");
    }

    private static string? ReadStockModel(byte[] body)
    {
        using var json = JsonDocument.Parse(body);
        return json.RootElement.GetProperty("model").GetString();
    }

    private static async Task ReadPaidEventAsync(StreamReader reader, bool terminal, CancellationToken ct)
    {
        while (await reader.ReadLineAsync(ct) is { } line)
        {
            if (!line.StartsWith("data: ", StringComparison.Ordinal)) continue;
            Assert.Equal(string.Empty, await reader.ReadLineAsync(ct));
            if (terminal) Assert.Equal("data: [DONE]", line);
            else Assert.Contains("\"content\":\"metered-only\"", line, StringComparison.Ordinal);
            return;
        }
        Assert.Fail("The expected paid SSE event did not arrive.");
    }

    private sealed class StockPaidCapture : IAsyncDisposable
    {
        private static readonly byte[] Prefix = "data: {\"model\":\"actual\",\"choices\":[{\"index\":0,\"delta\":{\"content\":\"metered-only\"}}]}\r\n\r\n"u8.ToArray();
        private static readonly byte[] Tail = "data: [DONE]\r\n\r\n"u8.ToArray();
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource _stop = new();
        private readonly ConcurrentBag<Task> _clients = [];
        private readonly Task _loop;
        private readonly X509Certificate2 _certificate;
        private HandshakePause? _nextHandshake;

        internal StockPaidCapture(X509Certificate2 certificate)
        {
            _certificate = certificate;
            _listener.Start();
            Endpoint = new UriBuilder("https", "localhost", ((IPEndPoint)_listener.LocalEndpoint).Port).Uri;
            _loop = AcceptAsync();
        }

        internal Uri Endpoint { get; }
        internal ConcurrentQueue<(string Head, byte[] Body)> Requests { get; } = [];
        internal TaskCompletionSource ReleaseTail { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal HandshakePause PauseNextHandshake(bool allowIncompleteTls = false)
        {
            var pause = new HandshakePause(allowIncompleteTls);
            Assert.Null(Interlocked.CompareExchange(ref _nextHandshake, pause, null));
            return pause;
        }

        internal sealed class HandshakePause(bool allowIncompleteTls)
        {
            internal bool AllowIncompleteTls { get; } = allowIncompleteTls;
            internal TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
            internal TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
            internal TaskCompletionSource NoApplicationData { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        private async Task AcceptAsync()
        {
            try
            {
                while (true) _clients.Add(HandleAsync(await _listener.AcceptTcpClientAsync(_stop.Token)));
            }
            catch (OperationCanceledException) when (_stop.IsCancellationRequested) { }
        }

        [System.Diagnostics.CodeAnalysis.SuppressMessage("IDisposableAnalyzers.Correctness", "IDISP007:Don't dispose injected",
            Justification = "Each accepted fixture connection transfers its sole ownership to this reader.")]
        private async Task HandleAsync(TcpClient client)
        {
            using (client)
            using (var tls = new SslStream(client.GetStream()))
            {
                var ct = _stop.Token;
                var held = Interlocked.Exchange(ref _nextHandshake, null);
                var authenticated = false;
                try
                {
                    if (held is not null)
                    {
                        held.Entered.TrySetResult();
                        await held.Release.Task.WaitAsync(ct);
                    }
                    await tls.AuthenticateAsServerAsync(new SslServerAuthenticationOptions { ServerCertificate = _certificate,
                        ApplicationProtocols = [SslApplicationProtocol.Http11] }, ct);
                    authenticated = true;
                    var headers = new byte[4096];
                    var offset = 0;
                    while (offset < headers.Length && await tls.ReadAsync(headers.AsMemory(offset, 1), ct) != 0)
                    {
                        offset++;
                        if (offset >= 4 && headers.AsSpan(offset - 4, 4).SequenceEqual("\r\n\r\n"u8)) break;
                    }
                    if (held is not null)
                    {
                        Assert.Equal(0, offset);
                        held.NoApplicationData.SetResult();
                        return;
                    }
                    var header = Encoding.ASCII.GetString(headers, 0, offset);
                    var length = Assert.Single(header.Split("\r\n", StringSplitOptions.None), value =>
                        value.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase));
                    var body = new byte[int.Parse(length.AsSpan("Content-Length:".Length), System.Globalization.CultureInfo.InvariantCulture)];
                    await tls.ReadExactlyAsync(body, ct);
                    Requests.Enqueue((header, body));
                    var response = Encoding.ASCII.GetBytes(FormattableString.Invariant($"HTTP/1.1 200 OK\r\nContent-Type: text/event-stream\r\nContent-Length: {Prefix.Length + Tail.Length}\r\nConnection: close\r\n\r\n"));
                    await tls.WriteAsync(response, ct);
                    await tls.WriteAsync(Prefix, ct);
                    await ReleaseTail.Task.WaitAsync(ct);
                    await tls.WriteAsync(Tail, ct);
                }
                catch (Exception error) when (!authenticated && held?.AllowIncompleteTls == true && OperationHeadTransport.IsUnavailable(error))
                { held.NoApplicationData.SetResult(); }
                catch (OperationCanceledException) when (_stop.IsCancellationRequested) { }
            }
        }

        public async ValueTask DisposeAsync()
        {
            await _stop.CancelAsync();
            await _loop;
            await Task.WhenAll(_clients);
            _listener.Stop();
            _stop.Dispose();
        }
    }
}
