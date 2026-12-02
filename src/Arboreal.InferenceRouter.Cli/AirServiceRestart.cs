using System.ComponentModel;
using System.Diagnostics;
using System.Net.Sockets;
using Microsoft.Extensions.Hosting;

namespace Arboreal.InferenceRouter.Cli;

internal static class AirServiceRestart
{
    internal const string RuntimeDirectory = "arboreal-inference-router";
    internal const int RestartExitCode = 75;
    internal const string ActivationEnvironment = "ARBOREAL_ROUTER_SERVICE_RESTART";
    private const byte RestartRequest = 1;
    private const byte ConfigurationRequest = 2;
    private const byte Committed = 1;
    private const byte Busy = 2;
    private const byte InvalidConfiguration = 3;
    private const byte Configuration = 4;
    private const int FingerprintSize = 32;

    private static readonly TimeSpan HandshakeLimit = TimeSpan.FromSeconds(5);
    // Once committed, the old host still shuts down before systemd starts the replacement.
    private static readonly TimeSpan ReadinessLimit =
        new HostOptions().ShutdownTimeout + TimeSpan.FromSeconds(AirBackgroundService.StartTimeoutSeconds + 10);
    private static readonly TimeSpan ReadinessInterval = TimeSpan.FromMilliseconds(200);

    internal static string? ServiceSocketPath()
    {
        if (Environment.GetEnvironmentVariable(ActivationEnvironment) != "1") return null;
        var directory = Environment.GetEnvironmentVariable("RUNTIME_DIRECTORY");
        var invocation = Environment.GetEnvironmentVariable("INVOCATION_ID");
        return Path.IsPathFullyQualified(directory ?? "") && ValidInvocation(invocation)
            ? SocketPath(directory!, invocation!) : null;
    }

    private static bool ValidInvocation(string? value) =>
        Guid.TryParseExact(value, "N", out var invocation) && invocation != Guid.Empty;

    internal static string SocketPath(string directory, string invocation) => Path.Join(directory, invocation + ".sock");

