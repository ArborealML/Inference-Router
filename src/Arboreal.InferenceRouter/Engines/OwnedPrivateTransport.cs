using System.Net.Http.Headers;
using System.Security.Cryptography;

namespace Arboreal.InferenceRouter;

internal class OwnedPolicyAttempt(RouterTicket ticket, string engine, Guid attempt, string bodyAuthenticator,
    bool application = true)
{
    private readonly CancellationTokenSource? _execution = ticket.ExecCts;
    private int _terminalObserved;
    private int _consumed;

    internal OwnedTicketPolicy Policy { get; } = ticket.OwnedPolicy!;
    internal RouterTicket Ticket => ticket;
    internal PolicyGroupKey Key => Policy.Key;
    internal OwnedPolicyStore.AttemptRecord Record { get; } = new(attempt.ToString("N"), ticket.Id, engine,
        ticket.OwnedPolicy!.Group.Revision, bodyAuthenticator);
    internal bool Consumed => Volatile.Read(ref _consumed) != 0;
    internal bool TerminalObserved => Volatile.Read(ref _terminalObserved) != 0;

    internal void Consume()
    {
        Volatile.Write(ref _consumed, 1);
        if (application) Volatile.Write(ref ticket.PrivateAttemptDisposition, 2);
    }

    internal void ObserveTerminal() => Volatile.Write(ref _terminalObserved, 1);

    internal void RequestCancellation()
    {
        try { _ = _execution?.CancelAsync(); }
        catch (ObjectDisposedException) { /* The local execution registration already retired. */ }
    }
}

internal sealed class OwnedPrivateAttempt : OwnedPolicyAttempt, IDisposable
{
    internal static readonly HttpRequestOptionsKey<OwnedPrivateAttempt> RequestOption = new("AIR owned private attempt");
    private HttpRequestMessage? _request;
    private HttpContent? _projectedContent;
    private readonly Uri _uri;
    private Dictionary<string, string[]>? _headers;
    private Dictionary<string, string[]>? _contentHeaders;
    private byte[]? _projectedBody;
    private readonly byte[] _fingerprintKey;
    private readonly byte[] _bodyAuthenticator;
    private readonly Version _version;
    private readonly HttpVersionPolicy _versionPolicy;
    private LocalLifecycleGroup.Lease? _localLease;
    internal OwnedPrivateAttempt(RouterTicket ticket, EngineRuntime engine, Func<HttpRequestMessage> project, byte[] body,
        byte[] fingerprintKey)
        : this(ticket, engine, project, body, fingerprintKey, HMACSHA256.HashData(fingerprintKey, body))
    {
    }

    private OwnedPrivateAttempt(RouterTicket ticket, EngineRuntime engine, Func<HttpRequestMessage> project, byte[] body,
        byte[] fingerprintKey, byte[] bodyAuthenticator)
        : base(ticket, engine.Name, Guid.NewGuid(), Convert.ToHexStringLower(bodyAuthenticator))
    {
        _projectedBody = body;
        _fingerprintKey = fingerprintKey;
        _bodyAuthenticator = bodyAuthenticator;
        var request = project();
        _request = request;
        _projectedContent = request.Content!;
        _ = _projectedContent.Headers.ContentLength;
        _uri = request.RequestUri!;
        _version = request.Version;
        _versionPolicy = request.VersionPolicy;
        _headers = CaptureHeaders(request.Headers);
        _contentHeaders = CaptureHeaders(_projectedContent.Headers);
        Engine = engine;
    }

    internal HttpRequestMessage Request => _request!;
    internal EngineRuntime Engine { get; }

    internal void BindLocalLease(LocalLifecycleGroup.Lease lease)
    {
        if (!ReferenceEquals(lease.Request.Ticket, Ticket) || !ReferenceEquals(lease.Engine, Engine) ||
            Interlocked.CompareExchange(ref _localLease, lease, null) is not null)
            throw new RouterRequestException("policy_route_denied", "the shared private request cannot bind the local lease");
    }

    internal bool HoldsLocalLease() =>
        Volatile.Read(ref _localLease)?.HoldsResident(Engine, Ticket.Model) == true && !Ticket.IsTerminal;

