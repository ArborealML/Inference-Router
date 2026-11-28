using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using Arboreal.InferenceRouter.Lifecycle;

namespace Arboreal.InferenceRouter.Server;

internal sealed partial class AuthenticatedRemoteHostClient
{
    private readonly SemaphoreSlim _grantWriter = new(1);
    private ManagerWriterGrant? _installedGrant;

    private async ValueTask<bool> EnsureGrantAsync(CancellationToken ct)
    {
        if (_commercial?.ManagerGrant(_authority) is not { } approved) return false;
        if (Volatile.Read(ref _installedGrant) == approved.Grant) return true;
        await _grantWriter.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_commercial.ManagerGrant(_authority) is not { } current) return false;
            if (_installedGrant == current.Grant) return true;
            using var request = await CreateRequestAsync("/delegation", current, RemoteManagerJson.Default.SignedManagerWriterGrant,
                ReadOnlyMemory<byte>.Empty, ct).ConfigureAwait(false);
            using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode ||
                await ReadFramedAsync(response, RemoteManagerJson.Default.ManagerWriterGrant, ct).ConfigureAwait(false) != current.Grant)
                return false;
            Volatile.Write(ref _installedGrant, current.Grant);
            return true;
        }
        finally { _grantWriter.Release(); }
    }

    private ManagerOfferAuthorization? Authorization(RouterTicket ticket, VerifiedDispatchTarget recipe)
    {
        if (_commercial?.Incarnation is not { } writer || _commercial.ManagerGrant(_authority) is null ||
            _managerPolicy is not { } policy || ticket.OwnedPolicy is not { } scope ||
            !policy.IsCurrent(scope) || !policy.Allows(scope, recipe.Engine)) return null;
        var canonical = FormattableString.Invariant($"{(int)scope.Scope.Permissions}\n{(int)scope.Capability}\n{scope.Group.Sensitive}\n{Restrictions(scope.Scope.Allow)}\n{Restrictions(scope.Scope.Deny)}\n{Restrictions(scope.Group.Allow)}\n{Restrictions(scope.Group.Deny)}");
        var digest = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(canonical)));
        return new(writer, policy.Store.Identity, scope.Key.Owner, scope.Key.Group, scope.Group.Revision, digest);

        static string Restrictions(string[]? names) => names is null ? "*" : string.Join(',', names);
    }

    private static OwnedPolicyAttempt NewIntent(RouterTicket ticket, ManagerOffer offer, byte[] frame) =>
        new(ticket, offer.Recipe.Engine, offer.Operation, Convert.ToHexString(SHA256.HashData(frame)),
            application: offer.Kind == ManagerOfferKind.Dispatch);

    private async Task FinishIntentAsync(OwnedPolicyAttempt intent, ManagerOffer offer)
    {
        var row = _writerJournal?.Read().Tickets.FirstOrDefault(ticket => ticket.Id == offer.Ticket);
        var use = offer.Kind == ManagerOfferKind.Activate ? row?.Activation : row?.Dispatch;
        if (use is { Proof: not null } && use.Offer == offer) intent.ObserveTerminal();
        await _managerPolicy!.Store.FinishIntentAsync(intent).ConfigureAwait(false);
    }

    private Task<VerifiedInstanceExchange> SendEffectAsync(string endpoint, ManagerOffer offer, byte[] frame,
        ReadOnlyMemory<byte> body, OwnedPolicyAttempt intent, CancellationToken ct)
    {
        var authority = offer.Authority;
        var route = offer.Route ?? new VerifiedInstanceRoute(authority.Domain, authority.Generation, offer.Recipe.Engine,
            offer.Recipe.PlanDigest, "manager", offer.Recipe.Tier, 0, 0);
        var expected = new VerifiedInstanceInvocation(route, offer.Operation, new Uri(_endpoint, ManagerTransportServer.Prefix + endpoint));
        return new VerifiedInstanceTransport(expected, new EffectIssuer(this, expected, offer, intent, ct))
            .SendAsync(expected, body, authorization: null, ct, frame);
    }

    private sealed class EffectIssuer(AuthenticatedRemoteHostClient owner, VerifiedInstanceInvocation expected,
        ManagerOffer offer, OwnedPolicyAttempt intent, CancellationToken effectCancellation) : IVerifiedInstanceStreamIssuer
    {
        [System.Diagnostics.CodeAnalysis.SuppressMessage("Microsoft.Reliability", "CA2000:Dispose objects before losing scope",
            Justification = "The verified grant takes ownership of the authenticated stream, or this method closes the failed handshake.")]
        [System.Diagnostics.CodeAnalysis.SuppressMessage("IDisposableAnalyzers.Correctness", "IDISP001:Dispose created",
            Justification = "The verified grant takes ownership of the authenticated stream, or this method closes the failed handshake.")]
        public async ValueTask<VerifiedInstanceGrant?> CheckoutAsync(VerifiedInstanceInvocation invocation, CancellationToken ct)
        {
            if (invocation != expected || owner._commercial?.ManagerGrant(offer.Authority) is null ||
                owner._managerPolicy?.IsCurrent(intent.Policy) != true) return null;
            using var budget = StartBudget(IoTimeout, ct);
            var socket = new Socket(SocketType.Stream, ProtocolType.Tcp);
            NetworkStream? network = null;
            SslStream? tls = null;
            try
            {
                await socket.ConnectAsync(owner._endpoint.IdnHost, owner._endpoint.Port, budget.Token).ConfigureAwait(false);
                network = new NetworkStream(socket, ownsSocket: true);
                tls = new SslStream(network, leaveInnerStreamOpen: false,
                    (_, remote, _, _) => remote?.GetCertHashString(HashAlgorithmName.SHA256) == owner._pinnedLeaf);
                await tls.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
                {
                    TargetHost = owner._endpoint.IdnHost,
                    ClientCertificates = [owner._routerCertificate],
                    ApplicationProtocols = [SslApplicationProtocol.Http11],
                    AllowTlsResume = false,
                }, budget.Token).ConfigureAwait(false);
                if (tls.NegotiatedApplicationProtocol != SslApplicationProtocol.Http11)
                    throw new HttpRequestException("The manager could not establish its HTTP/1.1 transport.");
                return new(invocation, tls, tls.DisposeAsync);
            }
            catch
            {
                if (tls is not null) await tls.DisposeAsync().ConfigureAwait(false);
                else if (network is not null) await network.DisposeAsync().ConfigureAwait(false);
                else socket.Dispose();
                throw;
            }
        }

        public IAsyncDisposable? TryAuthorizeFirstWrite(VerifiedInstanceGrant grant) => grant.Invocation == expected &&
            owner._writerJournal?.Available == true && owner._managerPolicy!.Allows(intent.Policy, offer.Recipe.Engine) &&
            owner._managerPolicy.Store.TryClaimIntent(intent, () => owner._commercial?.ManagerGrant(offer.Authority)?.Grant.Incarnation ==
                offer.Authorization?.Writer && offer.Deadline > DateTimeOffset.UtcNow, effectCancellation) ? Permit.Instance : null;

        private sealed class Permit : IAsyncDisposable
        {
            internal static readonly Permit Instance = new();
            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }
}
