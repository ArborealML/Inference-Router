namespace Arboreal.InferenceRouter.Server;

public static partial class ServerApp
{
    /// <summary>Run the ordinary serving pipeline with a protected commercial writer enrollment.</summary>
    public static async Task<int?> TryRunCommercialAsync(string[] args)
    {
        const string option = "--commercial-authority";
        if (!Array.Exists(args, static arg => arg == option || arg.StartsWith(option + "=", StringComparison.Ordinal))) return null;
        string? directory = args switch
        {
            [option, var path] when path.Length != 0 && path[0] != '-' => path,
            [var assignment] when assignment.StartsWith(option + "=", StringComparison.Ordinal) => assignment[(option.Length + 1)..],
            _ => null,
        };
        if (string.IsNullOrWhiteSpace(directory))
        {
            Console.Error.WriteLine("Usage: serve --commercial-authority <protected-authority-directory>.");
            return 2;
        }
        using var stop = new CancellationTokenSource();
        Console.CancelKeyPress += Cancel;
        try { return await CommercialServer.RunAsync(directory, stop.Token).ConfigureAwait(false); }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { return 0; }
        catch (Exception error) when (OwnedPrivatePolicy.IsRecoverableAuthorityFailure(error))
        {
            Console.Error.WriteLine("The server could not bind or retain the protected commercial authority.");
            return 1;
        }
        finally { Console.CancelKeyPress -= Cancel; }

        void Cancel(object? sender, ConsoleCancelEventArgs eventArgs)
        {
            eventArgs.Cancel = true;
            stop.Cancel();
        }
    }
}
