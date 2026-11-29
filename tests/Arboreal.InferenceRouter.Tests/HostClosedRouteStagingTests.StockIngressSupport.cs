using System.Collections.Concurrent;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Arboreal.InferenceRouter.Lifecycle;
using Arboreal.InferenceRouter.Server;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;

namespace Arboreal.InferenceRouter.Tests;

public sealed partial class HostClosedRouteStagingTests
{
    private string IngressDirectory(string name)
    {
        var path = Directory.CreateDirectory(StockPath(name)).FullName;
        StockSetMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        return path;
    }

    private static async Task WriteIngressAssetAsync(string directory, string name, byte[] value, CancellationToken ct)
    {
        var file = Path.Combine(directory, name);
        await File.WriteAllBytesAsync(file, value, ct);
        StockSetMode(file, UnixFileMode.UserRead | UnixFileMode.UserWrite);
    }

    private static async Task WriterAssetsAsync(string root, ProtectedIngressWriterBootstrap settings, string router,
        StockPeerKey writer, StockPeerKey? managerIdentity, CancellationToken ct)
    {
        await WriteIngressAssetAsync(root, "bootstrap.json", JsonSerializer.SerializeToUtf8Bytes(settings,
            ProtectedIngressJson.Default.ProtectedIngressWriterBootstrap), ct);
        await WriteIngressAssetAsync(root, "router.toml", Encoding.UTF8.GetBytes(router), ct);
        await IngressIdentityAssetsAsync(root, "writer", writer, ct);
        if (managerIdentity is not null) await IngressIdentityAssetsAsync(root, "router", managerIdentity, ct);
    }

    private static async Task ForwarderAssetsAsync(string root, ProtectedIngressForwarderBootstrap settings,
        StockPeerKey key, CancellationToken ct)
    {
        await WriteIngressAssetAsync(root, "bootstrap.json", JsonSerializer.SerializeToUtf8Bytes(settings,
            ProtectedIngressJson.Default.ProtectedIngressForwarderBootstrap), ct);
        await IngressIdentityAssetsAsync(root, "forwarder", key, ct);
    }

    private static async Task IngressIdentityAssetsAsync(string root, string role, StockPeerKey key, CancellationToken ct)
    {
        await WriteIngressAssetAsync(root, role + "-certificate.pem", Encoding.UTF8.GetBytes(key.Certificate.ExportCertificatePem()), ct);
        await WriteIngressAssetAsync(root, role + "-key.pem", Encoding.UTF8.GetBytes(key.PrivateKey), ct);
    }

    private static int[] IngressPorts(int count)
    {
        var listeners = new List<TcpListener>();
        try
        {
            for (var n = 0; n < count; n++)
            {
                var listener = new TcpListener(IPAddress.Loopback, 0);
                listeners.Add(listener);
                listener.Start();
            }
            return [.. listeners.Select(listener => ((IPEndPoint)listener.LocalEndpoint).Port)];
        }
        finally
        {
            foreach (var listener in listeners) listener.Stop();
        }
    }

    [System.Diagnostics.CodeAnalysis.SuppressMessage("Reliability", "CA2000:Dispose objects before losing scope",
        Justification = "The returned HttpClient owns the handler.")]
    private static HttpClient IngressClient(string pin, int port)
    {
        var client = new HttpClient(new SocketsHttpHandler
        {
            UseProxy = false,
            AllowAutoRedirect = false,
            SslOptions = new SslClientAuthenticationOptions
            {
                RemoteCertificateValidationCallback = (_, certificate, _, _) => certificate is not null &&
                    certificate.GetCertHashString(HashAlgorithmName.SHA256) == pin,
            },
        }) { BaseAddress = new UriBuilder("https", "127.0.0.1", port).Uri, Timeout = Timeout.InfiniteTimeSpan };
        // The saturation witness owns every open downstream connection of the forwarder.
        client.DefaultRequestHeaders.ConnectionClose = true;
        return client;
    }

