using Arboreal.InferenceRouter.Lifecycle;

namespace Arboreal.InferenceRouter.Server;

public static partial class ServerApp
{
    private enum ProtectedRole { Combined, ManagerRouter, IngressWriter, IngressForwarder }

    /// <summary>Run the selected protected role before ordinary router startup.</summary>
    public static async Task<int?> TryRunCommissionedAsync(string[] args)
    {
        string? directory = null;
        var role = ProtectedRole.Combined;
        var hostArgs = new List<string>();
        for (var i = 0; i < args.Length; i++)
        {
            var arg = args[i];
            if (ReadRole(arg) is { } selected)
            {
                if (directory is not null) return Usage();
                var equal = arg.IndexOf('=', StringComparison.Ordinal);
                if (equal < 0 && (i + 1 == args.Length || IsOption(args[i + 1]))) return Usage();
                directory = equal < 0 ? args[++i] : arg[(equal + 1)..];
                if (string.IsNullOrWhiteSpace(directory)) return Usage();
                role = selected;
            }
            else hostArgs.Add(arg);
        }

        if (directory is null) return null;
        if (role is ProtectedRole.IngressWriter or ProtectedRole.IngressForwarder && hostArgs.Count != 0) return Usage();
        if (hostArgs.Exists(static arg => arg is "--config" or "-c" || arg.StartsWith("--config=", StringComparison.Ordinal)))
            return Usage();
        for (var i = 0; i < hostArgs.Count; i++)
        {
            if (hostArgs[i] is not ("--listen" or "-l")) continue;
            if (i + 1 == hostArgs.Count || IsOption(hostArgs[i + 1])) return Usage();
            hostArgs[i] = "--urls=" + hostArgs[i + 1];
            hostArgs.RemoveAt(i + 1);
        }

        using var stop = new CancellationTokenSource();
        Console.CancelKeyPress += Cancel;
        try
        {
            return await (role switch
            {
                ProtectedRole.IngressWriter => ProtectedIngressStartup.RunWriterAsync(directory, stop.Token),
                ProtectedRole.IngressForwarder => ProtectedIngressStartup.RunForwarderAsync(directory, stop.Token),
                ProtectedRole.ManagerRouter => RemoteRouterProgram.RunAsync([.. hostArgs], directory, stop.Token),
                _ => CommissionedServer.RunAsync([.. hostArgs], directory, stop.Token),
            }).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { return 0; }
        catch (Exception error) when (OperationHeadTransport.IsUnavailable(error) ||
            error is InvalidOperationException or RouterConfigException or PlatformNotSupportedException or
                DllNotFoundException or EntryPointNotFoundException)
        {
            Console.Error.WriteLine("The commissioned server could not bind or retain the protected serving authority.");
            return 1;
        }
        finally { Console.CancelKeyPress -= Cancel; }

        void Cancel(object? sender, ConsoleCancelEventArgs eventArgs)
        {
            eventArgs.Cancel = true;
            stop.Cancel();
        }

        static bool IsOption(string arg) => arg.Length != 0 && arg[0] == '-';

        static int Usage()
        {
            Console.Error.WriteLine("Usage: serve [--commissioned | --manager-router | --ingress-writer | --ingress-forwarder] <protected-authority-directory>.");
            return 2;
        }
    }

    private static ProtectedRole? ReadRole(string arg)
    {
        var equal = arg.IndexOf('=', StringComparison.Ordinal);
        return (equal < 0 ? arg.AsSpan() : arg.AsSpan(0, equal)) switch
        {
            "--commissioned" => ProtectedRole.Combined,
            "--manager-router" => ProtectedRole.ManagerRouter,
            "--ingress-writer" => ProtectedRole.IngressWriter,
            "--ingress-forwarder" => ProtectedRole.IngressForwarder,
            _ => null,
        };
    }
}
