using System.Globalization;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using Arboreal.InferenceRouter.Lifecycle;
using Arboreal.InferenceRouter.Server;

namespace Arboreal.InferenceRouter.Tests;

public sealed class WorkstationApprovalDeliveryTests
{
    [Fact]
    public void DueApprovalsRotateAcrossGroupsAndStopAfterDurableRemoval()
    {
        var clock = new ReadinessDeadlineTests.ManualClock();
        var replay = new WorkstationApprovalReplay(clock, TimeSpan.FromSeconds(1));
        var first = Intent(1);
        var second = Intent(2);
        var third = Intent(3);
        var rows = new (PolicyGroupKey, CommercialSensitivityIntent?)[]
            { (Key(third), third), (Key(first), first), (Key(second), second) };

        Assert.Equal(first, replay.Next(rows));
        Assert.Equal(first, replay.Selected(Key(first)));
        clock.AdvanceTo(1000);
        Assert.Equal(second, replay.Next(rows));
        Assert.Equal(third, replay.Next(rows));
        Assert.Equal(first, replay.Next(rows));
        Assert.Null(replay.Next(rows));

        rows[1] = (Key(first), null);
        clock.AdvanceTo(2000);
        Assert.Equal(second, replay.Next(rows));
        Assert.Null(replay.Selected(Key(first)));
        Assert.Equal(third, replay.Next(rows));
        Assert.Null(replay.Next(rows));

        var later = first with { Operation = "new-lowering", ExpectedRevision = 10 };
        rows[1] = (Key(later), later);
        Assert.Equal(later, replay.Next(rows));
    }

    [Fact(Timeout = 10000)]
    public async Task WorkstationMailboxBoundsDistinctQueuedAndRunningGroupsWithoutLosingTheirOrder()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var ct = timeout.Token;
        var writer = Guid.NewGuid();
        var mailbox = new WorkstationSensitivityMailbox(writer);
        var authorityDomain = Guid.NewGuid();
        var store = Guid.NewGuid();
        var grant = Guid.NewGuid();
        var first = Command(1);
        Assert.Equal(WorkstationSensitivityDelivery.Deferred, mailbox.Deliver(first));
        mailbox.BindScope(store, first.Owner, grant);
        Assert.Equal(WorkstationSensitivityDelivery.Invalid, mailbox.Deliver(first with { PolicyStore = Guid.NewGuid() }));
        Assert.Equal(WorkstationSensitivityDelivery.Invalid, mailbox.Deliver(first with { Grant = Guid.NewGuid() }));
        Assert.Equal(WorkstationSensitivityDelivery.Invalid, mailbox.Deliver(first with { Owner = "other" }));
        Assert.Equal(WorkstationSensitivityDelivery.Invalid, mailbox.Deliver(first with { Sensitive = true }));
        Assert.Equal(WorkstationSensitivityDelivery.Invalid, mailbox.Deliver(first with { Writer = Guid.NewGuid() }));
        for (int group = 1; group <= WorkstationPolicyState.MaxGroups; group++)
            Assert.Equal(WorkstationSensitivityDelivery.Accepted, mailbox.Deliver(Command(group)));

        Assert.Equal(WorkstationSensitivityDelivery.Deferred, mailbox.Deliver(first));
        Assert.Equal(WorkstationSensitivityDelivery.Deferred, mailbox.Deliver(first with { Operation = "queued-different" }));
        Assert.Equal(WorkstationSensitivityDelivery.Deferred, mailbox.Deliver(Command(WorkstationPolicyState.MaxGroups + 1)));
        await using var records = mailbox.ReadAllAsync(ct).GetAsyncEnumerator(ct);
        Assert.True(await records.MoveNextAsync());
        Assert.Equal(first.Group, records.Current.Group);
        Assert.Equal(WorkstationSensitivityDelivery.Deferred, mailbox.Deliver(records.Current));
        Assert.Equal(WorkstationSensitivityDelivery.Deferred, mailbox.Deliver(records.Current with { Operation = "running-different" }));

        Assert.True(await records.MoveNextAsync());
        Assert.Equal(Command(2).Group, records.Current.Group);
        var retried = first with { Operation = "undelivered-until-first-finished" };
        Assert.Equal(WorkstationSensitivityDelivery.Accepted, mailbox.Deliver(retried));
        for (int group = 3; group <= WorkstationPolicyState.MaxGroups; group++)
        {
            Assert.True(await records.MoveNextAsync());
            Assert.Equal(Command(group).Group, records.Current.Group);
        }
        mailbox.Complete();
        Assert.True(await records.MoveNextAsync());
        Assert.Equal(retried, records.Current);
        Assert.False(await records.MoveNextAsync());