    public void Dispose()
    {
        _request?.Dispose();
        _request = null;
        _projectedContent = null;
        _projectedBody = null;
        _headers = null;
        _contentHeaders = null;
    }

    internal bool Matches(EngineRuntime engine, HttpRequestMessage request) => ReferenceEquals(_request, request) &&
        ReferenceEquals(Engine, engine) && request.Method == HttpMethod.Post && request.RequestUri == _uri &&
        request.Version == _version && request.VersionPolicy == _versionPolicy &&
        ReferenceEquals(request.Content, _projectedContent) && request.Content is { } content &&
        MatchHeaders(_headers!, request.Headers) && MatchHeaders(_contentHeaders!, content.Headers) && BodyMatches();

    private bool BodyMatches()
    {
        Span<byte> check = stackalloc byte[SHA256.HashSizeInBytes];
        HMACSHA256.HashData(_fingerprintKey, _projectedBody!, check);
        return CryptographicOperations.FixedTimeEquals(_bodyAuthenticator, check);
    }

    internal void AlterProjectedBodyForTests() => _projectedBody![0] ^= 1;

    private static Dictionary<string, string[]> CaptureHeaders(HttpHeaders headers) => headers.NonValidated.ToDictionary(
        static row => row.Key, static row => row.Value.ToArray(), StringComparer.OrdinalIgnoreCase);

    private static bool MatchHeaders(Dictionary<string, string[]> frozen, HttpHeaders headers)
    {
        var actual = headers.NonValidated;
        return actual.Count == frozen.Count && actual.All(row => frozen.TryGetValue(row.Key, out var values) &&
            row.Value.SequenceEqual(values, StringComparer.Ordinal));
    }
}

internal sealed class OwnedPrivateTransport(OwnedPrivatePolicy policy, EngineRuntime engine, Uri models, Uri serving,
    HttpMessageHandler inner, bool requireLocalLease = false) : DelegatingHandler(inner)
{
    internal static readonly HttpRequestOptionsKey<bool> ServiceProbe = new("AIR enrolled private service probe");

    [System.Diagnostics.CodeAnalysis.SuppressMessage("Microsoft.Reliability", "CA2000:Dispose objects before losing scope",
        Justification = "DelegatingHandler owns its inner handler. EngineRuntime closes this transport after the final active use.")]
    internal OwnedPrivateTransport(OwnedPrivatePolicy policy, EngineRuntime engine, Uri models, Uri serving)
        : this(policy, engine, models, serving, new HttpClientHandler
        {
            AutomaticDecompression = System.Net.DecompressionMethods.None,
            AllowAutoRedirect = false,
            UseProxy = false,
            UseCookies = false,
        }, requireLocalLease: true)
    {
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        if (request.Options.TryGetValue(OwnedPrivateAttempt.RequestOption, out var attempt))
        {
            if (policy.BeforeHandoffForTests is { } before)
                await before(attempt).ConfigureAwait(false);
            if (!attempt.Matches(engine, request) || !policy.Allows(attempt.Policy, engine.Name)) throw Refuse();
            // This is the final router-controlled handoff before the enrolled handler can transmit.
            if (requireLocalLease)
            {
                if (!policy.Store.TryClaimIntent(attempt, attempt.HoldsLocalLease, cancellationToken)) throw Refuse();
            }
            else policy.Store.ClaimIntent(attempt, cancellationToken);
            if (policy.AfterHandoffClaimForTests is { } after)
            {
                await after(attempt).ConfigureAwait(false);
                if (!attempt.Matches(engine, request)) throw Refuse();
            }
        }
        else if (requireLocalLease || !policy.Store.Available || request.Method != HttpMethod.Get || request.Content is not null ||
            !request.Options.TryGetValue(ServiceProbe, out var trustedProbe) || !trustedProbe ||
            request.RequestUri != models && request.RequestUri != serving) throw Refuse();

        cancellationToken.ThrowIfCancellationRequested();
        return await base.SendAsync(request, cancellationToken).ConfigureAwait(false);
    }

    private static RouterRequestException Refuse() =>
        new("policy_route_denied", "the final private transport is outside its authorized scope");
}
