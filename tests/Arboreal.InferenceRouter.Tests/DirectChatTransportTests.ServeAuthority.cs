using System.Collections.Concurrent;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Arboreal.InferenceRouter.Lifecycle;
using Arboreal.InferenceRouter.Server;
using Arboreal.InferenceRouter.Server.Commissioning;

namespace Arboreal.InferenceRouter.Tests;

public sealed partial class DirectChatTransportTests
{
    internal sealed class ExternalCommercialAuthority : IAsyncDisposable
    {
        private readonly Socket _listener = new(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        private readonly CancellationTokenSource _stop = new();
        private readonly object _gate = new();
        private readonly ConcurrentBag<Task> _connections = [];
        private readonly ConcurrentQueue<CommercialSpendReceipt> _reconciliation = [];
        private readonly ConcurrentQueue<SubscriptionUpdate> _subscriptionUpdates = [];
        private readonly ConcurrentDictionary<string, CommitHold> _accountHolds = new(StringComparer.Ordinal);
        private readonly ConcurrentQueue<CommercialSensitivityCommand> _sensitivity = [];
        private readonly Dictionary<string, CommercialSensitivityCommand> _sentCommands = new(StringComparer.Ordinal);
        private readonly HashSet<CommercialSensitivityIntent> _loweringIntents = [];
        private readonly Dictionary<string, CommercialSpendHead> _accounts = new(StringComparer.Ordinal);
        private readonly Dictionary<Guid, CommercialRateIngress> _pending = [];
        private readonly HashSet<CommercialSpendReceipt> _verified = [];
        private readonly HashSet<SubscriptionIngress> _subscriptionPending = [];
        private readonly X509Certificate2 _certificate;
        private readonly Task _accept;
        private Session? _session;
        private CommercialCredentialEpoch[] _credentials = [];
        private long _desired;
        private long _applied;
        private long _subscriptionFrames;
        private int _readCredentials;
        private long _heartbeatReceipts;

        internal ExternalCommercialAuthority(string endpoint, X509Certificate2 certificate)
        {
            Endpoint = endpoint;
            _certificate = certificate;
            _listener.Bind(new UnixDomainSocketEndPoint(endpoint));
            _listener.Listen(32);
            _accept = AcceptAsync();
        }

        internal string Endpoint { get; }
        internal Guid Domain { get; } = Guid.NewGuid();
        internal string Manifest { get; set; } = string.Empty;
        internal string Enrollment { get; set; } = string.Empty;
        internal OwnedPrivatePolicyTests.Authority Policy { get; } = new();
        internal OwnedPrivatePolicyTests.GroupAuthority Groups { get; } = new();
        internal TaskCompletionSource AccountCommitEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource ReleaseAccountCommit { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal int CredentialReads => Volatile.Read(ref _readCredentials);
        internal long HeartbeatReceipts => Interlocked.Read(ref _heartbeatReceipts);
        internal bool HasWriter { get { lock (_gate) return _session is not null; } }
        internal CommercialManagedWriterOpen? ApprovedManagedWriter { get; set; }
        internal X509Certificate2? ManagerGrantCertificate { get; set; }
        internal SignedManagerWriterGrant[]? LatestManagerGrants { get; private set; }
        internal TaskCompletionSource<CommercialSensitivityApplied> SensitivityApplied { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource<CommercialSensitivityApplied> LoweringApplied { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal CommercialSensitivityIntent[] LoweringIntents { get { lock (_gate) return [.. _loweringIntents]; } }
        internal int PendingRates { get { lock (_gate) return _pending.Count; } }
        internal int PendingSubscriptions { get { lock (_gate) return _subscriptionPending.Count; } }

        internal CommitHold HoldNextAccountWrite(string account)
        {
            var hold = new CommitHold();
            Assert.True(_accountHolds.TryAdd(account, hold));
            return hold;
        }

        internal void AnnounceSubscription(SubscriptionUpdate update, bool deliver = true)
        {
            lock (_gate) _subscriptionPending.Add(CommercialSubscription.Ingress(update));
            if (deliver) _subscriptionUpdates.Enqueue(update);
        }

        internal async Task RedeliverAcknowledgedSubscriptionAsync(SubscriptionUpdate update, CancellationToken ct)
        {
            var prior = Interlocked.Read(ref _subscriptionFrames);
            _subscriptionUpdates.Enqueue(update);
            await WaitUntilAsync(() => Interlocked.Read(ref _subscriptionFrames) > prior, ct);
        }

        internal async Task ChangeCredentialsAsync(CommercialCredentialEpoch[] credentials, CancellationToken ct)
        {
            long update;
            bool hasWriter;
            lock (_gate)
            {
                _credentials = credentials;
                update = ++_desired;
                hasWriter = _session is not null;
            }
            if (hasWriter) await WaitUntilAsync(() => Interlocked.Read(ref _applied) >= update, ct);
        }

        internal void Announce(CommercialSpendReceipt receipt)
        {
            lock (_gate)
            {
                Assert.True(_verified.Add(receipt));
                Assert.True(_pending.TryAdd(receipt.Attempt, CommercialSpendStore.DescribeRateIngress(receipt)));
            }
        }

        internal void Redeliver(CommercialSpendReceipt receipt) => _reconciliation.Enqueue(receipt);

        internal void ConfirmNoPaidWrite(CommercialSpendReceipt receipt)
        {
            Assert.True(receipt is { NeverSent: true, UpstreamRetired: true });
            lock (_gate) Assert.True(_verified.Add(receipt));
            Redeliver(receipt);
        }

        internal void SendSensitivity(Guid store, CommercialSensitivityGrant grant, string operation, long revision,
            bool sensitive = true, string? group = null)
        {
            lock (_gate)
            {
                var session = _session ?? throw new InvalidOperationException();
                var command = new CommercialSensitivityCommand(Domain, session.Writer, Manifest, store, grant.Id,
                    grant.Owner, group ?? grant.Group ?? throw new InvalidOperationException(), operation, revision, sensitive);
                _sentCommands[operation] = command;
                _sensitivity.Enqueue(command);
            }
        }

        internal void ApproveLowering(CommercialSensitivityIntent intent)
        {
            lock (_gate)
            {
                Assert.Contains(intent, _loweringIntents);
                SendSensitivity(intent.PolicyStore, new(intent.Grant, intent.Owner, intent.Group), intent.Operation,
                    intent.ExpectedRevision, intent.Sensitive);
            }
        }

        private async Task AcceptAsync()
        {
            try
            {
                while (true)
                {
                    var socket = await _listener.AcceptAsync(_stop.Token);
                    _connections.Add(ServeAsync(socket));
                }
            }
            catch (OperationCanceledException) when (_stop.IsCancellationRequested) { }
        }

        [System.Diagnostics.CodeAnalysis.SuppressMessage("IDisposableAnalyzers.Correctness", "IDISP007:Don't dispose injected",
            Justification = "An accepted socket has exactly one handler and transfers disposal ownership to it.")]
        private async Task ServeAsync(Socket socket)
        {
            using (socket)
            {
                try
                {
                    if (!HeadReadV1Endpoint.IsAuthorizedRequester(socket, OperationHeadLinux.EffectiveUid())) return;
                    using var network = new NetworkStream(socket, ownsSocket: false);
                    using var tls = new SslStream(network, leaveInnerStreamOpen: true);
                    await tls.AuthenticateAsServerAsync(new SslServerAuthenticationOptions { ServerCertificate = _certificate }, _stop.Token);
                    var request = await BoundedJsonFrame.ReadAsync(tls, CommercialAuthorityJson.Default.CommercialAuthorityRequest,
                        CommercialAuthorityRequest.FrameLimit, _stop.Token);
                    if (request.Version != CommercialAuthorityRequest.CurrentVersion || request.Domain != Domain ||
                        request.Manifest != Manifest || request.Nonce == Guid.Empty) return;
                    var shell = new CommercialAuthorityReply(request.Version, request.Operation, Domain, Manifest, request.Nonce, request.Writer, false);
                    if (request.Operation == CommercialAuthorityOperation.Open)
                    {
                        await OpenAsync(tls, request, shell);
                        return;
                    }
                    lock (_gate)
                        if (_session is null || request.Writer != _session.Writer || request.Access != _session.Access) return;
                    var result = await DecideAsync(request, shell);
                    await BoundedJsonFrame.WriteAsync(tls, result, CommercialAuthorityJson.Default.CommercialAuthorityReply,
                        CommercialAuthorityRequest.FrameLimit, _stop.Token);
                }
                catch (Exception error) when (OperationHeadTransport.IsUnavailable(error)) { }
            }
        }

        private async Task OpenAsync(SslStream tls, CommercialAuthorityRequest request, CommercialAuthorityReply shell)
        {
            Session? session = null;
            CommercialAuthorityReply reply;
            lock (_gate)
            {
                if (_session is null && request.Writer == Guid.Empty && request.Access == Guid.Empty && ManagedApproved(request.ManagedWriter))
                {
                    _session = session = new(Guid.NewGuid(), Guid.NewGuid());
                    LatestManagerGrants = request.ManagedWriter is { } managed ? Sign(managed, session.Writer, request.Manifest) : null;
                    reply = shell with { Accepted = true, Writer = session.Writer, Access = session.Access, Enrollment = Enrollment,
                        Credentials = _credentials, ProvisionSpend = _accounts.Count == 0, ManagerGrants = LatestManagerGrants };
                }
                else reply = shell;
            }
            try
            {
                await BoundedJsonFrame.WriteAsync(tls, reply, CommercialAuthorityJson.Default.CommercialAuthorityReply,
                    CommercialAuthorityRequest.FrameLimit, _stop.Token);
                if (session is null) return;
                for (long sequence = 1; ; sequence++)
                {
                    CommercialCredentialEpoch[] credentials;
                    long generation;
                    lock (_gate)
                    {
                        credentials = _credentials;
                        generation = _desired;
                    }
                    CommercialSpendReceipt[]? receipts = _reconciliation.TryDequeue(out var receipt) ? [receipt] : null;
                    SubscriptionUpdate[]? subscriptions = _subscriptionUpdates.TryDequeue(out var subscription) ? [subscription] : null;
                    _sensitivity.TryDequeue(out var command);
                    await BoundedJsonFrame.WriteAsync(tls, new(CommercialAuthorityRequest.CurrentVersion, Domain, session.Writer,
                        sequence, Current: true, credentials, receipts, subscriptions, Sensitivity: command), CommercialAuthorityJson.Default.CommercialAuthorityUpdate,
                        CommercialAuthorityRequest.FrameLimit, _stop.Token);
                    var ack = await BoundedJsonFrame.ReadAsync(tls, CommercialAuthorityJson.Default.CommercialAuthorityUpdateAck,
                        CommercialAuthorityRequest.FrameLimit, _stop.Token);
                    Assert.Equal(new(CommercialAuthorityRequest.CurrentVersion, Domain, session.Writer, sequence), ack);
                    if (subscriptions is not null) Interlocked.Increment(ref _subscriptionFrames);
                    Interlocked.Exchange(ref _applied, generation);
                    Interlocked.Increment(ref _heartbeatReceipts);
                    await Task.Delay(TimeSpan.FromMilliseconds(40), _stop.Token);
                }
            }
            finally
            {
                lock (_gate) if (ReferenceEquals(session, _session)) _session = null;
            }
        }

        private bool ManagedApproved(CommercialManagedWriterOpen? proposed) => ApprovedManagedWriter is not { } expected
            ? proposed is null : proposed is not null && proposed.Reservation == expected.Reservation &&
                proposed.RecoveryEpoch == expected.RecoveryEpoch && proposed.Ingress == expected.Ingress &&
                proposed.RouterLeafSha256 == expected.RouterLeafSha256 && proposed.Managers.SequenceEqual(expected.Managers);

        private SignedManagerWriterGrant[] Sign(CommercialManagedWriterOpen managed, Guid writer, string manifest)
        {
            using var key = ManagerGrantCertificate!.GetECDsaPrivateKey()!;
            var incarnation = new ManagerWriterIncarnation(managed.RecoveryEpoch, managed.Ingress, Domain, writer, manifest);
            var now = DateTimeOffset.UtcNow;
            return [.. managed.Managers.Select(manager => Create(manager))];

            SignedManagerWriterGrant Create(ManagerAuthorityBinding manager)
            {
                var grant = new ManagerWriterGrant(manager, incarnation, managed.RouterLeafSha256, now.AddSeconds(-5), now.AddMinutes(4));
                return new(grant, Convert.ToBase64String(key.SignHash(ManagerWriterGate.Digest(grant))));
            }
        }

        private async Task<CommercialAuthorityReply> DecideAsync(CommercialAuthorityRequest request, CommercialAuthorityReply reply)
        {
            var ct = _stop.Token;
            switch (request.Operation)
            {
                case CommercialAuthorityOperation.ReadPolicy:
                    return reply with { Accepted = true, Policy = await Policy.ReadAsync(ct) };
                case CommercialAuthorityOperation.AdvancePolicy when request.ProposedPolicy is { } proposedPolicy:
                    return reply with { Accepted = await Policy.CompareAndCommitAsync(request.PreviousPolicy, proposedPolicy, ct) };
                case CommercialAuthorityOperation.ReadGroup when request.Owner is { } owner && request.Group is { } group:
                    return reply with { Accepted = true, Policy = await Groups.ReadAsync(request.PolicyStore, owner, group, ct) };
                case CommercialAuthorityOperation.AdvanceGroup when request.Owner is { } owner && request.Group is { } group &&
                    request.ProposedPolicy is { } proposedGroup:
                    return reply with { Accepted = await Groups.CompareAndCommitAsync(request.PolicyStore, owner, group,
                        request.PreviousPolicy, proposedGroup, ct) };
                case CommercialAuthorityOperation.AdvanceAccount when request.ProposedAccount is { } head && request.Account is { } account:
                    if (head.Sequence == 2)
                    {
                        AccountCommitEntered.TrySetResult();
                        await ReleaseAccountCommit.Task.WaitAsync(ct);
                    }
                    if (_accountHolds.TryRemove(account, out var hold))
                    {
                        hold.Entered.TrySetResult();
                        await hold.Release.Task.WaitAsync(ct);
                    }
                    lock (_gate)
                    {
                        if (_session?.Writer != request.Writer || _accounts.GetValueOrDefault(account) != request.PreviousAccount) return reply;
                        _accounts[account] = head;
                        return reply with { Accepted = true };
                    }
                case CommercialAuthorityOperation.ReadAccount when request.Account is { } account:
                    lock (_gate) return reply with { Accepted = true, Account = _accounts.GetValueOrDefault(account) };
                case CommercialAuthorityOperation.AcquireCredential when request.Credential is { } lookup:
                    Interlocked.Increment(ref _readCredentials);
                    lock (_gate)
                    {
                        var epoch = _credentials.FirstOrDefault(value => value.Provider == lookup.Provider && value.Account == lookup.Account);
                        return epoch is not null && lookup.Attempt != Guid.Empty && lookup.BodySha256.Length == 64
                            ? reply with { Accepted = true, Credential = new(epoch.Epoch, "external-fixture-token") } : reply;
                    }
                case CommercialAuthorityOperation.ReadPendingRates:
                    lock (_gate) return reply with { Accepted = true, PendingRates = [.. _pending.Values] };
                case CommercialAuthorityOperation.VerifyReceipt when request.Receipt is { } receipt:
                    lock (_gate) return reply with { Accepted = _verified.Contains(receipt) };
                case CommercialAuthorityOperation.AcknowledgeRate when request.RateIngress is { } ingress:
                    lock (_gate)
                    {
                        if (_pending.GetValueOrDefault(ingress.Attempt) != ingress ||
                            _accounts.GetValueOrDefault(ingress.Account) != request.ProposedAccount) return reply;
                        _pending.Remove(ingress.Attempt);
                        return reply with { Accepted = true };
                    }
                case CommercialAuthorityOperation.ReadPendingSubscriptions:
                    lock (_gate) return reply with { Accepted = true, PendingSubscriptions = [.. _subscriptionPending] };
                case CommercialAuthorityOperation.VerifySubscription when request.Subscription is { } subscription:
                    lock (_gate) return reply with { Accepted = _subscriptionPending.Contains(CommercialSubscription.Ingress(subscription)) };
                case CommercialAuthorityOperation.AcknowledgeSubscription when request.SubscriptionIngress is { } subscriptionIngress:
                    lock (_gate)
                    {
                        if (_accounts.GetValueOrDefault(subscriptionIngress.Account) != request.ProposedAccount) return reply;
                        return reply with { Accepted = _subscriptionPending.Remove(subscriptionIngress) };
                    }
                case CommercialAuthorityOperation.AcknowledgeSensitivity when request.Sensitivity is { } applied:
                    lock (_gate)
                    {
                        if (_sentCommands.GetValueOrDefault(applied.Command.Operation) != applied.Command ||
                            applied.Command.Writer != _session?.Writer || applied.Revision <= applied.Command.ExpectedRevision ||
                            applied.PossibleExposures < 0) return reply;
                        (applied.Command.Sensitive ? SensitivityApplied : LoweringApplied).TrySetResult(applied);
                        return reply with { Accepted = true };
                    }
                case CommercialAuthorityOperation.RequestSensitivityLowering when request.SensitivityIntent is { Sensitive: false } intent:
                    lock (_gate)
                    {
                        _loweringIntents.Add(intent);
                        return reply with { Accepted = true };
                    }
                default:
                    return reply;
            }
        }

        public async ValueTask DisposeAsync()
        {
            await _stop.CancelAsync();
            await _accept;
            await Task.WhenAll(_connections);
            _listener.Dispose();
            _stop.Dispose();
        }

        private sealed record Session(Guid Writer, Guid Access);
    }
}
