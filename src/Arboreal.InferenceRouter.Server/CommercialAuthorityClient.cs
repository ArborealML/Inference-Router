using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Threading.Channels;
using Arboreal.InferenceRouter.Lifecycle;

namespace Arboreal.InferenceRouter.Server;

internal sealed record CommercialAuthorityPeer(string SocketPath, string LeafSha256, int TimeoutMs);

// One registered session fences both policy and commercial writers. The peer must
// retain the prior writer fence through a missing release or unresolved egress.
internal sealed class CommercialAuthorityClient : IOwnedPolicyHeadAuthority, IOwnedPolicyGroupEvidenceAuthority, ICommercialSpendAuthority,
    ICommercialSpendWriter, ICommercialSubscriptionWriter, IEnrolledCommercialCredentialAuthority
{
    private readonly object _gate = new();
    private readonly CommercialAuthorityPeer _peer;
    private readonly string _manifest;
    private readonly X509Certificate2? _workstationIdentity;
    private readonly Guid _access;
    private readonly SslStream _lease;
    private readonly CancellationTokenSource _stop = new();
    private readonly Channel<CommercialSpendReceipt> _receipts = Channel.CreateBounded<CommercialSpendReceipt>(
        new BoundedChannelOptions(128) { SingleReader = true, SingleWriter = true });
    private readonly Channel<SubscriptionUpdate> _subscriptions = Channel.CreateBounded<SubscriptionUpdate>(
        new BoundedChannelOptions(128) { SingleReader = true, SingleWriter = true });
    private readonly Channel<CommercialSensitivityCommand> _commands = Channel.CreateBounded<CommercialSensitivityCommand>(
        new BoundedChannelOptions(16) { SingleReader = true, SingleWriter = true });
    private readonly WorkstationSensitivityMailbox? _workstationCommands;
    private readonly Task _watch;
    private readonly IReadOnlyDictionary<string, DirectChatProvider> _providers;
    private readonly IReadOnlySet<string> _subscriptionAccounts;
    private readonly HashSet<SubscriptionIngress> _pendingSubscriptions = [];
    private readonly HashSet<SubscriptionIngress> _confirmedSubscriptions = [];
    private readonly Queue<SubscriptionIngress> _confirmedSubscriptionOrder = [];
    private readonly Dictionary<string, long> _highestEpoch = new(StringComparer.Ordinal);
    private Dictionary<string, CommercialCredentialEpoch> _epochs;
    private readonly CommercialManagedWriterOpen? _managed;
    private Dictionary<ManagerAuthorityBinding, SignedManagerWriterGrant> _grants;
    private Action<bool>? _changed;
    private long _heardAt;
    private bool _current = true;
    private int _opened;

    private CommercialAuthorityClient(CommercialAuthorityPeer peer, string manifest, SslStream lease,
        IReadOnlyDictionary<string, DirectChatProvider> providers, IReadOnlySet<string> subscriptionAccounts,
        CommercialAuthorityReply grant, CommercialManagedWriterOpen? managed, X509Certificate2? workstationIdentity)
    {
        _peer = peer;
        _manifest = manifest;
        _workstationIdentity = workstationIdentity;
        _lease = lease;
        _providers = providers;
        _subscriptionAccounts = subscriptionAccounts;
        _managed = managed;
        _access = grant.Access;
        Domain = grant.Domain;
        Epoch = grant.Writer;
        if (workstationIdentity is not null) _workstationCommands = new(Epoch);
        EnrollmentStamp = grant.Enrollment!;
        ProvisionSpend = grant.ProvisionSpend;
        _epochs = ValidateEpochs(grant.Credentials);
        _grants = ValidateManagerGrants(grant.ManagerGrants);
        foreach (var item in _epochs.Values) _highestEpoch.Add(item.Provider, item.Epoch);
        _heardAt = TimeProvider.System.GetTimestamp();
        _watch = WatchAsync();
    }

    public Guid Domain { get; }
    public Guid Epoch { get; }
    public string EnrollmentStamp { get; }
    internal bool ProvisionSpend { get; }
    internal IAsyncEnumerable<CommercialSpendReceipt> ReadReconciliationAsync(CancellationToken ct) => _receipts.Reader.ReadAllAsync(ct);
    internal IAsyncEnumerable<SubscriptionUpdate> ReadSubscriptionsAsync(CancellationToken ct) => _subscriptions.Reader.ReadAllAsync(ct);
    internal IAsyncEnumerable<CommercialSensitivityCommand> ReadSensitivityAsync(CancellationToken ct) => _commands.Reader.ReadAllAsync(ct);

    internal IAsyncEnumerable<CommercialSensitivityCommand> ReadWorkstationSensitivityAsync(Guid store, string owner, Guid grant, CancellationToken ct)
    {
        var commands = _workstationCommands ?? throw Unavailable();
        commands.BindScope(store, owner, grant);
        return commands.ReadAllAsync(ct);
    }

    internal ManagerWriterIncarnation? Incarnation => _managed is null ? null : new(_managed.RecoveryEpoch, _managed.Ingress, Domain, Epoch, _manifest);
    internal SignedManagerWriterGrant? ManagerGrant(ManagerAuthorityBinding authority)
    {
        lock (_gate)
            return CurrentUnderGate() && _grants.GetValueOrDefault(authority) is { } signed &&
                signed.Grant.IsCurrent(DateTimeOffset.UtcNow) ? signed : null;
    }
    public bool IsCurrent { get { lock (_gate) return CurrentUnderGate(); } }

    private bool CurrentUnderGate() => _current &&
        TimeProvider.System.GetElapsedTime(_heardAt).TotalMilliseconds < _peer.TimeoutMs;

    [System.Diagnostics.CodeAnalysis.SuppressMessage("IDisposableAnalyzers.Correctness", "IDISP001:Dispose created",
        Justification = "A valid session transfers the authenticated stream to the client. Failed starts close it here.")]
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Microsoft.Reliability", "CA2000:Dispose objects before losing scope",
        Justification = "A valid session transfers the authenticated stream to the client. Failed starts close it here.")]
    internal static async Task<CommercialAuthorityClient> OpenAsync(CommercialAuthorityPeer peer, Guid domain, string manifest,
        IReadOnlyDictionary<string, DirectChatProvider> providers, IReadOnlySet<string> subscriptionAccounts, CancellationToken ct,
        CommercialManagedWriterOpen? managed = null, X509Certificate2? workstationIdentity = null)
    {
        if (workstationIdentity is not null && (managed is not null || providers.Count != 0 || subscriptionAccounts.Count != 0))
            throw Unavailable();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromMilliseconds(peer.TimeoutMs));
        var connection = await ConnectAsync(peer, workstationIdentity, deadline.Token).ConfigureAwait(false);
        try
        {
            var request = NewRequest(CommercialAuthorityOperation.Open, domain, manifest, Guid.Empty, Guid.Empty) with
            {
                ManagedWriter = managed,
                WorkstationLeaseMs = workstationIdentity is null ? 0 : peer.TimeoutMs,
            };
            var grant = await ExchangeAsync(connection, request, deadline.Token).ConfigureAwait(false);
            if (!grant.Accepted || grant.Access == Guid.Empty || !OperationHeadProtocol.IsCanonicalDigest(grant.Enrollment?.ToUpperInvariant()))
                throw Unavailable();
            return new(peer, manifest, connection, providers, subscriptionAccounts, grant, managed, workstationIdentity);
        }
        catch
        {
            await connection.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    internal void OnChanged(Action<bool>? changed)
    {
        bool current;
        lock (_gate)
        {
            _changed = changed;
            current = CurrentUnderGate();
        }
        if (!current) changed?.Invoke(false);
    }

    internal void FenceWorkstationPolicy()
    {
        if (_workstationIdentity is not null) Fence();
    }

    private Dictionary<string, CommercialCredentialEpoch> ValidateEpochs(CommercialCredentialEpoch[]? epochs)
    {
        if (epochs is null || epochs.Length > _providers.Count) throw Unavailable();
        var result = new Dictionary<string, CommercialCredentialEpoch>(StringComparer.Ordinal);
        foreach (var item in epochs)
            if (item is null || item.Epoch <= 0 || !_providers.TryGetValue(item.Provider, out var provider) ||
                provider.Account != item.Account || !result.TryAdd(item.Provider, item)) throw Unavailable();
        return result;
    }

    private Dictionary<ManagerAuthorityBinding, SignedManagerWriterGrant> ValidateManagerGrants(SignedManagerWriterGrant[]? grants)
    {
        if (_managed is null)
        {
            if (grants is not null) throw Unavailable();
            return [];
        }
        if (grants is null || grants.Length != _managed.Managers.Length) throw Unavailable();
        var incarnation = Incarnation;
        var result = new Dictionary<ManagerAuthorityBinding, SignedManagerWriterGrant>();
        foreach (var signed in grants)
            if (signed?.Grant is not { } grant || !grant.IsValid() || !grant.IsCurrent(DateTimeOffset.UtcNow) ||
                grant.Incarnation != incarnation || !_managed.Managers.Contains(grant.Authority) ||
                grant.RouterLeafSha256 != _managed.RouterLeafSha256 || signed.Signature is not { Length: 88 } ||
                !result.TryAdd(grant.Authority, signed)) throw Unavailable();
        return result;
    }

    private async Task WatchAsync()
    {
        long sequence = 0;
        try
        {
            while (true)
            {
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
                deadline.CancelAfter(TimeSpan.FromMilliseconds(_peer.TimeoutMs));
                var update = await BoundedJsonFrame.ReadAsync(_lease, CommercialAuthorityJson.Default.CommercialAuthorityUpdate,
                    CommercialAuthorityRequest.FrameLimit, deadline.Token).ConfigureAwait(false);
                if (update.Version != CommercialAuthorityRequest.CurrentVersion || update.Domain != Domain || update.Writer != Epoch ||
                    update.Sequence != checked(sequence + 1)) throw Unavailable();
                var next = ValidateEpochs(update.Credentials);
                SubscriptionIngress[] ingress = [];
                if (update.Subscriptions is { } subscriptions)
                {
                    if (!update.Current || subscriptions.Length > 32 || subscriptions.Any(row => row is not { Valid: true } ||
                        !_subscriptionAccounts.Contains(row.Account))) throw Unavailable();
                    ingress = subscriptions.Select(CommercialSubscription.Ingress).ToArray();
                }
                var grants = update.ManagerGrants is null ? null : ValidateManagerGrants(update.ManagerGrants);
                Action<bool>? changed;
                lock (_gate)
                {
                    if (!CurrentUnderGate()) throw Unavailable();
                    if (_workstationCommands is not null && update.Sensitivity is { } workstationCommand)
                    {
                        ValidateSensitivity(update, workstationCommand);
                        if (_workstationCommands.Deliver(workstationCommand) == WorkstationSensitivityDelivery.Invalid)
                            throw Unavailable();
                    }
                    // Replacement/drop is ordered with TryConsumeForCredential. An acknowledged
                    // removal precludes every new first-write decision under that epoch.
                    foreach (var item in next.Values)
                    {
                        if (_highestEpoch.TryGetValue(item.Provider, out var floor) && item.Epoch <= floor &&
                            _epochs.GetValueOrDefault(item.Provider)?.Epoch != item.Epoch) throw Unavailable();
                        _highestEpoch[item.Provider] = item.Epoch;
                    }
                    _heardAt = TimeProvider.System.GetTimestamp();
                    var same = next.Count == _epochs.Count && next.All(pair => _epochs.GetValueOrDefault(pair.Key) == pair.Value);
                    _epochs = next;
                    if (grants is not null)
                    {
                        foreach (var (manager, signed) in grants)
                        {
                            var prior = _grants[manager].Grant;
                            if (signed.Grant != prior && !signed.Grant.Advances(prior)) throw Unavailable();
                        }
                        _grants = grants;
                    }
                    _current = update.Current;
                    PublishSubscriptionIngress(ingress);
                    changed = !same || !update.Current || ingress.Length != 0 ? _changed : null;
                }
                changed?.Invoke(update.Current);
                if (update.Receipts is { } receipts)
                {
                    if (!update.Current || receipts.Length > 32) throw Unavailable();
                    foreach (var receipt in receipts)
                        if (receipt is null || !_receipts.Writer.TryWrite(receipt)) throw Unavailable();
                }
                if (update.Subscriptions is { } observations)
                    foreach (var item in observations)
                        if (!_subscriptions.Writer.TryWrite(item)) throw Unavailable();
                if (_workstationCommands is null && update.Sensitivity is { } command)
                {
                    ValidateSensitivity(update, command);
                    if (!_commands.Writer.TryWrite(command)) throw Unavailable();
                }
                sequence = update.Sequence;
                await BoundedJsonFrame.WriteAsync(_lease, new CommercialAuthorityUpdateAck(update.Version, Domain, Epoch, sequence),
                    CommercialAuthorityJson.Default.CommercialAuthorityUpdateAck, CommercialAuthorityRequest.FrameLimit, deadline.Token)
                    .ConfigureAwait(false);
                if (!update.Current) return;
            }
        }
        catch (Exception error) when (OwnedPrivatePolicy.IsRecoverableAuthorityFailure(error)) { Fence(); }
        finally
        {
            _receipts.Writer.TryComplete();
            _subscriptions.Writer.TryComplete();
            _commands.Writer.TryComplete();
            _workstationCommands?.Complete();
        }
    }

    private void ValidateSensitivity(CommercialAuthorityUpdate update, CommercialSensitivityCommand command)
    {
        if (!update.Current || _managed is null && _workstationCommands is null ||
            command.Domain != Domain || command.Writer != Epoch || command.Manifest != _manifest ||
            command.PolicyStore == Guid.Empty || command.Grant == Guid.Empty ||
            command.ExpectedRevision <= 0 || !OwnedPrivatePolicy.IsIdentifier(command.Operation) ||
            !OwnedPrivatePolicy.IsIdentifier(command.Owner) || !Guid.TryParseExact(command.Group, "N", out var group) ||
            command.Group != group.ToString("N")) throw Unavailable();
    }

    private void Fence()
    {
        Action<bool>? changed;
        lock (_gate)
        {
            changed = _current ? _changed : null;
            _current = false;
        }
        changed?.Invoke(false);
    }

    public bool AllowsRoute(DirectChatProvider provider)
    {
        lock (_gate) return CurrentUnderGate() && _epochs.TryGetValue(provider.Name, out var grant) && grant.Account == provider.Account;
    }

    public bool AllowsCredential(DirectChatProvider provider, long epoch) => AllowsCredential(provider.Account, provider.Name, epoch);

    public bool AllowsCredential(string account, string provider, long epoch)
    {
        lock (_gate) return CredentialUnderGate(account, provider, epoch);
    }

    private bool CredentialUnderGate(string account, string provider, long epoch) =>
        CurrentUnderGate() && _epochs.TryGetValue(provider, out var grant) && grant.Account == account && grant.Epoch == epoch;

    public bool TryConsumeForCredential(string account, string provider, long epoch, Func<bool> consume)
    {
        lock (_gate) return CredentialUnderGate(account, provider, epoch) && !PendingSubscription(account) && consume();
    }

    public bool IsSubscriptionCurrent(string account)
    {
        lock (_gate) return CurrentUnderGate() && !PendingSubscription(account);
    }

    private bool PendingSubscription(string account) => _pendingSubscriptions.Any(row => row.Account == account);

    private void PublishSubscriptionIngress(SubscriptionIngress[] ingress)
    {
        if (ingress.Length > 4096 || ingress.Any(row => row is null || !_subscriptionAccounts.Contains(row.Account) ||
            !CommercialSubscription.IsDigest(row.Stamp))) throw Unavailable();
        // The authority update stream and durable acknowledgments use distinct connections.
        // An already acknowledged frame in flight cannot reinstall a fence for the same bytes.
        foreach (var item in ingress)
            if (!_confirmedSubscriptions.Contains(item)) _pendingSubscriptions.Add(item);
        if (_pendingSubscriptions.Count > 4096) throw Unavailable();
    }

    internal bool TryConsumeWriter(Func<bool> consume)
    {
        lock (_gate) return CurrentUnderGate() && consume();
    }

    public async ValueTask<ControlledChatCredential?> FetchAsync(DirectChatCredentialRequest request, CancellationToken cancellationToken)
    {
        var provider = request.Provider;
        var lookup = new CommercialCredentialLookup(request.Invocation, request.Ticket, provider.Name, provider.Account,
            provider.CredentialReference, provider.Limits.KeyScope ?? provider.CredentialReference, provider.ChatUri.AbsoluteUri,
            request.Model.RequestId, request.Model.ServedId, request.BodySha256);
        var reply = await CallAsync(Request(CommercialAuthorityOperation.AcquireCredential) with { Credential = lookup }, cancellationToken)
            .ConfigureAwait(false);
        return reply.Accepted && reply.Credential is { } credential && AllowsCredential(provider, credential.Epoch) ? credential : null;
    }

    public ValueTask<ICommercialSpendWriter?> OpenExclusiveAsync(Guid domain, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return ValueTask.FromResult<ICommercialSpendWriter?>(domain == Domain && IsCurrent && Interlocked.Exchange(ref _opened, 1) == 0
            ? this : null);
    }

    async ValueTask<OwnedPolicyHead?> IOwnedPolicyHeadAuthority.ReadAsync(CancellationToken cancellationToken) =>
        Require(await CallAsync(Request(CommercialAuthorityOperation.ReadPolicy), cancellationToken).ConfigureAwait(false)).Policy;

    public async ValueTask<bool> CompareAndCommitAsync(OwnedPolicyHead? previous, OwnedPolicyHead proposed, CancellationToken cancellationToken) =>
        (await CallAsync(Request(CommercialAuthorityOperation.AdvancePolicy) with { PreviousPolicy = previous, ProposedPolicy = proposed },
            cancellationToken).ConfigureAwait(false)).Accepted;

    public async ValueTask<OwnedPolicyHead?> ReadAsync(Guid store, string owner, string group, CancellationToken cancellationToken) =>
        Require(await CallAsync(Request(CommercialAuthorityOperation.ReadGroup) with { PolicyStore = store, Owner = owner, Group = group },
            cancellationToken).ConfigureAwait(false)).Policy;

    public async ValueTask<bool> CompareAndCommitAsync(Guid store, string owner, string group, OwnedPolicyHead? previous,
        OwnedPolicyHead proposed, CancellationToken cancellationToken) =>
        (await CallAsync(Request(CommercialAuthorityOperation.AdvanceGroup) with { PolicyStore = store, Owner = owner, Group = group,
            PreviousPolicy = previous, ProposedPolicy = proposed }, cancellationToken).ConfigureAwait(false)).Accepted;

    public async ValueTask<CommercialSpendHead?> ReadAsync(string account, CancellationToken cancellationToken) =>
        Require(await CallAsync(Request(CommercialAuthorityOperation.ReadAccount) with { Account = account },
            cancellationToken).ConfigureAwait(false)).Account;

    public async ValueTask<bool> AdvanceAsync(string account, CommercialSpendHead? previous, CommercialSpendHead next,
        CancellationToken cancellationToken) =>
        (await CallAsync(Request(CommercialAuthorityOperation.AdvanceAccount) with { Account = account, PreviousAccount = previous,
            ProposedAccount = next }, cancellationToken).ConfigureAwait(false)).Accepted;

    public async ValueTask<bool> VerifyReceiptAsync(CommercialSpendReceipt receipt, CancellationToken cancellationToken) =>
        (await CallAsync(Request(CommercialAuthorityOperation.VerifyReceipt) with { Receipt = receipt },
            cancellationToken).ConfigureAwait(false)).Accepted;

    public async ValueTask<bool> CompareAndCommitEvidenceAsync(Guid store, string owner, string group, OwnedPolicyHead? previous,
        OwnedPolicyHead proposed, byte[] evidence, CancellationToken ct) => _workstationIdentity is null
        ? await CompareAndCommitAsync(store, owner, group, previous, proposed, ct).ConfigureAwait(false)
        : (await CallAsync(Request(CommercialAuthorityOperation.AdvanceGroup) with
            { PolicyStore = store, Owner = owner, Group = group, PreviousPolicy = previous, ProposedPolicy = proposed, GroupEvidence = evidence },
            ct).ConfigureAwait(false)).Accepted;

    public async ValueTask<IReadOnlyList<CommercialRateIngress>> ReadPendingRatesAsync(CancellationToken cancellationToken) =>
        Require(await CallAsync(Request(CommercialAuthorityOperation.ReadPendingRates), cancellationToken)
            .ConfigureAwait(false)).PendingRates ?? throw Unavailable();

    public async ValueTask<bool> AcknowledgeRateAsync(CommercialRateIngress ingress, CommercialSpendHead confirmed,
        CancellationToken cancellationToken) =>
        (await CallAsync(Request(CommercialAuthorityOperation.AcknowledgeRate) with { Account = ingress.Account, RateIngress = ingress,
            ProposedAccount = confirmed }, cancellationToken).ConfigureAwait(false)).Accepted;

    public async ValueTask<IReadOnlyList<SubscriptionIngress>> ReadPendingSubscriptionsAsync(CancellationToken cancellationToken)
    {
        var reply = Require(await CallAsync(Request(CommercialAuthorityOperation.ReadPendingSubscriptions), cancellationToken)
            .ConfigureAwait(false));
        var ingress = reply.PendingSubscriptions ?? throw Unavailable();
        lock (_gate) PublishSubscriptionIngress(ingress);
        return ingress;
    }

    public async ValueTask<bool> VerifySubscriptionAsync(SubscriptionUpdate update, CancellationToken cancellationToken) =>
        (await CallAsync(Request(CommercialAuthorityOperation.VerifySubscription) with { Account = update.Account, Subscription = update },
            cancellationToken).ConfigureAwait(false)).Accepted;

    public async ValueTask<bool> AcknowledgeSubscriptionAsync(SubscriptionIngress ingress, CommercialSpendHead confirmed,
        CancellationToken cancellationToken)
    {
        var accepted = (await CallAsync(Request(CommercialAuthorityOperation.AcknowledgeSubscription) with { Account = ingress.Account,
            SubscriptionIngress = ingress, ProposedAccount = confirmed }, cancellationToken).ConfigureAwait(false)).Accepted;
        if (accepted)
        {
            lock (_gate)
            {
                _pendingSubscriptions.Remove(ingress);
                if (_confirmedSubscriptions.Add(ingress))
                {
                    _confirmedSubscriptionOrder.Enqueue(ingress);
                    if (_confirmedSubscriptionOrder.Count > 4096)
                        _confirmedSubscriptions.Remove(_confirmedSubscriptionOrder.Dequeue());
                }
            }
        }
        return accepted;
    }
    internal async ValueTask<bool> AcknowledgeSensitivityAsync(CommercialSensitivityApplied applied, CancellationToken ct) =>
        (await CallAsync(Request(CommercialAuthorityOperation.AcknowledgeSensitivity) with { Sensitivity = applied }, ct)
            .ConfigureAwait(false)).Accepted;

    internal async ValueTask<bool> RequestSensitivityLoweringAsync(CommercialSensitivityIntent intent, CancellationToken ct,
        string? userAuthorization = null) =>
        (await CallAsync(Request(CommercialAuthorityOperation.RequestSensitivityLowering) with { SensitivityIntent = intent, UserLoweringAuthorization = userAuthorization }, ct)
            .ConfigureAwait(false)).Accepted;

    internal async ValueTask<VerifiedInferenceScope?> VerifyWorkstationCallerAsync(string digest, CancellationToken ct)
    {
        if (_workstationIdentity is null) throw Unavailable();
        var reply = Require(await CallAsync(Request(CommercialAuthorityOperation.VerifyWorkstationCaller) with
            { CallerProofSha256 = digest }, ct).ConfigureAwait(false));
        if (reply.WorkstationPrivateEngine is not { } engine || !OwnedPrivatePolicy.IsIdentifier(engine)) throw Unavailable();
        return reply.WorkstationCaller is { } caller && caller.IsValid() && caller.Proofs.Digests().Contains(digest, StringComparer.Ordinal)
            ? caller.Scope(digest, engine) : null;
    }

    internal async ValueTask<bool> ConfirmWorkstationCallerAsync(Guid conversation, Guid store, string owner, string group,
        byte[] rootEvidence, CancellationToken ct)
    {
        if (_workstationIdentity is null) throw Unavailable();
        var reply = await CallAsync(Request(CommercialAuthorityOperation.ConfirmWorkstationCaller) with
            { Conversation = conversation, PolicyStore = store, Owner = owner, Group = group, RootEvidence = rootEvidence }, ct).ConfigureAwait(false);
        return reply.Accepted;
    }

    private CommercialAuthorityRequest Request(CommercialAuthorityOperation operation) => NewRequest(operation, Domain, _manifest, Epoch, _access);

    private static CommercialAuthorityRequest NewRequest(CommercialAuthorityOperation operation, Guid domain, string manifest, Guid writer, Guid access) =>
        new(CommercialAuthorityRequest.CurrentVersion, operation, domain, manifest, Guid.NewGuid(), writer, access);

    private static CommercialAuthorityReply Require(CommercialAuthorityReply reply) => reply.Accepted ? reply : throw Unavailable();

    private async Task<CommercialAuthorityReply> CallAsync(CommercialAuthorityRequest request, CancellationToken ct)
    {
        if (!IsCurrent) throw Unavailable();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct, _stop.Token);
        deadline.CancelAfter(TimeSpan.FromMilliseconds(_peer.TimeoutMs));
        await using var connection = await ConnectAsync(_peer, _workstationIdentity, deadline.Token).ConfigureAwait(false);
        var reply = await ExchangeAsync(connection, request, deadline.Token,
            _workstationIdentity is null ? CommercialAuthorityRequest.FrameLimit : CommercialAuthorityRequest.WorkstationFrameLimit).ConfigureAwait(false);
        return IsCurrent ? reply : throw Unavailable();
    }

    private static async Task<CommercialAuthorityReply> ExchangeAsync(SslStream connection, CommercialAuthorityRequest request, CancellationToken ct,
        int frameLimit = CommercialAuthorityRequest.FrameLimit)
    {
        await BoundedJsonFrame.WriteAsync(connection, request, CommercialAuthorityJson.Default.CommercialAuthorityRequest,
            frameLimit, ct).ConfigureAwait(false);
        var reply = await BoundedJsonFrame.ReadAsync(connection, CommercialAuthorityJson.Default.CommercialAuthorityReply,
            frameLimit, ct).ConfigureAwait(false);
        return reply.Matches(request) ? reply : throw Unavailable();
    }

    [System.Diagnostics.CodeAnalysis.SuppressMessage("IDisposableAnalyzers.Correctness", "IDISP001:Dispose created",
        Justification = "The returned TLS stream owns the network stream and socket. Failed connections chain their disposal.")]
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Microsoft.Reliability", "CA2000:Dispose objects before losing scope",
        Justification = "The returned TLS stream owns the network stream and socket. Failed connections chain their disposal.")]
    private static async ValueTask<SslStream> ConnectAsync(CommercialAuthorityPeer peer, X509Certificate2? identity, CancellationToken ct)
    {
        var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        NetworkStream? network = null;
        SslStream? tls = null;
        try
        {
            await socket.ConnectAsync(new UnixDomainSocketEndPoint(peer.SocketPath), ct).ConfigureAwait(false);
            network = new NetworkStream(socket, ownsSocket: true);
            tls = new SslStream(network, leaveInnerStreamOpen: false,
                (_, remote, _, _) => remote?.GetCertHashString(HashAlgorithmName.SHA256) == peer.LeafSha256);
            await tls.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
            {
                TargetHost = "commercial-authority",
                ClientCertificates = identity is null ? null : [identity],
                AllowTlsResume = false,
            }, ct).ConfigureAwait(false);
            return tls;
        }
        catch
        {
            if (tls is not null) await tls.DisposeAsync().ConfigureAwait(false);
            else if (network is not null) await network.DisposeAsync().ConfigureAwait(false);
            else socket.Dispose();
            throw;
        }
    }

    // Spend owns its exclusive checkout. The containing serve process owns the shared
    // session and closes it only after both stores and the HTTP application retire.
    ValueTask IAsyncDisposable.DisposeAsync() => ValueTask.CompletedTask;

    internal async ValueTask CloseAsync()
    {
        Fence();
        await _stop.CancelAsync().ConfigureAwait(false);
        await _watch.ConfigureAwait(false);
        await _lease.DisposeAsync().ConfigureAwait(false);
        _stop.Dispose();
    }

    private static IOException Unavailable() => new("The configured commercial authority is unavailable.");
}
