using System.Collections.Concurrent;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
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
    private static HttpClient IngressClient(string pin, int port) => new(new SocketsHttpHandler
    {
        UseProxy = false,
        AllowAutoRedirect = false,
        SslOptions = new SslClientAuthenticationOptions
        {
            RemoteCertificateValidationCallback = (_, certificate, _, _) => certificate is not null &&
                certificate.GetCertHashString(HashAlgorithmName.SHA256) == pin,
        },
    }) { BaseAddress = new UriBuilder("https", "127.0.0.1", port).Uri, Timeout = Timeout.InfiniteTimeSpan };

    private sealed record IngressRoles(HostClosedRouteStagingTests Fixture, StockChild Writer, StockChild Forwarder,
        ProtectedIngressWriterBootstrap WriterSettings, ProtectedIngressForwarderBootstrap ForwarderSettings,
        string Router, StockPeerKey WriterKey, StockPeerKey ForwarderKey, StockPeerKey? ManagerRouterKey)
    {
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
        internal int Posts => Volatile.Read(ref _posts);
        internal Uri Endpoint => new(_app.Urls.Single() + "/v1");
        internal TaskCompletionSource Held { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Lost { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource LostCancelled { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal IngressFixtureBackend(string model)
        {
            var builder = WebApplication.CreateSlimBuilder(["--urls=http://127.0.0.1:0"]);
            _app = builder.Build();
            _app.MapGet("/v1/models", ctx => ctx.Response.WriteAsync($$"""{"data":[{"id":"{{model}}"}]}""", ctx.RequestAborted));
            _app.MapGet("/props", ctx => ctx.Response.WriteAsync("""{"n_ctx":8192,"total_slots":1}""", ctx.RequestAborted));
            _app.MapPost("/v1/chat/completions", async ctx =>
            {
                Assert.False(ctx.Request.Headers.ContainsKey("Authorization"));
                Assert.False(ctx.Request.Headers.ContainsKey(ProtectedIngressProtocol.Forward));
                using var request = await JsonDocument.ParseAsync(ctx.Request.Body, cancellationToken: ctx.RequestAborted);
                var input = request.RootElement.GetProperty("messages")[0].GetProperty("content").GetString();
                Interlocked.Increment(ref _posts);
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
        }

        internal Task StartAsync(CancellationToken ct) => _app.StartAsync(ct);
        public ValueTask DisposeAsync() => _app.DisposeAsync();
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
