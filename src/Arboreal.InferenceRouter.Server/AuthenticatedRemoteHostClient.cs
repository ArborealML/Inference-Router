using System.Net;
using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json.Serialization.Metadata;
using Arboreal.InferenceRouter.Lifecycle;

namespace Arboreal.InferenceRouter.Server;

internal sealed partial class AuthenticatedRemoteHostClient : IRemoteHostClient, IDisposable
{
    private static readonly TimeSpan IoTimeout = TimeSpan.FromSeconds(10);
    private readonly HttpClient _http;
    private readonly HttpClient _dispatch;
    private readonly ManagerAuthorityBinding _authority;
    private readonly string? _adoptionSignerSha256;
    private readonly Uri _endpoint;
    private readonly string _pinnedLeaf;
    private readonly X509Certificate2 _routerCertificate;
    private readonly CommercialAuthorityClient? _commercial;
    private readonly OwnedPrivatePolicy? _managerPolicy;
    private readonly TimeProvider _clock;
    private WriterRequestJournal? _writerJournal;
    private readonly ConcurrentDictionary<Guid, byte> _departedOffers = new();
    private readonly CancellationTokenSource _shutdown = new();
    private readonly CancellationToken _shutdownToken;
    private long _sequence;

    internal AuthenticatedRemoteHostClient(Uri endpoint, string pinnedLeaf, ManagerAuthorityBinding authority,
        X509Certificate2 routerCertificate, string? adoptionSignerSha256 = null, CommercialAuthorityClient? commercial = null,
        OwnedPrivatePolicy? managerPolicy = null, TimeProvider? clock = null)
    {
        _authority = authority;
        _adoptionSignerSha256 = adoptionSignerSha256;
        _endpoint = endpoint;
        _pinnedLeaf = pinnedLeaf;
        _routerCertificate = routerCertificate;
        _commercial = commercial;
        _managerPolicy = managerPolicy;
        _clock = clock ?? TimeProvider.System;
        if (_commercial is not null && (_managerPolicy is null || _adoptionSignerSha256 is null))
            throw new InvalidOperationException("A delegated manager requires protected policy and proof enrollment.");
        _shutdownToken = _shutdown.Token;
        _http = CreateClient();
        // Keep delivery/reconciliation off the connection whose response is waiting
        // for that delivery report. This also preserves HTTP/1.1 control progress.
        _dispatch = CreateClient();

        HttpClient CreateClient()
        {
#pragma warning disable CA2000 // HttpClient owns the handler on successful construction. The catch handles a refused transfer.
            var handler = new SocketsHttpHandler
            {
                AllowAutoRedirect = false,
                UseProxy = false,
                UseCookies = false,
                ConnectTimeout = IoTimeout,
                MaxConnectionsPerServer = 32,
                SslOptions = new()
                {
                    ClientCertificates = [routerCertificate],
                    RemoteCertificateValidationCallback = (_, cert, _, _) => cert is not null &&
                        cert.GetCertHashString(HashAlgorithmName.SHA256) == pinnedLeaf,
                },
            };
#pragma warning restore CA2000
            HttpClient client;
            try { client = new HttpClient(handler, disposeHandler: true); }
            catch
            {
                handler.Dispose();
                throw;
            }
            try
            {
                client.BaseAddress = endpoint;
                client.Timeout = Timeout.InfiniteTimeSpan;
                return client;
            }
            catch
            {
                client.Dispose();
                throw;
            }
        }
    }

    internal void AttachWriterJournal(WriterRequestJournal journal) => _writerJournal = journal;