    private sealed record IngressRoles(HostClosedRouteStagingTests Fixture, StockChild Writer, StockChild Forwarder,
        ProtectedIngressWriterBootstrap WriterSettings, ProtectedIngressForwarderBootstrap ForwarderSettings,
        string Router, StockPeerKey WriterKey, StockPeerKey ForwarderKey, StockPeerKey? ManagerRouterKey)
    {
        public async Task RequirePeerReceiptAndTruncationAsync(string executable, IngressCaller caller, CancellationToken ct)
        {
            using var responder = new StockPeerKey("ingress-acceptance-control");
            var ports = IngressPorts(2);
            var listener = new ProtectedIngressListener("127.0.0.1", ports[0]);
            var builder = WebApplication.CreateSlimBuilder([]);
            builder.WebHost.ConfigureKestrel(server => ProtectedIngressStartup.Listen(server, listener, responder.Certificate,
                TimeSpan.FromSeconds(5), ForwarderKey.Pin));
            await using var peer = builder.Build();
            var posts = 0;
            var truncate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            const string ticket = "t00000001-0001";
            peer.Run(async context =>
            {
                if (HttpMethods.IsGet(context.Request.Method))
                {
                    await context.Response.WriteAsync("{\"data\":[]}", context.RequestAborted);
                    return;
                }
                using var document = await JsonDocument.ParseAsync(context.Request.Body, cancellationToken: context.RequestAborted);
                var mode = document.RootElement.GetProperty("messages")[0].GetProperty("content").GetString();
                Interlocked.Increment(ref posts);
                context.Response.Headers[ProtectedIngressProtocol.Ticket] = ticket;
                switch (mode)
                {
                    case "missing": break;
                    case "missing-sse": context.Response.ContentType = "text/event-stream"; break;
                    case "duplicate-accepted": context.Response.Headers.Append(ProtectedIngressProtocol.Accepted, new Microsoft.Extensions.Primitives.StringValues([ticket, ticket])); break;
                    case "duplicate-ticket":
                        context.Response.Headers.Append(ProtectedIngressProtocol.Ticket, ticket);
                        context.Response.Headers[ProtectedIngressProtocol.Accepted] = ticket;
                        break;
                    case "mismatched": context.Response.Headers[ProtectedIngressProtocol.Accepted] = "t00000002-0002"; break;
                    case "invalid":
                        context.Response.Headers[ProtectedIngressProtocol.Ticket] = "invalid";
                        context.Response.Headers[ProtectedIngressProtocol.Accepted] = "invalid";
                        break;
                    case "unreceipted-error":
                        context.Response.StatusCode = 503;
                        break;
                    case "stripped-error":
                        context.Response.Headers.Remove(ProtectedIngressProtocol.Ticket);
                        context.Response.StatusCode = 503;
                        break;
                    case "contradictory-error":
                        context.Response.Headers[ProtectedIngressProtocol.Accepted] = ticket;
                        context.Response.Headers[ProtectedIngressProtocol.Refused] = ProtectedIngressProtocol.RefusalVersion;
                        context.Response.StatusCode = 503;
                        break;
                    case "refused":
                        context.Response.Headers[ProtectedIngressProtocol.Refused] = ProtectedIngressProtocol.RefusalVersion;
                        context.Response.StatusCode = 429;
                        break;
                    case "admitted-error":
                        context.Response.Headers[ProtectedIngressProtocol.Accepted] = ticket;
                        context.Response.StatusCode = 503;
                        break;
                    case "truncated":
                        context.Response.Headers[ProtectedIngressProtocol.Accepted] = ticket;
                        context.Response.ContentType = "text/event-stream";
                        await context.Response.WriteAsync("data: initial\n\n", context.RequestAborted);
                        await context.Response.Body.FlushAsync(context.RequestAborted);
                        await truncate.Task.WaitAsync(context.RequestAborted);
                        context.Abort();
                        return;
                }
                await context.Response.WriteAsync("{}", context.RequestAborted);
            });
            await peer.StartAsync(ct);

            var root = Fixture.IngressDirectory("receipt-forwarder");
            var fence = HostReservation.ProvisionEnrolled(Fixture.StockPath("receipt-forwarder.reservation"), new("fixture-receipt-forwarder", 1));
            await ForwarderAssetsAsync(root, ForwarderSettings with { ForwarderFence = fence,
                Ingress = ForwarderSettings.Ingress with { Port = ports[1] }, Writer = new UriBuilder("https", "127.0.0.1", ports[0]).Uri,
                WriterLeafSha256 = responder.Pin }, ForwarderKey, ct);
            await using var forwarder = StockChild.Start(executable, "serve", "--ingress-forwarder", root);
            using var client = IngressClient(ForwarderKey.Pin, ports[1]);
            await WaitForRouterAsync(client, forwarder, ct);

            var missingOrInvalid = new[] { "missing", "missing-sse", "duplicate-accepted", "duplicate-ticket", "mismatched", "invalid",
                "unreceipted-error", "stripped-error", "contradictory-error" };
            foreach (var mode in missingOrInvalid)
            {
                using var response = await IngressPostAsync(client, "fixed-a", mode, caller, ct);
                Assert.Equal(HttpStatusCode.BadGateway, response.StatusCode);
                Assert.False(response.Headers.Contains(ProtectedIngressProtocol.Ticket));
                Assert.False(response.Headers.Contains(ProtectedIngressProtocol.Accepted));
                Assert.False(response.Headers.Contains(ProtectedIngressProtocol.Refused));
                using var error = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(ct));
                Assert.Equal("ingress_acceptance_unknown", error.RootElement.GetProperty("error").GetProperty("code").GetString());
            }
            using var refusal = await IngressPostAsync(client, "fixed-a", "refused", caller, ct);
            Assert.Equal(HttpStatusCode.TooManyRequests, refusal.StatusCode);
            Assert.Equal(ticket, Assert.Single(refusal.Headers.GetValues(ProtectedIngressProtocol.Ticket)));
            Assert.False(refusal.Headers.Contains(ProtectedIngressProtocol.Refused));
            using var admittedError = await IngressPostAsync(client, "fixed-a", "admitted-error", caller, ct);
            Assert.Equal(HttpStatusCode.ServiceUnavailable, admittedError.StatusCode);
            Assert.Equal(ticket, Assert.Single(admittedError.Headers.GetValues(ProtectedIngressProtocol.Ticket)));
            Assert.False(admittedError.Headers.Contains(ProtectedIngressProtocol.Accepted));
            using var list = await IngressSendAsync(client, HttpMethod.Get, "/v1/models", caller, ct);
            Assert.Equal(HttpStatusCode.OK, list.StatusCode);
            Assert.False(list.Headers.Contains(ProtectedIngressProtocol.Ticket));

            using var received = await IngressPostAsync(client, "fixed-a", "truncated", caller, ct);
            Assert.Equal(HttpStatusCode.OK, received.StatusCode);
            Assert.Equal(ticket, Assert.Single(received.Headers.GetValues(ProtectedIngressProtocol.Ticket)));
            Assert.False(received.Headers.Contains(ProtectedIngressProtocol.Accepted));
            Assert.Equal("text/event-stream", received.Content.Headers.ContentType?.MediaType);
            using var reader = new StreamReader(await received.Content.ReadAsStreamAsync(ct));
            Assert.Equal("data: initial", await reader.ReadLineAsync(ct));
            Assert.Empty(await reader.ReadLineAsync(ct) ?? throw new EndOfStreamException());
            truncate.TrySetResult();
            await Assert.ThrowsAnyAsync<IOException>(async () => await reader.ReadLineAsync(ct));
            Assert.Equal(missingOrInvalid.Length + 3, Volatile.Read(ref posts));
        }

