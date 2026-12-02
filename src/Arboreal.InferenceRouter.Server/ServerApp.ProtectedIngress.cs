using System.Buffers;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Microsoft.AspNetCore.Http.Features;

namespace Arboreal.InferenceRouter.Server;

internal sealed class ProtectedIngressWriter(ProtectedWriterIngress settings, X509Certificate2 identity, int maximumBody,
    Func<WriterRequestJournal>? recover = null, bool combinedCommercial = false)
{
    internal int PeerPort => settings.Forwarded.Port;
    internal int DirectPort => settings.Direct.Port;
    internal TimeSpan Deadline { get; } = TimeSpan.FromMilliseconds(settings.DeadlineMs);
    internal WriterRequestJournal? Journal { get; private set; }
    internal WriterRequestJournal? OpenJournal() => Journal = recover?.Invoke();
    internal bool CombinedCommercial { get; } = combinedCommercial && recover is not null && settings.Recovery is not null;

    internal bool AuthenticatesPeer(HttpContext context) => context.Connection.ClientCertificate is { } client &&
        client.GetCertHashString(HashAlgorithmName.SHA256) == settings.ForwarderLeafSha256;

    internal void Configure(WebApplicationBuilder builder) => builder.WebHost.ConfigureKestrel(server =>
    {
        var preRequest = ProtectedIngressStartup.PreRequestTimeout(settings.DeadlineMs);
        server.Limits.MaxRequestBodySize = maximumBody;
        server.Limits.MaxConcurrentConnections = 256;
        server.Limits.RequestHeadersTimeout = preRequest;
        server.Limits.KeepAliveTimeout = preRequest;
        ProtectedIngressStartup.Listen(server, settings.Direct, identity, preRequest);
        ProtectedIngressStartup.Listen(server, settings.Forwarded, identity, preRequest, settings.ForwarderLeafSha256);
    });

    internal TimeSpan? CheckForwarded(HttpRequest request, DateTimeOffset now) =>
        request.Headers.TryGetValue(ProtectedIngressProtocol.Forward, out var values) && values is [string stamp]
            ? ProtectedIngressProtocol.Remaining(stamp, settings.Recovery?.IngressIdentity ?? settings.WriterFence.Identity,
                settings.ForwarderIdentity, now,
                TimeSpan.FromMilliseconds(settings.ClockSkewMs)) : null;
}

public static partial class ServerApp
{
    private static readonly object ProtectedInferenceRequest = new();
    private const int IngressCopyBuffer = 16 * 1024;

    private static async Task AcceptProtectedIngressAsync(HttpContext ctx, RequestDelegate next,
        ProtectedIngressWriter ingress, TimeProvider clock, bool tuning = false)
    {
        var peer = ctx.Connection.LocalPort == ingress.PeerPort;
        var direct = ctx.Connection.LocalPort == ingress.DirectPort;
        if (!ctx.Request.IsHttps || !peer && !direct || peer && !ingress.AuthenticatesPeer(ctx) ||
            direct && ctx.Request.Headers.ContainsKey(ProtectedIngressProtocol.Forward))
        {
            await IngressRefused(ctx).ConfigureAwait(false);
            return;
        }
        if (direct && HttpMethods.IsGet(ctx.Request.Method) && ctx.Request.Path == "/healthz")
        {
            await next(ctx).ConfigureAwait(false);
            return;
        }
        var tuningControl = tuning && direct && ctx.Request.Path.Value == Lifecycle.WriterTuningRequest.Path &&
            HttpMethods.IsPost(ctx.Request.Method) && !ctx.Request.QueryString.HasValue;
        if (!tuningControl && !ProtectedIngressProtocol.Allows(ctx.Request))
        {
            await WriteErrorAsync(ctx, 404, "not_found", "this path is unavailable on the protected ingress").ConfigureAwait(false);
            return;
        }

        OwnedHttpAdmission? admission = null;
        if (tuningControl || ProtectedIngressProtocol.IsInference(ctx.Request))
        {
            admission = new OwnedHttpAdmission(peer);
            ctx.Items[ProtectedInferenceRequest] = admission;
            if (admission is { Forwarded: true } forwardedAdmission)
            {
                ctx.Response.OnStarting(() =>
                {
                    if (!forwardedAdmission.QueueInserted && ctx.Response.StatusCode is >= 400 and <= 599)
                        ctx.Response.Headers[ProtectedIngressProtocol.Refused] = ProtectedIngressProtocol.RefusalVersion;
                    return Task.CompletedTask;
                });
            }
        }

        var now = clock.GetUtcNow();
        var remaining = peer ? ingress.CheckForwarded(ctx.Request, now) : ingress.Deadline;
        if (remaining is null)
        {
            await IngressRefused(ctx).ConfigureAwait(false);
            return;
        }
        if (remaining <= TimeSpan.Zero)
        {
            await IngressDeadline(ctx).ConfigureAwait(false);
            return;
        }

        var allowed = Minimum(remaining.Value, ingress.Deadline);
        if (admission is not null) admission.Deadline = now + allowed;
        await RunWithinIngressDeadlineAsync(ctx, (context, _) => next(context), allowed, clock).ConfigureAwait(false);
    }

