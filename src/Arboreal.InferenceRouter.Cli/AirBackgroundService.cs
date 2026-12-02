using System.ComponentModel;
using System.Diagnostics;
using System.Net.Sockets;
using Arboreal.InferenceRouter.Server;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Arboreal.InferenceRouter.Cli;

internal static class AirBackgroundService
{
    internal const string Unit = "arboreal-inference-router.service";
    internal const int StartTimeoutSeconds = 90;

    internal static async Task<int> ServeAsync(string[] args)
    {
        string? config = null;
        string? listen = null;
        var foreground = false;
        for (var i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--foreground" when !foreground:
                    foreground = true;
                    break;
                case "-c" or "--config" when config is null && i + 1 < args.Length && args[i + 1] is { Length: > 0 } value && value[0] != '-':
                    config = args[++i];
                    break;
                case "-l" or "--listen" when listen is null && i + 1 < args.Length && args[i + 1] is { Length: > 0 } url && url[0] != '-':
                    listen = args[++i];
                    break;
                default:
                    Console.Error.WriteLine("usage: air serve [--foreground] [--config FILE] [--listen URL]");
                    return 2;
            }
        }
        if (foreground || !OperatingSystem.IsLinux())
        {
            string[] runArgs = listen is null ? [] : [$"--urls={listen}"];
            if (!OperatingSystem.IsLinux() || Environment.GetEnvironmentVariable("NOTIFY_SOCKET") is not { Length: > 0 } address)
                return await ServerApp.RunAsync(runArgs, config).ConfigureAwait(false);
            return await ServeNotifyingAsync(runArgs, config, address).ConfigureAwait(false);
        }
        return await RunAsync(StartCommand(config, listen), "AIR is ready. Use air restart to drain and restart it, or air stop to shut it down.").ConfigureAwait(false);
    }

    private static async Task<int> ServeNotifyingAsync(string[] runArgs, string? config, string address)
    {
        var socketPath = AirServiceRestart.ServiceSocketPath();
        var path = Path.GetFullPath(RouterConfigLoader.ResolveFilePath(config));
        var background = socketPath is null ? null : ServerApp.BackgroundConfiguration.Read(path);
        await using var app = ServerApp.Build(runArgs, path, null, TimeProvider.System, background: background);
        using var control = socketPath is null ? null : new AirServiceRestart.Listener(socketPath);
        var urls = app.Configuration["urls"];
        byte[] Validate()
        {
            var next = ServerApp.BackgroundConfiguration.Read(path);
            next.ValidateListener(urls);
            return next.Fingerprint;
        }

        await app.StartAsync().ConfigureAwait(false);
        using (var notify = new Socket(AddressFamily.Unix, SocketType.Dgram, ProtocolType.Unspecified))
        {
            var endpoint = new UnixDomainSocketEndPoint(address[0] == '@' ? "\0" + address[1..] : address);
            notify.SendTo("READY=1"u8, SocketFlags.None, endpoint);
        }

        var shutdown = app.WaitForShutdownAsync();
        if (control is not null)
        {
            var listen = control.RunAsync(app.Services.GetRequiredService<RouterCore>(), app.Lifetime, background!.Fingerprint, Validate);
            try { await listen.ConfigureAwait(false); }
            finally
            {
                app.Lifetime.StopApplication();
                await shutdown.ConfigureAwait(false);
            }
            return control.RestartCommitted ? AirServiceRestart.RestartExitCode : 0;
        }
        await shutdown.ConfigureAwait(false);
        return 0;
    }

    internal static ProcessStartInfo StartCommand(string? config, string? listen)
    {
        var start = new ProcessStartInfo("/usr/bin/systemd-run") { UseShellExecute = false };
        foreach (var argument in new[] { "--user", "--collect", "--quiet", "--service-type=notify",
            "--expand-environment=no", "--unit=" + Unit,
            FormattableString.Invariant($"--property=TimeoutStartSec={StartTimeoutSeconds}s"),
            "--property=RuntimeDirectory=" + AirServiceRestart.RuntimeDirectory, "--property=RuntimeDirectoryMode=0700",
            FormattableString.Invariant($"--property=RestartForceExitStatus={AirServiceRestart.RestartExitCode}"),
            FormattableString.Invariant($"--property=SuccessExitStatus={AirServiceRestart.RestartExitCode}"),
            "--setenv=" + AirServiceRestart.ActivationEnvironment + "=1",
            "--working-directory=" + Environment.CurrentDirectory })
            start.ArgumentList.Add(argument);
        foreach (var name in new[] { "ARBOREAL_ROUTER_RELOAD_TOKEN", "ARBOREAL_ROUTER_TARGET_RESET_ENABLED",
                     "ARBOREAL_ROUTER_CONCURRENCY_FILE", "ASPNETCORE_URLS" })
            if (Environment.GetEnvironmentVariable(name) is not null) start.ArgumentList.Add("--setenv=" + name);
        start.ArgumentList.Add("--");
        var executable = Environment.ProcessPath ?? throw new InvalidOperationException("Unable to locate AIR executable.");
        start.ArgumentList.Add(executable);
        if (string.Equals(Path.GetFileName(executable), "dotnet", StringComparison.Ordinal))
            start.ArgumentList.Add(Path.GetFullPath(Environment.GetCommandLineArgs()[0]));
        start.ArgumentList.Add("serve");
        start.ArgumentList.Add("--foreground");
        start.ArgumentList.Add("--config");
        start.ArgumentList.Add(Path.GetFullPath(RouterConfigLoader.ResolveFilePath(config)));
        if (listen is not null)
        {
            start.ArgumentList.Add("--listen");
            start.ArgumentList.Add(listen);
        }
        return start;
    }

    internal static Task<int> StopAsync(string[] args)
    {
        var force = args is ["--force"];
        if (!OperatingSystem.IsLinux() || (args.Length != 0 && !force))
        {
            Console.Error.WriteLine("usage: air stop [--force] (Linux background user service)");
            return Task.FromResult(2);
        }
        return RunAsync(StopCommand(force), force ? "Sent SIGKILL to the AIR service." : "AIR stopped.");
    }

    internal static ProcessStartInfo StopCommand(bool force)
    {
        var stop = new ProcessStartInfo("/usr/bin/systemctl") { UseShellExecute = false };
        stop.ArgumentList.Add("--user");
        if (force)
        {
            stop.ArgumentList.Add("kill");
            stop.ArgumentList.Add("--signal=SIGKILL");
        }
        else
        {
            stop.ArgumentList.Add("stop");
        }
        stop.ArgumentList.Add(Unit);
        return stop;
    }

    private static async Task<int> RunAsync(ProcessStartInfo command, string success)
    {
        try
        {
            using var child = Process.Start(command) ?? throw new InvalidOperationException("Could not launch the service manager.");
            await child.WaitForExitAsync().ConfigureAwait(false);
            if (child.ExitCode == 0) Console.WriteLine(success);
            else Console.Error.WriteLine("Inspect the AIR service with journalctl --user -u " + Unit);
            return child.ExitCode;
        }
        catch (Win32Exception)
        {
            Console.Error.WriteLine("User systemd is unavailable. Use air serve --foreground.");
            return 1;
        }
    }
}