        CommercialSensitivityCommand Command(int group)
        {
            var intent = Intent(group);
            return new(authorityDomain, writer, new('A', 64), store, grant, intent.Owner,
                intent.Group, intent.Operation, intent.ExpectedRevision, intent.Sensitive);
        }
    }

    [Fact(Timeout = 15000)]
    public async Task WorkstationWatcherAcknowledgesDeferredFramesAndFencesAnInvalidBoundScope()
    {
        if (!OperatingSystem.IsLinux()) return;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var ct = timeout.Token;
        var fixture = Directory.CreateTempSubdirectory("air-wsa-");
        try
        {
            using var root = DirectChatTransportTests.CreateExternalRoot();
            using var server = DirectChatTransportTests.CreateExternalLeaf(root, "fixture-authority");
            using var writer = DirectChatTransportTests.CreateExternalLeaf(root, "fixture-writer");
            using var listener = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            var path = Path.Combine(fixture.FullName, "authority.sock");
            listener.Bind(new UnixDomainSocketEndPoint(path));
            listener.Listen(1);
            var domain = Guid.NewGuid();
            var epoch = Guid.NewGuid();
            var manifest = new string('A', 64);
            var peer = new CommercialAuthorityPeer(path, server.GetCertHashString(HashAlgorithmName.SHA256), 4000);
            var opening = CommercialAuthorityClient.OpenAsync(peer, domain, manifest,
                new Dictionary<string, DirectChatProvider>(StringComparer.Ordinal), new HashSet<string>(StringComparer.Ordinal),
                ct, workstationIdentity: writer);
            using var socket = await listener.AcceptAsync(ct);
            using var network = new NetworkStream(socket, ownsSocket: false);
            string writerPin = writer.GetCertHashString(HashAlgorithmName.SHA256);
            using var tls = new SslStream(network, leaveInnerStreamOpen: true, (_, remote, _, _) =>
                remote?.GetCertHashString(HashAlgorithmName.SHA256) == writerPin);
            await tls.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
                { ServerCertificate = server, ClientCertificateRequired = true }, ct);
            const int limit = CommercialAuthorityRequest.FrameLimit;
            const int version = CommercialAuthorityRequest.CurrentVersion;
            var json = CommercialAuthorityJson.Default;
            var request = await BoundedJsonFrame.ReadAsync(tls, json.CommercialAuthorityRequest, limit, ct);
            Assert.Equal(CommercialAuthorityOperation.Open, request.Operation);
            var grant = new CommercialAuthorityReply(version, request.Operation, domain, manifest, request.Nonce,
                epoch, Accepted: true, Access: Guid.NewGuid(), Enrollment: manifest, Credentials: []);
            await BoundedJsonFrame.WriteAsync(tls, grant, json.CommercialAuthorityReply, limit, ct);
            var authority = await opening;
            try
            {
                var invalidated = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                authority.OnChanged(current => { if (!current) invalidated.TrySetResult(); });
                var command = new CommercialSensitivityCommand(domain, epoch, manifest, Guid.NewGuid(), Guid.NewGuid(),
                    "owner", Guid.NewGuid().ToString("N"), "lowering", ExpectedRevision: 3, Sensitive: false);

                await SendAndConfirmAsync(1); // No reader has bound the policy store yet.
                await using var records = authority.ReadWorkstationSensitivityAsync(command.PolicyStore, command.Owner,
                    command.Grant, ct).GetAsyncEnumerator(ct);
                await SendAndConfirmAsync(2);
                Assert.True(await records.MoveNextAsync());
                Assert.Equal(command, records.Current);
                await SendAndConfirmAsync(3); // Exact replay while the first command still owns its slot.

                await SendAsync(4, command with { Grant = Guid.NewGuid() });
                await invalidated.Task.WaitAsync(ct);
                Assert.False(authority.IsCurrent);
                Assert.False(authority.TryConsumeWriter(static () => true));
                Assert.False(await records.MoveNextAsync());

                ValueTask SendAsync(long sequence, CommercialSensitivityCommand frame) =>
                    BoundedJsonFrame.WriteAsync(tls, new(version, domain, epoch, sequence, Current: true, [], Sensitivity: frame),
                        json.CommercialAuthorityUpdate, limit, ct);

                async Task SendAndConfirmAsync(long sequence)
                {
                    await SendAsync(sequence, command);
                    var reply = await BoundedJsonFrame.ReadAsync(tls, json.CommercialAuthorityUpdateAck, limit, ct);
                    Assert.Equal(new CommercialAuthorityUpdateAck(version, domain, epoch, sequence), reply);
                    Assert.True(authority.IsCurrent);
                }
            }
            finally { await authority.CloseAsync(); }
            // A watcher that acknowledged frame four and later expired would also lose authority.
            await Assert.ThrowsAnyAsync<IOException>(async () =>
                await BoundedJsonFrame.ReadAsync(tls, json.CommercialAuthorityUpdateAck, limit, ct));
        }
        finally { fixture.Delete(recursive: true); }
    }

    private static PolicyGroupKey Key(CommercialSensitivityIntent intent) => new(intent.Owner, intent.Group);

    private static CommercialSensitivityIntent Intent(int group) =>
        new(Guid.Empty, Guid.Empty, "owner", group.ToString("x32", CultureInfo.InvariantCulture), "lowering", 3, Sensitive: false);
}