    internal static async Task<int> RestartAsync(string[] args)
    {
        if (!OperatingSystem.IsLinux() || args.Length != 0)
        {
            Console.Error.WriteLine("usage: air restart (Linux background user service)");
            return 2;
        }
        var runtime = Environment.GetEnvironmentVariable("XDG_RUNTIME_DIR");
        if (!Path.IsPathFullyQualified(runtime ?? ""))
        {
            Console.Error.WriteLine("AIR restart requires the local systemd user session and its XDG_RUNTIME_DIR.");
            return 1;
        }

        using var cancellation = new CancellationTokenSource();
        ConsoleCancelEventHandler cancel = (_, eventArgs) =>
        {
            eventArgs.Cancel = true;
            cancellation.Cancel();
        };
        Console.CancelKeyPress += cancel;
        try
        {
            using var restart = File.Open(Path.Join(runtime, RuntimeDirectory + ".restart.lock"),
                FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            var control = Path.Join(runtime, RuntimeDirectory);
            return await RestartAsync(control, ReadServiceAsync, Console.Out, Console.Error, cancellation.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Win32Exception)
        {
            Console.Error.WriteLine("Could not acquire the AIR restart lock or reach user systemd. Check for an active restart.");
            return 1;
        }
        finally { Console.CancelKeyPress -= cancel; }
    }

    internal sealed record ServiceState(string Invocation, string Active, string Sub, string Type, string Result)
    {
        internal bool Ready => Type == "notify" && Active == "active" && Sub == "running" && ValidInvocation(Invocation);
        internal bool Failed => Active == "failed" || Result is not ("" or "success");
    }

    internal static async Task<int> RestartAsync(string controlDirectory, Func<CancellationToken, Task<ServiceState>> readService,
        TextWriter output, TextWriter error, CancellationToken ct)
    {
        var committed = false;
        try
        {
            var current = await readService(ct).ConfigureAwait(false);
            if (!current.Ready)
            {
                await error.WriteLineAsync("No ready AIR background user service was found.".AsMemory(), CancellationToken.None).ConfigureAwait(false);
                return 1;
            }
            var request = await RequestRestartAsync(SocketPath(controlDirectory, current.Invocation), output, ct).ConfigureAwait(false);
            if (request.Code != Committed)
            {
                await error.WriteLineAsync((request.Code switch
                {
                    Busy => "AIR is already draining for restart.",
                    InvalidConfiguration => "AIR could not validate its configured service file. The current service remains running.",
                    _ => "The current AIR service did not acknowledge restart. It may need to be started once with the new air serve.",
                }).AsMemory(), CancellationToken.None).ConfigureAwait(false);
                return 1;
            }

            committed = true;
            using var startup = CancellationTokenSource.CreateLinkedTokenSource(ct);
            startup.CancelAfter(ReadinessLimit);
            while (true)
            {
                var next = await readService(startup.Token).ConfigureAwait(false);
                if (next.Ready && !string.Equals(current.Invocation, next.Invocation, StringComparison.Ordinal))
                {
                    var fingerprint = await ReadFingerprintAsync(SocketPath(controlDirectory, next.Invocation), startup.Token).ConfigureAwait(false);
                    if (!request.Fingerprint.AsSpan().SequenceEqual(fingerprint))
                    {
                        await error.WriteLineAsync("The replacement AIR service loaded a different configuration from the one validated before restart.".AsMemory(), CancellationToken.None)
                            .ConfigureAwait(false);
                        return 1;
                    }
                    await output.WriteLineAsync("AIR restarted and is ready.".AsMemory(), CancellationToken.None).ConfigureAwait(false);
                    return 0;
                }
                // A clean exit can be visible before systemd reports the new invocation.
                if (next.Failed)
                {
                    await error.WriteLineAsync("The replacement AIR service failed to become ready. Inspect its user journal.".AsMemory(), CancellationToken.None)
                        .ConfigureAwait(false);
                    return 1;
                }
                await Task.Delay(ReadinessInterval, startup.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            await error.WriteLineAsync((committed ? "Readiness wait cancelled after restart committed." : "AIR restart wait cancelled.").AsMemory(), CancellationToken.None)
                .ConfigureAwait(false);
            return 130;
        }
        catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException or ArgumentException)
        {
            await error.WriteLineAsync((committed
                ? "Could not verify replacement AIR readiness. Inspect its user journal."
                : "Could not reach the current AIR restart endpoint. An older service must first be started with the new air serve.").AsMemory(), CancellationToken.None)
                .ConfigureAwait(false);
            return 1;
        }
    }

    private static async Task<ServiceState> ReadServiceAsync(CancellationToken ct)
    {
        var start = new ProcessStartInfo("/usr/bin/systemctl")
        {
            RedirectStandardOutput = true,
            UseShellExecute = false,
        };
        foreach (var arg in new[] { "--user", "show", "--property=InvocationID,ActiveState,SubState,Type,Result", AirBackgroundService.Unit })
            start.ArgumentList.Add(arg);
        using var child = Process.Start(start) ?? throw new InvalidOperationException("Could not launch user systemd.");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(HandshakeLimit);
        var output = await child.StandardOutput.ReadToEndAsync(timeout.Token).ConfigureAwait(false);
        await child.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
        string invocation = "", active = "", sub = "", type = "", result = "";
        foreach (var line in output.Split('\n'))
        {
            var separator = line.IndexOf('=', StringComparison.Ordinal);
            if (separator < 0) continue;
            var value = line[(separator + 1)..];
            switch (line[..separator])
            {
                case "InvocationID": invocation = value; break;
                case "ActiveState": active = value; break;
                case "SubState": sub = value; break;
                case "Type": type = value; break;
                case "Result": result = value; break;
            }
        }
        return new(invocation, active, sub, type, result);
    }

    private static async Task<(byte Code, byte[] Fingerprint)> RequestRestartAsync(string path, TextWriter output, CancellationToken ct)
    {
        using var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        using (var connect = CancellationTokenSource.CreateLinkedTokenSource(ct))
        {
            connect.CancelAfter(HandshakeLimit);
            await socket.ConnectAsync(new UnixDomainSocketEndPoint(path), connect.Token).ConfigureAwait(false);
        }
        using var stream = new NetworkStream(socket);
        await stream.WriteAsync(new byte[] { RestartRequest }, ct).ConfigureAwait(false);
        await output.WriteLineAsync("Waiting for AIR to drain accepted work.".AsMemory(), CancellationToken.None).ConfigureAwait(false);
        var code = new byte[1];
        await stream.ReadExactlyAsync(code, ct).ConfigureAwait(false);
        var fingerprint = new byte[FingerprintSize];
        if (code[0] == Committed) await stream.ReadExactlyAsync(fingerprint, ct).ConfigureAwait(false);
        return (code[0], fingerprint);
    }

    private static async Task<byte[]> ReadFingerprintAsync(string path, CancellationToken ct)
    {
        using var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        await socket.ConnectAsync(new UnixDomainSocketEndPoint(path), ct).ConfigureAwait(false);
        using var stream = new NetworkStream(socket);
        await stream.WriteAsync(new byte[] { ConfigurationRequest }, ct).ConfigureAwait(false);
        var response = new byte[FingerprintSize + 1];
        await stream.ReadExactlyAsync(response, ct).ConfigureAwait(false);
        if (response[0] != Configuration) throw new IOException("Invalid AIR service response.");
        return response[1..];
    }

    internal sealed class Listener : IDisposable
    {
        private readonly string _path;
        private readonly Socket _socket;

        internal Listener(string path)
        {
            _path = path;
            _socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            try
            {
                _socket.Bind(new UnixDomainSocketEndPoint(path));
                _socket.Listen(8);
            }
            catch
            {
                _socket.Dispose();
                throw;
            }
        }

        internal bool RestartCommitted { get; private set; }

        internal async Task RunAsync(RouterCore router, IHostApplicationLifetime app, byte[] fingerprint,
            Func<byte[]> validate)
        {
            var stopping = app.ApplicationStopping;
            var clients = new HashSet<Task>();
            try
            {
                while (true)
                {
                    var connection = await _socket.AcceptAsync(stopping).ConfigureAwait(false);
                    clients.RemoveWhere(static task => task.IsCompletedSuccessfully);
                    clients.Add(HandleAsync(connection, router, app, fingerprint, validate));
                }
            }
            catch (OperationCanceledException) when (stopping.IsCancellationRequested) { }
            finally { await Task.WhenAll(clients).ConfigureAwait(false); }
        }

        private async Task HandleAsync(Socket connection, RouterCore router, IHostApplicationLifetime app,
            byte[] fingerprint, Func<byte[]> validate)
        {
            using (var stream = new NetworkStream(connection, ownsSocket: true))
            {
                try
                {
                    var request = new byte[1];
                    using (var setup = CancellationTokenSource.CreateLinkedTokenSource(app.ApplicationStopping))
                    {
                        setup.CancelAfter(HandshakeLimit);
                        if (await stream.ReadAsync(request, setup.Token).ConfigureAwait(false) == 0) return;
                    }
                    if (request[0] == ConfigurationRequest)
                    {
                        await WriteFingerprintAsync(stream, Configuration, fingerprint).ConfigureAwait(false);
                        return;
                    }
                    if (request[0] != RestartRequest) return;
                    if (!router.TryBeginServiceDrain())
                    {
                        await stream.WriteAsync(new byte[] { Busy }, app.ApplicationStopping).ConfigureAwait(false);
                        return;
                    }
                    await DrainAsync(stream, router, app, validate).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException)
                {
                    // End the owner-local request on lost transport or host shutdown.
                }
            }
        }

        private async Task DrainAsync(NetworkStream stream, RouterCore router, IHostApplicationLifetime app, Func<byte[]> validate)
        {
            using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(app.ApplicationStopping);
            var watch = WatchPeerAsync(stream, cancellation);
            var ct = cancellation.Token;
            byte[]? fingerprint = null;
            var invalid = false;
            try
            {
                do
                {
                    await router.WaitForServiceDrainAsync(ct).ConfigureAwait(false);
                    try { fingerprint = validate(); }
                    catch (Exception ex) when (ex is RouterConfigException or IOException or UnauthorizedAccessException or
                        ArgumentException or FormatException or OverflowException)
                    {
                        invalid = true;
                        break;
                    }
                }
                while (!router.TryCommitServiceRestart(ct));

                if (!invalid)
                {
                    RestartCommitted = true;
                    try { await WriteFingerprintAsync(stream, Committed, fingerprint!).ConfigureAwait(false); }
                    finally { app.StopApplication(); }
                }
            }
            finally
            {
                router.EndServiceDrain();
                await cancellation.CancelAsync().ConfigureAwait(false);
                await watch.ConfigureAwait(false);
            }

            if (invalid)
                await stream.WriteAsync(new byte[] { InvalidConfiguration }, app.ApplicationStopping).ConfigureAwait(false);
        }

        private static async Task WatchPeerAsync(NetworkStream stream, CancellationTokenSource cancellation)
        {
            try { await stream.ReadExactlyAsync(new byte[1], cancellation.Token).ConfigureAwait(false); }
            catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException) { }
            await cancellation.CancelAsync().ConfigureAwait(false);
        }

        private static ValueTask WriteFingerprintAsync(NetworkStream stream, byte code, byte[] fingerprint)
        {
            var reply = new byte[FingerprintSize + 1];
            reply[0] = code;
            fingerprint.CopyTo(reply.AsSpan(1));
            return stream.WriteAsync(reply, CancellationToken.None);
        }

        public void Dispose()
        {
            _socket.Dispose();
            File.Delete(_path);
        }
    }
}
