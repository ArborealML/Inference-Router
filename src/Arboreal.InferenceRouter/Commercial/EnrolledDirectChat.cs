using System.Collections.Frozen;
using System.Net;
using System.Net.Security;
using System.Security.Cryptography.X509Certificates;

namespace Arboreal.InferenceRouter;

internal interface IEnrolledCommercialCredentialAuthority
{
    // Both checks are local to the external writer session. Network evidence is
    // fetched before the final decision, which is ordered by the writer's fence.
    bool AllowsRoute(DirectChatProvider provider);
    bool AllowsCredential(DirectChatProvider provider, long epoch);
    ValueTask<ControlledChatCredential?> FetchAsync(DirectChatCredentialRequest request, CancellationToken cancellationToken);
}

internal sealed record EnrolledCommercialRoute(DirectChatProvider Provider, IReadOnlyList<IPAddress> Addresses, byte[]? TrustAnchor);

internal sealed class EnrolledDirectChat : DirectChatDispatch
{
    private readonly IEnrolledCommercialCredentialAuthority _authority;
    private readonly FrozenDictionary<string, EnrolledCommercialRoute> _routes;
    private readonly FrozenDictionary<string, string> _equivalences;

    internal EnrolledDirectChat(CommercialSpendStore spend, IEnrolledCommercialCredentialAuthority authority,
        IEnumerable<EnrolledCommercialRoute> routes, IReadOnlyDictionary<string, string> privateEquivalences)
    {
        Spend = spend;
        _authority = authority;
        _routes = routes.ToFrozenDictionary(static item => item.Provider.Name, StringComparer.Ordinal);
        _equivalences = privateEquivalences.ToFrozenDictionary(StringComparer.Ordinal);
    }

    internal override IReadOnlyDictionary<string, string> PrivateEquivalences => _equivalences;

    internal bool Matches(RouterConfig config, OwnedPrivatePolicy policy) => Spend!.UsesPolicy(policy.Store) &&
        config.Engines.Values.All(static engine => engine.ApiKey is null && engine.ApiKeyFile is null) &&
        config.CommercialProviders.Values.Where(static provider => provider.Enabled).Count() == _routes.Count &&
        config.CommercialProviders.Values.Where(static provider => provider.Enabled).All(provider => Declares(provider)) &&
        _routes.Values.All(static route => route.Provider.ChatUri.Scheme == Uri.UriSchemeHttps && route.Addresses.Count > 0);

    private bool Declares(DirectChatProvider provider) =>
        _routes.TryGetValue(provider.Name, out var route) && ReferenceEquals(provider, route.Provider);

    internal override bool Allows(DirectChatProvider provider) => Declares(provider) && _authority.AllowsRoute(provider);

    internal bool Allows(OwnedTicketPolicy policy, DirectChatProvider provider) =>
        policy.Capability == PrivateDestinationCapability.Chat && policy.Scope.Permits(OwnedInferencePermission.CommercialInference) &&
        policy.Group.Allow is null && policy.Group.Deny.Length == 0 && policy.Scope.Allow is null && policy.Scope.Deny.Length == 0 &&
        Spend!.AllowsOwnedGroup(policy.Group) && Allows(provider);

    internal override bool AllowsSpend(RouterTicket ticket, DirectChatProvider provider) =>
        ticket.OwnedPolicy is { } policy && Allows(policy, provider);

    protected override ValueTask<ControlledChatCredential?> FetchCredentialAsync(DirectChatCredentialRequest request, CancellationToken ct) =>
        Allows(request.Provider) ? _authority.FetchAsync(request, ct) : ValueTask.FromResult<ControlledChatCredential?>(null);

    protected override ValueTask<IDirectChatWritePermit?> IssueAsync(DirectChatBinding binding, CancellationToken ct) =>
        ValueTask.FromResult<IDirectChatWritePermit?>(!ct.IsCancellationRequested && _authority.AllowsCredential(binding.Provider, binding.CredentialEpoch)
            ? new Permit(binding) : null);

    [System.Diagnostics.CodeAnalysis.SuppressMessage("Microsoft.Reliability", "CA2000:Dispose objects before losing scope",
        Justification = "TLS owns the network stream. The returned stream transfers to the verified serializer and failures close it here.")]
    [System.Diagnostics.CodeAnalysis.SuppressMessage("IDisposableAnalyzers.Correctness", "IDISP001:Dispose created",
        Justification = "TLS owns the network stream. The returned stream transfers to the verified serializer and failures close it here.")]
    protected override async ValueTask<Stream> ConnectAsync(DirectChatProvider provider, CancellationToken ct)
    {
        if (!Allows(provider)) throw Unavailable();
        var route = _routes[provider.Name];
        var host = provider.ChatUri.IdnHost.Trim('[', ']');
        var addresses = await Dns.GetHostAddressesAsync(host, ct).ConfigureAwait(false);
        var address = route.Addresses.FirstOrDefault(addresses.Contains);
        if (address is null || !Allows(provider)) throw Unavailable();
        using var root = route.TrustAnchor is { } der ? X509CertificateLoader.LoadCertificate(der) : null;
        var chain = new X509ChainPolicy { DisableCertificateDownloads = true, RevocationMode = X509RevocationMode.NoCheck };
        if (root is not null)
        {
            chain.TrustMode = X509ChainTrustMode.CustomRootTrust;
            chain.CustomTrustStore.Add(root);
        }
        var network = await ConnectSocketAsync(address, provider.ChatUri.Port, ct).ConfigureAwait(false);
        SslStream? tls = null;
        try
        {
            tls = new SslStream(network, leaveInnerStreamOpen: false);
            await tls.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
            {
                TargetHost = host,
                CertificateChainPolicy = chain,
                ApplicationProtocols = [SslApplicationProtocol.Http11],
                AllowTlsResume = false,
            }, ct).ConfigureAwait(false);
            if (tls.NegotiatedApplicationProtocol != default && tls.NegotiatedApplicationProtocol != SslApplicationProtocol.Http11)
                throw Unavailable();
            return tls;
        }
        catch
        {
            await (tls is null ? network : tls).DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    private sealed class Permit(DirectChatBinding approved) : IDirectChatWritePermit
    {
        private int _used;
        public bool IsPrepared(DirectChatBinding binding) => approved == binding && Volatile.Read(ref _used) == 0;
        public bool TryConsume(DirectChatBinding binding) => approved == binding && Interlocked.CompareExchange(ref _used, 1, 0) == 0;
    }
}