    public async ValueTask<ManagerRouteInventory?> ReadInventoryAsync(CancellationToken ct)
    {
        using var budget = StartBudget(IoTimeout, ct);
        try
        {
            if (_commercial is not null && !await EnsureGrantAsync(budget.Token).ConfigureAwait(false)) return null;
            var option = _writerJournal is null ? "" : ManagerTransportServer.ProtectedInventoryOption;
            using var request = new HttpRequestMessage(HttpMethod.Get, ManagerTransportServer.Prefix + "/inventory" + option);
            request.Headers.Add(ManagerTransportServer.HostDeadlineInventoryHeader, "1");
            using var reply = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, budget.Token).ConfigureAwait(false);
            if (!reply.IsSuccessStatusCode) return null;
            var result = await ReadFramedAsync(reply, RemoteManagerJson.Default.ManagerRouteInventory, budget.Token).ConfigureAwait(false);
            if (result.Authority != _authority || result.SequenceFloor < 0 || result.HighestSequence < result.SequenceFloor ||
                result.HighestSequence == long.MaxValue || result.ManagedOperationTimeoutMs is <= 0 || _writerJournal is not null &&
                (_adoptionSignerSha256 is null || result.AvailableAdoptionSignerSha256 != _adoptionSignerSha256) ||
                _commercial is not null && result.CurrentWriter != _commercial.Incarnation) return null;
            RaiseSequence(result.HighestSequence);
            return result;
        }
        catch (Exception error) when (Unavailable(error)) { return null; }
    }

    public async ValueTask<ManagerRouteInventory?> ActivateAsync(VerifiedDispatchTarget recipe, RouterTicket? ticket,
        InferenceRequest? request, CancellationToken ct)
    {
        using var lookup = StartOriginalBudget(ticket?.WriterDeadline, ct);
        if (await ReadInventoryAsync(lookup.Token).ConfigureAwait(false) is not { AcceptingOperations: true } initial ||
            lookup.IsCancellationRequested || ticket?.WriterDeadline <= _clock.GetUtcNow()) return null;
        if (initial.ResidentRecipe == recipe && initial.Route is not null) return initial;
        var bytes = request is null ? "{}"u8.ToArray() : ModelRewriter.Rewrite(request.Body, recipe.Model);
        var issuedTimestamp = _clock.GetTimestamp();
        var issuedAt = _clock.GetUtcNow();
        var offer = BuildOffer(recipe, null, ManagerOfferKind.Activate, ticket, credential: 1, bytes, initial.ManagedOperationTimeoutMs,
            issuedAt, out var frame);
        if (offer?.IsValid() != true) return null;
        using var budget = StartOperationBudget(offer, issuedAt, issuedTimestamp, ct);
        var ready = false;
        OwnedPolicyAttempt? intent = null;
        try
        {
            if (_writerJournal?.Available == false || budget.IsCancellationRequested || offer.Deadline <= _clock.GetUtcNow()) return null;
            ManagerOfferReply? reply;
            if (frame is not null && ticket is not null)
            {
                intent = NewIntent(ticket, offer, frame);
                await _managerPolicy!.Store.RecordIntentAsync(intent, budget.Token).ConfigureAwait(false);
                await using var transfer = await SendEffectAsync("/activate", offer, frame, ReadOnlyMemory<byte>.Empty, intent,
                    budget.Token).ConfigureAwait(false);
                reply = transfer.Response.IsSuccessStatusCode && ResponseMarker(transfer.Response) == "disposition"
                    ? await ReadDispatchDispositionAsync(transfer.Response, offer, budget.Token).ConfigureAwait(false) : null;
            }
            else reply = await OfferActivationAsync(offer, budget.Token).ConfigureAwait(false);
            while (!budget.IsCancellationRequested)
            {
                if (reply is { Outcome: ManagerReplyKind.Known, Disposition: { Effect: ManagerEffect.Ready, ReadyRoute: { } route } })
                {
                    if (_writerJournal is not null && !Adopt(offer, reply)) return null;
                    var current = await ReadInventoryAsync(budget.Token).ConfigureAwait(false);
                    ready = !budget.IsCancellationRequested && _clock.GetUtcNow() < offer.Deadline &&
                        current?.Route == route && current.ResidentRecipe == recipe;
                    return ready ? current : null;
                }
                if (reply is { Outcome: ManagerReplyKind.Refused or ManagerReplyKind.Conflict or ManagerReplyKind.Fenced } ||
                    reply?.Disposition?.IsSettled == true)
                {
                    _ = Adopt(offer, reply);
                    return null;
                }
                await Task.Delay(TimeSpan.FromMilliseconds(75), budget.Token).ConfigureAwait(false);
                reply = await SendOfferAsync("/reconcile", offer, budget.Token).ConfigureAwait(false);
            }
            return null;
        }
        catch (Exception error) when (error is RouterRequestException || Unavailable(error)) { return null; }
        finally
        {
            if (!ready)
            {
                var reported = await ReportAsync(offer, delivery: null).ConfigureAwait(false);
                if (_writerJournal is not null && !Adopt(offer, reported)) _departedOffers.TryAdd(offer.Operation, 0);
            }
            if (intent is not null) await FinishIntentAsync(intent, offer).ConfigureAwait(false);
        }
    }

    public VerifiedTransportOperation Dispatch(VerifiedDispatchTarget recipe, VerifiedDispatchEnvelope envelope,
        RouterTicket ticket, CancellationToken ct)
    {
        var operation = new VerifiedTransportOperation();
        _ = DispatchAsync(operation, recipe, envelope, ticket, ct);
        return operation;
    }

    private async Task DispatchAsync(VerifiedTransportOperation operation, VerifiedDispatchTarget recipe,
        VerifiedDispatchEnvelope envelope, RouterTicket ticket, CancellationToken ct)
    {
        var bytes = envelope.Body.AsMemory();
        ManagerOffer? offer = null;
        var retirement = VerifiedRetirement.NoUse;
        var delivery = ManagerDelivery.Departed;
        HttpResponseMessage? legacyResponse = null;
        VerifiedInstanceExchange? transfer = null;
        OwnedPolicyAttempt? intent = null;
        try
        {
            if (_writerJournal is not null && ticket.WriterDeadline is null)
                throw new IOException("The protected dispatch lacks its original deadline.");
            using var lookup = StartOriginalBudget(ticket.WriterDeadline, ct);
            if (await ReadInventoryAsync(lookup.Token).ConfigureAwait(false) is not { AcceptingOperations: true } current ||
                lookup.IsCancellationRequested)
                throw new HttpRequestException("The manager cannot accept managed work.");

            var advertisedTimeoutMs = current.ManagedOperationTimeoutMs;
            if (envelope.Invocation.Tuning is not null)
            {
                if (!ManagedOperationDeadline.MatchesTuningPolicy(ticket.TuningManagedTimeoutMs, advertisedTimeoutMs))
                    throw new HttpRequestException("The tuned host deadline policy changed.");
                advertisedTimeoutMs = ticket.TuningManagedTimeoutMs;
            }
            var issuedTimestamp = _clock.GetTimestamp();
            var issuedAt = _clock.GetUtcNow();
            offer = BuildOffer(recipe, envelope.Invocation.Route, ManagerOfferKind.Dispatch, ticket, envelope.Credential.Epoch, bytes,
                advertisedTimeoutMs, issuedAt, out var frame, envelope.Invocation.Tuning);
            if (offer?.IsValid() != true)
                throw new HttpRequestException("The selected manager request exceeds its admitted bounds.");
            retirement = VerifiedRetirement.Unconfirmed;
            using var budget = StartOperationBudget(offer, issuedAt, issuedTimestamp, ct);
            if (_writerJournal?.Available == false) throw new IOException("The protected writer lacks current dispatch authority.");
            HttpResponseMessage response;
            if (frame is not null)
            {
                intent = NewIntent(ticket, offer, frame);
                await _managerPolicy!.Store.RecordIntentAsync(intent, budget.Token).ConfigureAwait(false);
                transfer = await SendEffectAsync("/dispatch", offer, frame, bytes, intent, budget.Token).ConfigureAwait(false);
                response = transfer.Response;
            }
            else
            {
                using var request = await CreateRequestAsync("/dispatch", offer, RemoteManagerJson.Default.ManagerOffer,
                    bytes, budget.Token).ConfigureAwait(false);
                // Headers can use the original remaining inference budget after bounded upload and connect.
#pragma warning disable IDISP001 // The legacy response is disposed in the finally block after the single response borrow.
                legacyResponse = await _dispatch.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, budget.Token).ConfigureAwait(false);
                response = legacyResponse;
#pragma warning restore IDISP001
            }
            var marker = ResponseMarker(response);
            if (marker != "upstream")
            {
                if (marker == "disposition" && await ReadDispatchDispositionAsync(response, offer, budget.Token).ConfigureAwait(false) is { } reply)
                    retirement = ObserveRetirement(offer, reply, definitiveOfferRefusal: _writerJournal is null);
                throw new HttpRequestException("The manager did not transfer an upstream response.");
            }

            budget.Token.ThrowIfCancellationRequested();
            operation.PublishResponse(response);
            await operation.EndOfUse.WaitAsync(budget.Token).ConfigureAwait(false);
            if (ticket.RemoteBufferedDelivery is { } buffered)
                delivery = await buffered.Task.WaitAsync(budget.Token).ConfigureAwait(false) ? ManagerDelivery.Delivered : ManagerDelivery.Departed;
            else if (ticket.WriterStreamFlush is { } streamed)
                delivery = await streamed.Task.WaitAsync(budget.Token).ConfigureAwait(false) ? ManagerDelivery.Delivered : ManagerDelivery.Departed;
            else if (ticket.HttpDelivery is { } sink && sink.Outcome.IsCompletedSuccessfully)
                delivery = (await sink.Outcome.ConfigureAwait(false)) is { Code: null } or { SuppressTerminalFrame: true }
                    ? ManagerDelivery.Delivered : ManagerDelivery.Departed;
            else if (ticket.CompletionTask.IsCompletedSuccessfully) delivery = ManagerDelivery.Delivered;
        }
        catch (Exception error) when (error is RouterRequestException || Unavailable(error))
        {
            operation.PublishFailure(error);
        }
        finally
        {
            try
            {
                legacyResponse?.Dispose();
                if (transfer is not null) await transfer.DisposeAsync().ConfigureAwait(false);
                if (retirement == VerifiedRetirement.Unconfirmed && offer is not null)
                    retirement = await ConfirmRetirementAsync(offer, delivery).ConfigureAwait(false);
                if (offer is not null && intent is not null) await FinishIntentAsync(intent, offer).ConfigureAwait(false);
            }
            finally
            {
                if (retirement == VerifiedRetirement.Unconfirmed && offer is not null && _writerJournal is not null)
                    _departedOffers.TryAdd(offer.Operation, 0);
                operation.Complete(new(retirement));
            }
        }
    }

    private static async Task<ManagerOfferReply?> ReadDispatchDispositionAsync(HttpResponseMessage response, ManagerOffer offer,
        CancellationToken ct)
    {
        using var budget = StartBudget(IoTimeout, ct);
        var reply = await ReadFramedAsync(response, RemoteManagerJson.Default.ManagerOfferReply, budget.Token).ConfigureAwait(false);
        return MatchesReply(reply, offer) ? reply : null;
    }

    private async Task<VerifiedRetirement> ConfirmRetirementAsync(ManagerOffer offer, ManagerDelivery delivery)
    {
        // Reads following departure can learn terminal facts. They cannot extend the
        // operation deadline, reoffer, or reopen the sealed route.
        try
        {
            var signalled = false;
            while (!_shutdownToken.IsCancellationRequested)
            {
                var signal = signalled ? await SendOfferAsync("/reconcile", offer, _shutdownToken).ConfigureAwait(false)
                    : await ReportAsync(offer, delivery).ConfigureAwait(false);
                if (_writerJournal is not null && signal?.Outcome is ManagerReplyKind.Unknown or ManagerReplyKind.Refused)
                    signal = await ReportAsync(offer, delivery: null).ConfigureAwait(false);
                if (signal is not null && ObserveRetirement(offer, signal) is { } known && known != VerifiedRetirement.Unconfirmed)
                    return known;
                if (signal?.Outcome is ManagerReplyKind.Fenced or ManagerReplyKind.Conflict or ManagerReplyKind.Refused)
                    return VerifiedRetirement.Unconfirmed;
                signalled |= signal is { Outcome: ManagerReplyKind.Known, Disposition.Delivery: not ManagerDelivery.Pending };
                await Task.Delay(TimeSpan.FromMilliseconds(250), _shutdownToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) { }
        return VerifiedRetirement.Unconfirmed;
    }

    private Task<ManagerOfferReply?> ReportAsync(ManagerOffer offer, ManagerDelivery? delivery) =>
        SignalAsync(new(offer, delivery), _shutdownToken);

    internal Task<ManagerOfferReply?> SignalAsync(ManagerSignal signal, CancellationToken ct) =>
        SendMetadataAsync("/signal", _commercial is null ? signal : signal with { CurrentWriter = _commercial.Incarnation },
            RemoteManagerJson.Default.ManagerSignal, signal.Offer, ct);

    private Task<ManagerOfferReply?> SendOfferAsync(string path, ManagerOffer offer, CancellationToken ct) =>
        SendMetadataAsync(path, offer, RemoteManagerJson.Default.ManagerOffer, offer, ct);

    internal Task<ManagerOfferReply?> ReconcileAsync(ManagerOffer offer, CancellationToken ct) =>
        SendOfferAsync("/reconcile", offer, ct);

    internal Task<ManagerOfferReply?> OfferActivationAsync(ManagerOffer offer, CancellationToken ct) =>
        SendOfferAsync("/activate", offer, ct);

    internal ManagerWriterIncarnation? TuningWriter => _commercial?.ManagerGrant(_authority)?.Grant.Incarnation;
    internal bool RequiresTuningWriter => _commercial is not null;

    internal async Task<ManagerTuningReply?> TuneAsync(ManagerTuningRequest command, ReadOnlyMemory<byte> body, CancellationToken ct)
    {
        if (command.Acquire.Authority != _authority || command.BodyLength != body.Length || command.CurrentWriter is not null ||
            !command.IsValid()) return null;
        using var budget = StartBudget(IoTimeout, ct);
        try
        {
            if (_commercial is not null)
            {
                if (!await EnsureGrantAsync(budget.Token).ConfigureAwait(false) || TuningWriter is not { } writer ||
                    command.Action is not (ManagerTuningAction.Release or ManagerTuningAction.Read) && writer != command.Acquire.OriginWriter)
                    return null;
                command = command with { CurrentWriter = writer };
            }
            using var request = await CreateRequestAsync("/tuning", command, TuningTransportJson.Default.ManagerTuningRequest,
                body, budget.Token).ConfigureAwait(false);
            using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, budget.Token).ConfigureAwait(false);
            return response.IsSuccessStatusCode
                ? await ReadFramedAsync(response, TuningTransportJson.Default.ManagerTuningReply, budget.Token).ConfigureAwait(false) : null;
        }
        catch (Exception error) when (Unavailable(error)) { return null; }
    }

    private async Task<ManagerOfferReply?> SendMetadataAsync<T>(string path, T message, JsonTypeInfo<T> type,
        ManagerOffer offer, CancellationToken ct)
    {
        using var budget = StartBudget(IoTimeout, ct);
        try
        {
            using var request = await CreateRequestAsync(path, message, type, ReadOnlyMemory<byte>.Empty, budget.Token).ConfigureAwait(false);
            using var reply = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, budget.Token).ConfigureAwait(false);
            if (!reply.IsSuccessStatusCode || ResponseMarker(reply) != "disposition") return null;
            var result = await ReadFramedAsync(reply, RemoteManagerJson.Default.ManagerOfferReply, budget.Token).ConfigureAwait(false);
            return MatchesReply(result, offer) ? result : null;
        }
        catch (Exception error) when (Unavailable(error)) { return null; }
    }

    private static bool MatchesReply(ManagerOfferReply reply, ManagerOffer offer) => Enum.IsDefined(reply.Outcome) &&
        (reply.Disposition is { } state ? state.Offer == offer : reply.Outcome is not (ManagerReplyKind.Accepted or ManagerReplyKind.Known));

    private VerifiedRetirement ObserveRetirement(ManagerOffer offer, ManagerOfferReply reply, bool definitiveOfferRefusal = false) => reply switch
    {
        { Outcome: ManagerReplyKind.Known, Disposition: { } proof } when WriterManagerUse.IsRetirementProof(offer, proof) &&
            (_writerJournal is null || Adopt(offer, reply)) =>
            proof.Retirement == ManagerRetirement.Retired ? VerifiedRetirement.Confirmed : VerifiedRetirement.NoUse,
        { Outcome: ManagerReplyKind.Refused, Disposition: null } when definitiveOfferRefusal => VerifiedRetirement.NoUse,
        _ => VerifiedRetirement.Unconfirmed,
    };

    private ManagerOffer? BuildOffer(VerifiedDispatchTarget recipe, VerifiedInstanceRoute? route, ManagerOfferKind kind,
        RouterTicket? ticket, long credential, ReadOnlyMemory<byte> bytes, int? advertisedTimeoutMs, DateTimeOffset issuedAt, out byte[]? frame,
        TuningSampleBinding? tuning = null)
    {
        frame = null;
        var digest = Convert.ToHexString(SHA256.HashData(bytes.Span));
        var original = ticket?.WriterDeadline;
        if (_writerJournal is not null && original is null) return null;
        if (tuning is not null)
        {
            if (TuningBrokerProtocol.IssuedAt(tuning.Lease) is not { } start) return null;
            var expires = start + TuningBrokerProtocol.LeaseLifetime;
            if (original is null || expires < original) original = expires;
        }
        if (ManagedOperationDeadline.Resolve(issuedAt, advertisedTimeoutMs ?? ManagedOperationDeadline.LegacyMilliseconds, original) is not { } deadline)
            return null;
        var authorization = _commercial is null || ticket is null ? null : Authorization(ticket, recipe);
        if (_commercial is not null && (authorization is null || _writerJournal is null)) return null;
        if (_writerJournal is null) return Materialize(Interlocked.Increment(ref _sequence));
        if (ticket is null) return null;
        byte[]? frozen = null;
        var offered = _writerJournal.PrepareManagerUse(ticket.Id, _authority, Interlocked.Read(ref _sequence), kind, Materialize,
            authorization is null ? null : Freeze);
        frame = frozen;
        if (offered is not null) RaiseSequence(offered.Sequence);
        return offered;

        ManagerOffer Materialize(long sequence) => new(_authority, RemoteManagerProtocol.OperationFor(_authority, sequence),
            sequence, ticket?.Id ?? "operator", kind, recipe, route, credential, bytes.Length, digest, deadline,
            RetainProofUntilAdopted: _writerJournal is not null, Authorization: authorization, Tuning: tuning,
            HostDeadline: advertisedTimeoutMs is { } duration ? new(issuedAt, duration) : null);

        string Freeze(ManagerOffer offer)
        {
            frozen = BoundedJsonFrame.Encode(offer, RemoteManagerJson.Default.ManagerOffer, RemoteManagerProtocol.MaximumMetadata);
            return Convert.ToHexString(SHA256.HashData(frozen));
        }
    }

    private bool Adopt(ManagerOffer offer, ManagerOfferReply? reply) =>
        reply is { Outcome: ManagerReplyKind.Known, Disposition: { } proof } && MatchesProtectedSigner(proof) &&
        _writerJournal?.Adopt(offer, proof) == true;

    private bool MatchesProtectedSigner(ManagerDisposition proof) => _adoptionSignerSha256 is { } signer && proof.Seal?.SignerSha256 == signer;

    internal async Task ReconcileWriterAsync(Action wake)
    {
        if (_writerJournal is not { } journal) return;
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(250));
        try
        {
            do
            {
                if (!journal.Available) return;
                foreach (var ticket in journal.Read().Tickets)
                {
                    await ConfirmUseAsync(ticket, ticket.Activation).ConfigureAwait(false);
                    await ConfirmUseAsync(ticket, ticket.Dispatch).ConfigureAwait(false);
                }
            } while (await timer.WaitForNextTickAsync(_shutdownToken).ConfigureAwait(false));
        }
        catch (OperationCanceledException) when (_shutdownToken.IsCancellationRequested) { }

        async Task ConfirmUseAsync(WriterTicketRecord ticket, WriterManagerUse? use)
        {
            if (use is null || use.Offer.Authority != _authority || use.Acknowledged || _shutdownToken.IsCancellationRequested) return;
            var offer = use.Offer;
            if (use.Proof is not { } proof)
            {
                if (!journal.Recovered(ticket.Id) && !_departedOffers.ContainsKey(offer.Operation)) return;
                var reply = await ReconcileAsync(offer, _shutdownToken).ConfigureAwait(false);
                if (reply is { Outcome: ManagerReplyKind.Unknown } or
                    { Outcome: ManagerReplyKind.Known, Disposition.IsSettled: false })
                    reply = await ReportAsync(offer, delivery: null).ConfigureAwait(false);
                if (!Adopt(offer, reply)) return;
                _ = _departedOffers.TryRemove(offer.Operation, out _);
                wake();
                proof = reply!.Disposition!;
            }

            if (use.FrameSha256 is { } frameSha &&
                !await _managerPolicy!.Store.FinishManagerIntentAsync(offer, frameSha, _shutdownToken).ConfigureAwait(false)) return;

            var acknowledged = proof.ProofAdopted ? new ManagerOfferReply(ManagerReplyKind.Known, proof) :
                await SignalAsync(new(offer, Delivery: null, proof), _shutdownToken).ConfigureAwait(false);
            if (acknowledged is { Outcome: ManagerReplyKind.Known, Disposition: { ProofAdopted: true } recorded } &&
                MatchesProtectedSigner(recorded) && journal.Adopt(offer, recorded, acknowledged: true)) wake();
            else if (acknowledged is { Outcome: ManagerReplyKind.AdoptionCompacted, Disposition: { } compacted } &&
                MatchesProtectedSigner(compacted) && journal.ConfirmCompactedAdoption(offer, compacted)) wake();
            else if (proof.Seal is null && acknowledged is { Outcome: ManagerReplyKind.Known, Disposition.Seal: not null })
                _ = Adopt(offer, acknowledged);
        }
    }

    private void RaiseSequence(long observed)
    {
        long previous;
        do
        {
            previous = Interlocked.Read(ref _sequence);
            if (previous >= observed) return;
        } while (Interlocked.CompareExchange(ref _sequence, observed, previous) != previous);
    }

    private static async Task<HttpRequestMessage> CreateRequestAsync<T>(string path, T message, JsonTypeInfo<T> type,
        ReadOnlyMemory<byte> body, CancellationToken ct)
    {
        using var metadata = new MemoryStream();
        await BoundedJsonFrame.WriteAsync(metadata, message, type, RemoteManagerProtocol.MaximumMetadata, ct).ConfigureAwait(false);
        return new(HttpMethod.Post, ManagerTransportServer.Prefix + path) { Content = new FramedManagerContent(metadata.ToArray(), body) };
    }

    private static async Task<T> ReadFramedAsync<T>(HttpResponseMessage response, JsonTypeInfo<T> type, CancellationToken ct)
        where T : class
    {
        using var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        var message = await BoundedJsonFrame.ReadAsync(stream, type, RemoteManagerProtocol.MaximumMetadata, ct).ConfigureAwait(false);
        if (await stream.ReadAsync(new byte[1], ct).ConfigureAwait(false) != 0) throw new IOException();
        return message;
    }

    private static string? ResponseMarker(HttpResponseMessage response) =>
        response.Headers.TryGetValues(ManagerTransportServer.ResponseMarker, out var values) && values.Count() == 1 ? values.First() : null;

    private static bool Unavailable(Exception error) => OperationHeadTransport.IsUnavailable(error) ||
        error is HttpRequestException or ObjectDisposedException;

    private static CancellationTokenSource StartBudget(TimeSpan ceiling, CancellationToken ct)
    {
        var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        if (ceiling <= TimeSpan.Zero) budget.Cancel();
        else budget.CancelAfter(ceiling);
        return budget;
    }

    private CancellationTokenSource StartOperationBudget(ManagerOffer offer, DateTimeOffset issuedAt, long timestamp, CancellationToken ct)
    {
        var wallRemaining = offer.Deadline - _clock.GetUtcNow();
        var elapsedRemaining = (offer.Deadline - issuedAt) - _clock.GetElapsedTime(timestamp);
        return StartBudget(wallRemaining < elapsedRemaining ? wallRemaining : elapsedRemaining, ct);
    }

    private CancellationTokenSource StartOriginalBudget(DateTimeOffset? deadline, CancellationToken ct)
    {
        var remaining = deadline is { } cutoff ? cutoff - _clock.GetUtcNow() : IoTimeout;
        return StartBudget(remaining < IoTimeout ? remaining : IoTimeout, ct);
    }

    public ValueTask<VerifiedInstanceGrant?> CheckoutAsync(VerifiedInstanceInvocation invocation, CancellationToken ct) =>
        ValueTask.FromResult<VerifiedInstanceGrant?>(null);

    public ValueTask<VerifiedCheckout> CheckoutVerifiedAsync(VerifiedInstanceInvocation invocation, CancellationToken ct) =>
        ValueTask.FromResult(new VerifiedCheckout(VerifiedCheckoutDisposition.NoTransfer));

    public ValueTask<bool> CheckBeforeFirstWriteAsync(VerifiedInstanceGrant grant, CancellationToken ct) => ValueTask.FromResult(false);
    public IAsyncDisposable? TryAuthorizeFirstWrite(VerifiedInstanceGrant grant) => null;
    internal void Stop() => _shutdown.Cancel();

    public void Dispose()
    {
        Stop();
        _dispatch.Dispose();
        _http.Dispose();
        _grantWriter.Dispose();
        _shutdown.Dispose();
    }
}