    private static async Task RunWithinIngressDeadlineAsync(HttpContext ctx, Func<HttpContext, CancellationTokenSource, Task> next,
        TimeSpan allowed, TimeProvider clock)
    {
        using var timer = new CancellationTokenSource(allowed, clock);
        var connection = ctx.RequestAborted;
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(connection, timer.Token);
        ctx.RequestAborted = lifetime.Token;
        try { await next(ctx, timer).ConfigureAwait(false); }
        catch (OperationCanceledException) when (timer.IsCancellationRequested && !connection.IsCancellationRequested)
        {
            ctx.RequestAborted = connection;
            if (ctx.Response.HasStarted) ctx.Abort();
            else await IngressDeadline(ctx).ConfigureAwait(false);
        }
        finally { ctx.RequestAborted = connection; }
    }

    private static TimeSpan Minimum(TimeSpan left, TimeSpan right) => left < right ? left : right;

    private static Task IngressDeadline(HttpContext ctx) => WriteErrorAsync(ctx, 408, "deadline_exceeded", "the protected request deadline expired");

    private static Task IngressRefused(HttpContext ctx) => WriteErrorAsync(ctx, 403, "verified_scope_required", "the protected ingress identity could not be verified");

    private static Task IngressBodyTooLarge(HttpContext ctx) =>
        WriteErrorAsync(ctx, 413, "request_body_too_large", "the protected request body exceeds its limit");

