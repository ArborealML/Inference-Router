using System.Text.Json;

namespace Arboreal.InferenceRouter.Cli;

internal static class AirTuneRun
{
    private const string Usage = "usage: air tune run [--config FILE] --engine ENGINE --model MODEL --seed HEX " +
        "--host-record FILE --out FILE (--profile TIER --max-concurrency 1 [--admission FILE] | --progressive --max-concurrency N [--exhaustive])";

    internal static async Task<int> RunAsync(string[] args, ITuneAdmission? admission, TextWriter error,
        TimeProvider? clock = null, CancellationToken cancellationToken = default)
    {
        RunArguments? options;
        try
        {
            options = ParseArguments(args);
        }
        catch (RouterConfigException)
        {
            return Error(error, "error: could not locate the user home directory; specify --config FILE");
        }
        if (options is null) return Error(error, Usage, 2);

        using var proc = AirTuneFile.OpenProcDescriptors();
        if (proc is null) return Error(error, "error: unsupported platform or file admission facility");
        var workload = options.Workload;
        var configBytes = AirTuneFile.Read(proc, workload.Path);
        if (configBytes is null) return Error(error, "error: tuning config file could not be read");
        var config = AirTuneWorkloadPlan.ParseConfig(configBytes, workload.Path);
        if (config is null) return Error(error, "error: invalid tuning workload config");
        var manifest = AirTuneWorkloadPlan.Build(config, workload.Engine, workload.Model, workload.Profile, workload.Seed, workload.Cap);
        if (manifest is null) return Error(error, "error: invalid tuning workload target or tier");
        var hostBytes = AirTuneFile.Read(proc, options.HostPath);
        var progressiveHost = options.Progressive ? AirTuneProgressive.ReadHost(hostBytes, manifest) : null;
        var singletonHost = options.Progressive ? null : ReadHost(hostBytes);
        if (progressiveHost is null && singletonHost is null) return Error(error, "error: invalid tuning host record");

        using var directory = AirTuneFile.PinOutputDirectory(options.OutputPath);
        if (directory is null) return Error(error, "error: tuning output directory could not be opened");
        var name = Path.GetFileName(options.OutputPath);
        using var output = AirTuneFile.CreateOutput(directory, name);
        if (output is null) return Error(error, "error: tuning output path must be new and supported");

        using var enrolled = admission is null && options.AdmissionPath is { } path ? AirTuneWriterAdmission.Open(proc, path) : null;
        admission ??= enrolled;
        var engine = config.Engines[manifest.Engine];
        byte[] bytes;
        string status;
        string? reason;
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        void Cancel(object? sender, ConsoleCancelEventArgs args)
        {
            args.Cancel = true;
            try { stop.Cancel(); }
            catch (ObjectDisposedException) { /* The run finished while this signal was being delivered. */ }
        }

        Console.CancelKeyPress += Cancel;
        try
        {
            if (progressiveHost is not null)
            {
                var result = await AirTuneProgressive.MeasureAsync(admission, engine, manifest,
                    progressiveHost, options.Exhaustive, clock ?? TimeProvider.System, stop.Token).ConfigureAwait(false);
                bytes = JsonSerializer.SerializeToUtf8Bytes(result, AirTuneProgressiveJsonContext.Default.TuneProgressiveEvidence);
                (status, reason) = (result.Status, result.Reason);
                if (bytes.Length >= AirTuneProgressive.MaxArtifactBytes) return Error(error, "error: invalid tuning run evidence");
            }
            else
            {
                var result = await AirTuneSingleModel.MeasureAsync(admission, engine, manifest,
                    singletonHost!.RecipeSha256, stop.Token).ConfigureAwait(false);
                bytes = JsonSerializer.SerializeToUtf8Bytes(result, AirTuneRunJsonContext.Default.TuneRunEvidence);
                if (bytes.Length >= AirTuneRecord.MaxBytes ||
                    (result.Summary is not null || result.Status == "passed") && TuneRunEvidence.ReadSummary(bytes) is null)
                    return Error(error, "error: invalid tuning run evidence");
                (status, reason) = (result.Status, result.Reason);
            }

            var publication = AirTuneFile.InstallOutput(proc, directory, output, name, bytes);
            if (publication == AirTuneFile.Publication.NotPublished)
                return Error(error, "error: tuning run could not be published");
            if (publication == AirTuneFile.Publication.DurabilityUnconfirmed)
                return Error(error, "error: complete tuning run is visible but directory durability is unconfirmed");

            return status == "passed" ? 0 : Error(error, "error: tuning run " + status + " (" + reason + ")");
        }
        finally { Console.CancelKeyPress -= Cancel; }
    }

    private static TuneHostRecord? ReadHost(byte[]? bytes)
    {
        if (bytes is null || bytes.Length > AirTuneRecord.MaxBytes) return null;
        try
        {
            var record = JsonSerializer.Deserialize(bytes, AirTuneRunJsonContext.Default.TuneHostRecord);
            return record is { SchemaVersion: 1, RecipeSha256: { } digest } && AirTuneRecord.IsDigest(digest) ? record : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static RunArguments? ParseArguments(string[] args)
    {
        if (args.Length is < 12 or > 18) return null;
        string? host = null, output = null, admission = null;
        var progressive = false;
        var exhaustive = false;
        var remaining = new List<string>();
        for (var index = 0; index < args.Length; index++)
        {
            var name = args[index];
            if (name == "--progressive" && !progressive) { progressive = true; continue; }
            if (name == "--exhaustive" && !exhaustive) { exhaustive = true; continue; }
            if (++index == args.Length) return null;
            var value = args[index];
            if (name is "--host-record" or "--out" or "--admission")
            {
                if (!AirTuneWorkloadPlan.IsDirectPath(value) || value.AsSpan().Contains('\0')) return null;
                if (name == "--host-record" && host is null) host = value;
                else if (name == "--out" && output is null) output = value;
                else if (name == "--admission" && admission is null) admission = value;
                else return null;
            }
            else
            {
                remaining.Add(name);
                remaining.Add(value);
            }
        }

        if (host is null || output is null || AirTuneWorkloadPlan.ParseArguments([.. remaining]) is not { } workload ||
            (progressive ? workload.Profile is not null || admission is not null : exhaustive || workload.Cap != 1 || workload.Profile is null))
            return null;
        return new(workload, host, output, progressive, exhaustive, admission);
    }

    private static int Error(TextWriter error, string message, int status = 1)
    {
        error.WriteLine(message);
        return status;
    }

    private sealed record RunArguments(AirTuneWorkloadPlan.PlanArguments Workload, string HostPath, string OutputPath,
        bool Progressive, bool Exhaustive, string? AdmissionPath);
}