        public async Task RequireDuplicateAndStaleRefusalsAsync(string executable, IngressCaller caller, CancellationToken ct)
        {
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
            stop.CancelAfter(TimeSpan.FromSeconds(12));
            var ports = IngressPorts(4);
            var writerCopy = Fixture.IngressDirectory("copied-writer");
            var copiedWriter = WriterSettings with { Direct = WriterSettings.Direct with { Port = ports[0] },
                Forwarded = WriterSettings.Forwarded with { Port = ports[1] } };
            await WriterAssetsAsync(writerCopy, copiedWriter, Router, WriterKey, ManagerRouterKey, stop.Token);
            await using var writer = StockChild.Start(executable, "serve", "--ingress-writer", writerCopy);
            Assert.Equal(1, await writer.WaitForExitAsync(stop.Token));

            var forwarderCopy = Fixture.IngressDirectory("copied-forwarder");
            await ForwarderAssetsAsync(forwarderCopy, ForwarderSettings with { Ingress = ForwarderSettings.Ingress with { Port = ports[2] } },
                ForwarderKey, stop.Token);
            await using var forwarder = StockChild.Start(executable, "serve", "--ingress-forwarder", forwarderCopy);
            Assert.Equal(1, await forwarder.WaitForExitAsync(stop.Token));

            var staleRoot = Fixture.IngressDirectory("stale-forwarder");
            var staleFence = HostReservation.ProvisionEnrolled(Fixture.StockPath("stale-forwarder.reservation"), new("fixture-stale-forwarder", 1));
            await ForwarderAssetsAsync(staleRoot, ForwarderSettings with { ForwarderFence = staleFence,
                Ingress = ForwarderSettings.Ingress with { Port = ports[3] } }, ForwarderKey, stop.Token);
            await using var stale = StockChild.Start(executable, "serve", "--ingress-forwarder", staleRoot);
            using var client = IngressClient(ForwarderKey.Pin, ports[3]);
            await WaitForRouterAsync(client, stale, stop.Token);
            using var reply = await IngressPostAsync(client, "fixed-b", "stale", caller, stop.Token);
            Assert.Equal(HttpStatusCode.Forbidden, reply.StatusCode);
        }
    }

    private sealed class IngressFixtureBackend : IAsyncDisposable
    {
        private readonly WebApplication _app;
        private int _posts;
        private int _probes;
        internal int Posts => Volatile.Read(ref _posts);
        internal int Probes => Volatile.Read(ref _probes);
        internal Uri Endpoint => new(_app.Urls.Single() + "/v1");
        internal TaskCompletionSource Held { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Lost { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource LostCancelled { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource SlowResponse { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource SlowResponseBlocked { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource SlowResponseCancelled { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal IngressFixtureBackend(string model, Func<HttpContext, JsonElement, Task>? respond = null)
        {
            var builder = WebApplication.CreateSlimBuilder(["--urls=http://127.0.0.1:0"]);
            _app = builder.Build();
            _app.MapGet("/v1/models", ctx => ProbeAsync(ctx, $$"""{"data":[{"id":"{{model}}"}]}"""));
            _app.MapGet("/props", ctx => ProbeAsync(ctx, """{"n_ctx":8192,"total_slots":1}"""));
            _app.MapPost("/v1/chat/completions", async ctx =>
            {
                Assert.False(ctx.Request.Headers.ContainsKey("Authorization"));
                Assert.False(ctx.Request.Headers.ContainsKey(ProtectedIngressProtocol.Forward));
                using var request = await JsonDocument.ParseAsync(ctx.Request.Body, cancellationToken: ctx.RequestAborted);
                var input = request.RootElement.GetProperty("messages")[0].GetProperty("content").GetString();
                Interlocked.Increment(ref _posts);
                if (respond is not null)
                {
                    await respond(ctx, request.RootElement);
                    return;
                }
                if (input == "hold")
                {
                    Held.TrySetResult();
                    await Release.Task.WaitAsync(ctx.RequestAborted);
                }
                if (input == "lose")
                {
                    Lost.TrySetResult();
                    try { await Task.Delay(Timeout.InfiniteTimeSpan, ctx.RequestAborted); }
                    catch (OperationCanceledException) when (ctx.RequestAborted.IsCancellationRequested) { LostCancelled.TrySetResult(); }
                    return;
                }
                if (input == "backend-error")
                {
                    ctx.Response.StatusCode = 503;
                    return;
                }
                if (input == "slow-reader")
                {
                    ctx.Response.ContentType = "text/event-stream";
                    using var cancellation = ctx.RequestAborted.Register(() => SlowResponseCancelled.TrySetResult());
                    try
                    {
                        var text = new string('s', 8 * 1024);
                        var frame = $$$"""data: {"id":"slow-response","model":"{{{model}}}","choices":[{"delta":{"content":"{{{text}}}"}}]}""" + "\n\n";
                        await ctx.Response.WriteAsync(frame, ctx.RequestAborted);
                        SlowResponse.TrySetResult();
                        for (var n = 0; n < 4096; n++)
                        {
                            var write = ctx.Response.WriteAsync(frame, ctx.RequestAborted);
                            if (!write.IsCompleted) SlowResponseBlocked.TrySetResult();
                            await write;
                        }
                        await Task.Delay(Timeout.InfiniteTimeSpan, ctx.RequestAborted);
                    }
                    catch (Exception error) when (error is IOException or OperationCanceledException)
                    {
                        if (!ctx.RequestAborted.IsCancellationRequested) throw;
                        SlowResponseCancelled.TrySetResult();
                    }
                    return;
                }
                if (request.RootElement.TryGetProperty("stream", out var stream) && stream.ValueKind == JsonValueKind.True)
                {
                    ctx.Response.ContentType = "text/event-stream";
                    await ctx.Response.WriteAsync($$$"""data: {"id":"fixture-successor","model":"{{{model}}}","choices":[{"delta":{"content":"successor-only"}}]}""" +
                        "\n\ndata: [DONE]\n\n", ctx.RequestAborted);
                    return;
                }
                ctx.Response.ContentType = "application/json";
                await ctx.Response.WriteAsync($$$"""{"id":"fixture-incumbent","model":"{{{model}}}","choices":[{"message":{"content":"incumbent-only"}}]}""",
                    ctx.RequestAborted);
            });

            Task ProbeAsync(HttpContext ctx, string response)
            {
                Interlocked.Increment(ref _probes);
                return ctx.Response.WriteAsync(response, ctx.RequestAborted);
            }
        }

        internal Task StartAsync(CancellationToken ct) => _app.StartAsync(ct);
        public ValueTask DisposeAsync() => _app.DisposeAsync();
    }

    private static async Task RequireBoundedIngressConnectionsAsync(HttpClient direct, HttpClient forwarded, IngressCaller caller,
        IngressFixtureBackend first, IngressFixtureBackend second, IngressCutLink link, IngressRoles roles, CancellationToken ct)
    {
        var directAddress = direct.BaseAddress!;
        var forwardedAddress = forwarded.BaseAddress!;
        var directPin = roles.WriterKey.Pin;
        var forwardedPin = roles.ForwarderKey.Pin;
        var firstPosts = first.Posts;
        var secondPosts = second.Posts;

        await Task.WhenAll(RequireUnderdeclaredAsync(directAddress, directPin), RequireUnderdeclaredAsync(forwardedAddress, forwardedPin));

        var beforePartial = link.Opened;
        await using (var clientDirect = await RawIngressClient.OpenAsync(directAddress, directPin, ct))
        await using (var clientForwarded = await RawIngressClient.OpenAsync(forwardedAddress, forwardedPin, ct))
        {
            await clientDirect.PostAsync(caller, "{\"model\":\"fixed-a\"", declared: 512, ct);
            await clientForwarded.PostAsync(caller, "{\"model\":\"fixed-a\"", declared: 512, ct);
            await WaitAsync(() => link.Opened >= beforePartial + 1, "the forwarded partial upload connection", ct, roles.Forwarder, roles.Writer);
            Assert.Equal(beforePartial + 1, link.Opened);
            await RequireProgressAsync(forwarded);
        }
        // The partial forwarded request and the complete independent request each established one peer connection.
        Assert.Equal(beforePartial + 2, link.Opened);
        Assert.Equal(firstPosts, first.Posts);

        using (var tlsPhase = CancellationTokenSource.CreateLinkedTokenSource(ct))
        {
            tlsPhase.CancelAfter(TimeSpan.FromSeconds(8));
            await Task.WhenAll(RequireTlsTimeoutAsync(directAddress, tlsPhase.Token), RequireTlsTimeoutAsync(forwardedAddress, tlsPhase.Token));
        }

        using (var headers = CancellationTokenSource.CreateLinkedTokenSource(ct))
        {
            headers.CancelAfter(TimeSpan.FromSeconds(8));
            var stalled = roles.ForwarderSettings.MaxRelays * 2;
            var remaining = stalled + 1;
            var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var downstreamHeaders = Enumerable.Range(0, stalled).Select(_ => OpenPartialHeadersAsync(forwardedAddress, forwardedPin));
            var closed = Task.WhenAll(downstreamHeaders.Append(OpenPartialHeadersAsync(directAddress, directPin)));
            try
            {
                await ready.Task.WaitAsync(headers.Token);
                await RequireProgressAsync(direct);
                await closed;
            }
            finally
            {
                await headers.CancelAsync();
                await closed.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            }

            async Task OpenPartialHeadersAsync(Uri address, string pin)
            {
                await using var raw = await RawIngressClient.OpenAsync(address, pin, headers.Token);
                await raw.WriteAsync("POST /v1/chat/completions HTTP/1.1\r\nHost: 127.0.0.1\r\nContent-Le", headers.Token);
                if (Interlocked.Decrement(ref remaining) == 0) ready.TrySetResult();
                await raw.RequireClosedAsync(headers.Token);
            }
        }

        Assert.Equal(beforePartial + 2, link.Opened);
        using (var idle = CancellationTokenSource.CreateLinkedTokenSource(ct))
        {
            idle.CancelAfter(TimeSpan.FromSeconds(8));
            await using var sameDirect = await RawIngressClient.OpenAsync(directAddress, directPin, idle.Token);
            await using var sameForwarded = await RawIngressClient.OpenAsync(forwardedAddress, forwardedPin, idle.Token);
            await Task.WhenAll(sameDirect.RequireKeepAliveHealthAsync(idle.Token), sameForwarded.RequireKeepAliveHealthAsync(idle.Token));
            await Task.WhenAll(sameDirect.RequireKeepAliveHealthAsync(idle.Token), sameForwarded.RequireKeepAliveHealthAsync(idle.Token));
            var alsoIdle = Enumerable.Range(0, roles.ForwarderSettings.MaxRelays * 2 - 1).Select(_ => OpenAndWaitAsync());
            await Task.WhenAll(alsoIdle.Append(sameDirect.RequireClosedAsync(idle.Token)).Append(sameForwarded.RequireClosedAsync(idle.Token)));

            async Task OpenAndWaitAsync()
            {
                await using var raw = await RawIngressClient.OpenAsync(forwardedAddress, forwardedPin, idle.Token);
                await raw.RequireKeepAliveHealthAsync(idle.Token);
                await raw.RequireClosedAsync(idle.Token);
            }
        }
        await RequireProgressAsync(direct);
        await RequireProgressAsync(forwarded);
        await using var stoppedReader = await RawIngressClient.OpenAsync(forwardedAddress, forwardedPin, smallReceiveWindow: true, ct);
        const string streaming = """{"model":"fixed-a","stream":true,"messages":[{"role":"user","content":"slow-reader"}]}""";
        await stoppedReader.PostAsync(caller, streaming, Encoding.UTF8.GetByteCount(streaming), ct);
        await first.SlowResponse.Task.WaitAsync(ct);
        await first.SlowResponseBlocked.Task.WaitAsync(ct);
        await RequireProgressAsync(forwarded);
        using (var responseCutoff = CancellationTokenSource.CreateLinkedTokenSource(ct))
        {
            responseCutoff.CancelAfter(TimeSpan.FromSeconds(8));
            await first.SlowResponseCancelled.Task.WaitAsync(responseCutoff.Token);
        }
        Assert.Equal(firstPosts + 1, first.Posts);
        Assert.Equal(secondPosts + 5, second.Posts);

        async Task RequireUnderdeclaredAsync(Uri address, string pin)
        {
            await using var raw = await RawIngressClient.OpenAsync(address, pin, ct);
            await raw.PostAsync(caller, """{"model":"fixed-a","messages":[]}""", declared: 1, ct);
            var reply = await raw.ReadReplyAsync(ct);
            Assert.StartsWith("HTTP/1.1 400", reply, StringComparison.Ordinal);
            Assert.Contains("\"code\":\"invalid_request\"", reply, StringComparison.Ordinal);
        }

        async Task RequireProgressAsync(HttpClient client)
        {
            using var response = await IngressPostAsync(client, "fixed-b", "held-input-independent", caller, ct);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            await ValidateStockBufferedAsync(response, "fixed-b", ct);
        }
    }

    private static async Task RequireTlsTimeoutAsync(Uri address, CancellationToken ct)
    {
        using var raw = new TcpClient();
        await raw.ConnectAsync(address.Host, address.Port, ct);
        using var input = raw.GetStream();
        try { Assert.Equal(0, await input.ReadAsync(new byte[1], ct)); }
        catch (IOException) when (!ct.IsCancellationRequested) { }
    }

    private sealed class RawIngressClient(TcpClient tcp, SslStream tls) : IAsyncDisposable
    {
        internal static Task<RawIngressClient> OpenAsync(Uri address, string pin, CancellationToken ct) =>
            OpenAsync(address, pin, smallReceiveWindow: false, ct);

        [System.Diagnostics.CodeAnalysis.SuppressMessage("Reliability", "CA2000:Dispose objects before losing scope",
            Justification = "The returned fixture owns both the TCP and TLS handles.")]
        internal static async Task<RawIngressClient> OpenAsync(Uri address, string pin, bool smallReceiveWindow, CancellationToken ct)
        {
            var tcp = new TcpClient();
            try
            {
                if (smallReceiveWindow) tcp.ReceiveBufferSize = 4096;
                await tcp.ConnectAsync(address.Host, address.Port, ct);
                var stream = new SslStream(tcp.GetStream(), leaveInnerStreamOpen: true);
                try
                {
                    await stream.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
                    {
                        TargetHost = address.Host,
                        ApplicationProtocols = [SslApplicationProtocol.Http11],
                        RemoteCertificateValidationCallback = (_, certificate, _, _) => certificate is not null &&
                            certificate.GetCertHashString(HashAlgorithmName.SHA256) == pin,
                    }, ct);
                    return new(tcp, stream);
                }
                catch
                {
                    await stream.DisposeAsync();
                    throw;
                }
            }
            catch
            {
                tcp.Dispose();
                throw;
            }
        }

        internal Task PostAsync(IngressCaller caller, string bytes, int declared, CancellationToken ct) => WriteAsync(FormattableString.Invariant(
            $"POST /v1/chat/completions HTTP/1.1\r\nHost: 127.0.0.1\r\nConnection: close\r\nAuthorization: Bearer {caller.Proof}\r\n{ProtectedIngressProtocol.Group}: {caller.Group}\r\nContent-Type: application/json\r\nContent-Length: {declared}\r\n\r\n{bytes}"), ct);

        internal Task WriteAsync(string bytes, CancellationToken ct) => tls.WriteAsync(Encoding.UTF8.GetBytes(bytes), ct).AsTask();

        internal async Task<string> ReadReplyAsync(CancellationToken ct)
        {
            using var reader = new StreamReader(tls, leaveOpen: true);
            return await reader.ReadToEndAsync(ct);
        }

        internal async Task RequireClosedAsync(CancellationToken ct)
        {
            try { _ = await ReadReplyAsync(ct); }
            catch (Exception error) when (!ct.IsCancellationRequested && error is IOException or AuthenticationException) { }
        }

        internal async Task RequireKeepAliveHealthAsync(CancellationToken ct)
        {
            await WriteAsync("GET /healthz HTTP/1.1\r\nHost: 127.0.0.1\r\nConnection: keep-alive\r\n\r\n", ct);
            using var reader = new StreamReader(tls, leaveOpen: true);
            Assert.StartsWith("HTTP/1.1 200", await reader.ReadLineAsync(ct), StringComparison.Ordinal);
            var chunked = false;
            var length = false;
            while (await reader.ReadLineAsync(ct) is { Length: > 0 } header)
            {
                Assert.False(header.Equals("Connection: close", StringComparison.OrdinalIgnoreCase));
                chunked |= header.Equals("Transfer-Encoding: chunked", StringComparison.OrdinalIgnoreCase);
                length |= header.Equals("Content-Length: 2", StringComparison.OrdinalIgnoreCase);
            }
            Assert.True(length || chunked);
            var response = new char[2];
            if (chunked) Assert.Equal("2", await reader.ReadLineAsync(ct));
            Assert.Equal(2, await reader.ReadBlockAsync(response, ct));
            Assert.Equal("ok", new string(response));
            if (chunked)
            {
                Assert.Equal(string.Empty, await reader.ReadLineAsync(ct));
                Assert.Equal("0", await reader.ReadLineAsync(ct));
                Assert.Equal(string.Empty, await reader.ReadLineAsync(ct));
            }
        }

        public async ValueTask DisposeAsync()
        {
            await tls.DisposeAsync();
            tcp.Dispose();
        }
    }

    private sealed class IngressCutLink : IAsyncDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource _stop = new();
        private readonly ConcurrentBag<Task> _relays = [];
        private readonly Task _listenerTask;
        private TcpClient? _armed;
        private int _armNext;
        private int _opened;

        internal IngressCutLink(int writerPort)
        {
            _listener.Start();
            Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            _listenerTask = AcceptAsync(writerPort);
        }

        internal int Port { get; }
        internal int Opened => Volatile.Read(ref _opened);
        internal void ArmCut() => Volatile.Write(ref _armNext, 1);

        internal void CutArmedConnection()
        {
            using var peer = Assert.IsType<TcpClient>(Interlocked.Exchange(ref _armed, null));
            peer.Client.LingerState = new LingerOption(true, 0);
        }

        private async Task AcceptAsync(int writerPort)
        {
            try
            {
                while (!_stop.IsCancellationRequested)
                {
                    var accepted = await _listener.AcceptTcpClientAsync(_stop.Token);
                    Interlocked.Increment(ref _opened);
                    if (Interlocked.Exchange(ref _armNext, 0) != 0) Volatile.Write(ref _armed, accepted);
                    _relays.Add(RelayAsync(accepted, writerPort, _stop.Token));
                }
            }
            catch (OperationCanceledException) when (_stop.IsCancellationRequested) { }
        }

        [System.Diagnostics.CodeAnalysis.SuppressMessage("IDisposableAnalyzers.Correctness", "IDISP007:Don't dispose injected",
            Justification = "The relay owns both accepted sockets and closes its two exchanges together.")]
        private static async Task RelayAsync(TcpClient caller, int writerPort, CancellationToken ct)
        {
            using (caller)
            using (var writer = new TcpClient())
            {
                try
                {
                    await writer.ConnectAsync(IPAddress.Loopback, writerPort, ct);
                    using var session = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    using var left = caller.GetStream();
                    using var right = writer.GetStream();
                    var request = left.CopyToAsync(right, session.Token);
                    var reply = right.CopyToAsync(left, session.Token);
                    await Task.WhenAny(request, reply);
                    await session.CancelAsync();
                    await Task.WhenAll(request, reply).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                }
                catch (Exception error) when (error is IOException or SocketException or OperationCanceledException) { }
            }
        }

        public async ValueTask DisposeAsync()
        {
            await _stop.CancelAsync();
            await _listenerTask;
            _listener.Stop();
            await Task.WhenAll(_relays);
            _stop.Dispose();
        }
    }
}