    private static void UseCountedIngressBody(HttpContext ctx)
    {
        // The application reads inference bodies under its own byte budget. Leaving the
        // equal transport cap active would preempt the structured refusal for chunked input.
        if (ctx.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } size)
            size.MaxRequestBodySize = null;
        ctx.Response.OnStarting(static state =>
        {
            var response = (HttpResponse)state;
            if (response.StatusCode == 413) response.Headers.Connection = "close";
            return Task.CompletedTask;
        }, ctx.Response);
    }

    internal static WebApplication BuildIngressForwarder(ProtectedIngressForwarderBootstrap settings, X509Certificate2 identity)
    {
        var builder = WebApplication.CreateSlimBuilder([]);
        builder.WebHost.ConfigureKestrel(server =>
        {
            var preRequest = ProtectedIngressStartup.PreRequestTimeout(settings.DeadlineMs);
            server.Limits.MaxRequestBodySize = settings.MaxRequestBodyBytes;
            server.Limits.MaxConcurrentConnections = settings.MaxRelays * 2;
            server.Limits.RequestHeadersTimeout = preRequest;
            server.Limits.KeepAliveTimeout = preRequest;
            ProtectedIngressStartup.Listen(server, settings.Ingress, identity, preRequest);
        });
        var app = builder.Build();
        var activeRelays = 0;
        var deadline = TimeSpan.FromMilliseconds(settings.DeadlineMs);
        app.Run(async ctx =>
        {
            if (!ctx.Request.IsHttps || ctx.Connection.LocalPort != settings.Ingress.Port)
            {
                await IngressRefused(ctx).ConfigureAwait(false);
                return;
            }
            if (HttpMethods.IsGet(ctx.Request.Method) && ctx.Request.Path == "/healthz")
            {
                await ctx.Response.WriteAsync("ok", ctx.RequestAborted).ConfigureAwait(false);
                return;
            }
            if (!ProtectedIngressProtocol.Allows(ctx.Request))
            {
                await WriteErrorAsync(ctx, 404, "not_found", "this path is unavailable on the protected ingress").ConfigureAwait(false);
                return;
            }
            if (ProtectedCallerVerifier.ReadProof(ctx.Request) is not { } proof)
            {
                await IngressRefused(ctx).ConfigureAwait(false);
                return;
            }
            if (ctx.Request.ContentLength > settings.MaxRequestBodyBytes)
            {
                await IngressBodyTooLarge(ctx).ConfigureAwait(false);
                return;
            }
            if (Interlocked.Increment(ref activeRelays) > settings.MaxRelays)
            {
                Interlocked.Decrement(ref activeRelays);
                await WriteErrorAsync(ctx, 503, "ingress_unavailable", "the protected ingress has no free relay").ConfigureAwait(false);
                return;
            }
            try { await ForwardIngressAsync(ctx, settings, identity, proof, deadline).ConfigureAwait(false); }
            finally { Interlocked.Decrement(ref activeRelays); }
        });
        return app;
    }

    private static async Task ForwardIngressAsync(HttpContext ctx, ProtectedIngressForwarderBootstrap settings,
        X509Certificate2 identity, string proof, TimeSpan deadline)
    {
        var end = TimeProvider.System.GetUtcNow() + deadline;
        using var timer = new CancellationTokenSource(deadline, TimeProvider.System);
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(ctx.RequestAborted, timer.Token);
        var request = ctx.Request;
        var inference = ProtectedIngressProtocol.IsInference(request);
        var connection = new IngressConnection(new(IPAddress.Parse(settings.Writer.IdnHost), settings.Writer.Port));
        using var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseProxy = false,
            UseCookies = false,
            ConnectTimeout = Minimum(TimeSpan.FromSeconds(5), deadline),
            AutomaticDecompression = DecompressionMethods.None,
            ConnectCallback = connection.ConnectOnceAsync,
            SslOptions = new()
            {
                ClientCertificates = [identity],
                RemoteCertificateValidationCallback = (_, peer, _, _) => peer is not null &&
                    peer.GetCertHashString(HashAlgorithmName.SHA256) == settings.WriterLeafSha256 && connection.MarkAuthenticated(),
            },
        };
        using var client = new HttpClient(handler, disposeHandler: false) { Timeout = Timeout.InfiniteTimeSpan };
        using var outbound = new HttpRequestMessage(new HttpMethod(request.Method),
            new Uri(settings.Writer, request.Path.ToUriComponent() + request.QueryString.ToUriComponent()))
        {
            Version = HttpVersion.Version11,
            VersionPolicy = HttpVersionPolicy.RequestVersionExact,
        };
        outbound.Headers.ConnectionClose = true;
        outbound.Headers.TryAddWithoutValidation("Authorization", proof);
        outbound.Headers.TryAddWithoutValidation(ProtectedIngressProtocol.Forward,
            ProtectedIngressProtocol.Stamp(settings.WriterIngressIdentity ?? settings.WriterIdentity, settings.ForwarderFence.Identity, end));
        foreach (var name in ProtectedIngressProtocol.RequestHeaders)
            if (request.Headers.TryGetValue(name, out var value)) outbound.Headers.TryAddWithoutValidation(name, value.AsEnumerable());
        if (inference || ProtectedIngressProtocol.IsSensitivityControl(request))
        {
            UseCountedIngressBody(ctx);
            outbound.Content = new IngressUpload(request.Body, request.ContentLength, settings.MaxRequestBodyBytes, lifetime.Token);
            if (request.ContentType is { } contentType) outbound.Content.Headers.TryAddWithoutValidation("Content-Type", contentType);
        }

        using var abort = lifetime.Token.UnsafeRegister(static value => ((HttpClient)value!).CancelPendingRequests(), client);
        try
        {
            using var response = await client.SendAsync(outbound, HttpCompletionOption.ResponseHeadersRead, lifetime.Token).ConfigureAwait(false);
            if (inference && !HasInferenceDisposition(response)) throw new IOException("The writer returned no matching admission disposition.");
            ctx.Response.StatusCode = (int)response.StatusCode;
            ctx.Response.ContentType = response.Content.Headers.ContentType?.ToString();
            foreach (var name in ProtectedIngressProtocol.ResponseHeaders)
                if (response.Headers.TryGetValues(name, out var value)) ctx.Response.Headers[name] = value.ToArray();
            if (HttpMethods.IsGet(request.Method) && response.Content.Headers.ContentType?.MediaType == "text/event-stream")
            {
                // A scoped feed can be idle at the requested cursor. Send its headers before waiting for a body.
                await ctx.Response.BodyWriter.FlushAsync(lifetime.Token).ConfigureAwait(false);
            }
            else
            {
                await ctx.Response.StartAsync(lifetime.Token).ConfigureAwait(false);
            }
            await using var upstream = await response.Content.ReadAsStreamAsync(lifetime.Token).ConfigureAwait(false);
            await upstream.CopyToAsync(ctx.Response.Body, IngressCopyBuffer, lifetime.Token).ConfigureAwait(false);
        }
        catch (Exception error) when (error is IOException or HttpRequestException or OperationCanceledException)
        {
            if (ctx.RequestAborted.IsCancellationRequested) return;
            if (ctx.Response.HasStarted) ctx.Abort();
            else if (outbound.Content is IngressUpload { Exceeded: true }) await IngressBodyTooLarge(ctx).ConfigureAwait(false);
            else if (inference && connection.MayHaveSubmitted)
                await WriteErrorAsync(ctx, 502, "ingress_acceptance_unknown", "the writer may have accepted this request").ConfigureAwait(false);
            else if (timer.IsCancellationRequested) await IngressDeadline(ctx).ConfigureAwait(false);
            else await WriteErrorAsync(ctx, 503, "ingress_unavailable", "the protected writer is unavailable").ConfigureAwait(false);
        }
    }

    private static bool HasInferenceDisposition(HttpResponseMessage response)
    {
        var hasAccepted = response.Headers.TryGetValues(ProtectedIngressProtocol.Accepted, out var accepted);
        var hasTicket = response.Headers.TryGetValues(ProtectedIngressProtocol.Ticket, out var ticket);
        if (response.Headers.TryGetValues(ProtectedIngressProtocol.Refused, out var refused))
            return !hasAccepted && (int)response.StatusCode is >= 400 and <= 599 &&
                refused.ToArray() is [ProtectedIngressProtocol.RefusalVersion] &&
                (!hasTicket || ticket!.ToArray() is [var indexed] && ProtectedIngressProtocol.IsTicket(indexed));
        return hasAccepted && accepted!.ToArray() is [var receipt] && ProtectedIngressProtocol.IsTicket(receipt) &&
            hasTicket && ticket!.ToArray() is [var returned] && returned == receipt;
    }

    private sealed class IngressUpload(Stream source, long? declaredLength, int limit, CancellationToken requestDeadline) : HttpContent
    {
        private int _started;
        private int _exceeded;
        internal bool Exceeded => Volatile.Read(ref _exceeded) != 0;

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
            SerializeToStreamAsync(stream, context, requestDeadline);

        protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context, CancellationToken ct)
        {
            if (Interlocked.Exchange(ref _started, 1) != 0) throw new IOException("The request body was already forwarded.");
            var buffer = ArrayPool<byte>.Shared.Rent(IngressCopyBuffer);
            var remaining = limit;
            try
            {
                while (true)
                {
                    var count = await source.ReadAsync(buffer.AsMemory(0, Math.Min(IngressCopyBuffer, remaining + 1)), ct).ConfigureAwait(false);
                    if (count == 0) return;
                    if (count > remaining)
                    {
                        Volatile.Write(ref _exceeded, 1);
                        throw new IOException("The protected request body exceeds its limit.");
                    }
                    await stream.WriteAsync(buffer.AsMemory(0, count), ct).ConfigureAwait(false);
                    remaining -= count;
                }
            }
            finally { ArrayPool<byte>.Shared.Return(buffer); }
        }

        protected override bool TryComputeLength(out long length)
        {
            length = declaredLength.GetValueOrDefault();
            return declaredLength.HasValue;
        }
    }

    private sealed class IngressConnection(IPEndPoint endpoint)
    {
        private int _opened;
        private int _authenticated;
        internal bool MayHaveSubmitted => Volatile.Read(ref _authenticated) != 0;

        internal bool MarkAuthenticated()
        {
            Volatile.Write(ref _authenticated, 1);
            return true;
        }

        [System.Diagnostics.CodeAnalysis.SuppressMessage("Reliability", "CA2000:Dispose objects before losing scope",
            Justification = "The returned NetworkStream owns the socket. Failed transfer disposes it here.")]
        [System.Diagnostics.CodeAnalysis.SuppressMessage("IDisposableAnalyzers.Correctness", "IDISP001:Dispose created",
            Justification = "The returned NetworkStream owns the socket. Failed transfer disposes it here.")]
        internal async ValueTask<Stream> ConnectOnceAsync(SocketsHttpConnectionContext _, CancellationToken ct)
        {
            if (Interlocked.Exchange(ref _opened, 1) != 0)
                throw new HttpRequestException("The protected request already used its connection attempt.");
            var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
            try
            {
                await socket.ConnectAsync(endpoint, ct).ConfigureAwait(false);
                return new NetworkStream(socket, ownsSocket: true);
            }
            catch
            {
                socket.Dispose();
                throw;
            }
        }
    }
}
