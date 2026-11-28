using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using Arboreal.InferenceRouter.Cli;
using Arboreal.InferenceRouter.Lifecycle;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using static Arboreal.InferenceRouter.Tests.CliCompletionProcessTests;

namespace Arboreal.InferenceRouter.Tests;

public sealed partial class AirTuneSingleModelTests
{
    [Fact(Timeout = 30_000)]
    public async Task StockTuneUsesOnlyItsEnrolledTlsWriterThroughTheNormalCommand()
    {
        if (!OperatingSystem.IsLinux()) return;
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        var ct = deadline.Token;
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var certificateRequest = new CertificateRequest("CN=fixture-stock-tune", key, HashAlgorithmName.SHA256);
        var names = new SubjectAlternativeNameBuilder();
        names.AddIpAddress(IPAddress.Loopback);
        certificateRequest.CertificateExtensions.Add(names.Build());
        using var certificate = certificateRequest.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
        await using var capture = new Capture("success");
        var builder = WebApplication.CreateSlimBuilder([]);
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(options => options.Listen(IPAddress.Loopback, 0, listener => listener.UseHttps(certificate)));
        await using var app = builder.Build();
        const int writerBodyLimit = 131_072;
        var firstOversizeBody = 0;
        int? advertisedBodyLimit = null;
        var refuseFourthCount = false;
        var calls = 0;
        var interrupt = false;
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var disconnected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var released = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var proof = new string('a', 43);
        var counts = new Dictionary<string, (byte[] Body, TuningCountReceipt Receipt)>(StringComparer.Ordinal);
        var originals = new Dictionary<Guid, TuningOriginal>();
        var lease = Guid.Empty;
        var engine = new EngineDefinition { Name = "fixture", Endpoint = new Uri("http://127.0.0.1:1/v1") };
        app.Run(ServeAsync);
        await app.StartAsync(ct);
        var url = new Uri(app.Urls.Single() + "/");
        var enrollment = new TuneWriterEnrollment(1, url, certificate.GetCertHashString(HashAlgorithmName.SHA256), proof);

        using (var missing = await ExecuteAsync("offline", null, expected: 1))
            Assert.Equal("admission_unavailable", missing.RootElement.GetProperty("reason").GetString());
        using (var wrongLeaf = await ExecuteAsync("wrong-leaf", enrollment with { LeafSha256 = new string('0', 64) }, expected: 1))
            Assert.Equal("refused", wrongLeaf.RootElement.GetProperty("status").GetString());
        Assert.Equal(0, Volatile.Read(ref calls));

        using (var unavailable = await ExecuteAsync("missing-body-limit", enrollment, expected: 1))
        {
            Assert.Equal("invalid_workload", unavailable.RootElement.GetProperty("reason").GetString());
            Assert.True(unavailable.RootElement.GetProperty("lease_released").GetBoolean());
            Assert.Empty(counts);
            Assert.Empty(originals);
        }
        lease = Guid.Empty;
        advertisedBodyLimit = writerBodyLimit;
        refuseFourthCount = true;
        using (var refused = await ExecuteAsync("fourth-count-refused", enrollment, expected: 1))
        {
            var failure = refused.RootElement.GetProperty("count_failure");
            Assert.Equal("measurement_evidence_unavailable", refused.RootElement.GetProperty("reason").GetString());
            Assert.True(refused.RootElement.GetProperty("lease_released").GetBoolean());
            Assert.Equal("writer_http_error", failure.GetProperty("reason").GetString());
            Assert.Equal(503, failure.GetProperty("http_status").GetInt32());
            Assert.Equal(4, failure.GetProperty("attempted").GetInt32());
            Assert.Equal(3, failure.GetProperty("confirmed").GetInt32());
            Assert.InRange(failure.GetProperty("body_bytes").GetInt32(), 1, writerBodyLimit);
            Assert.Equal(3, counts.Count);
            Assert.Empty(originals);
        }
        refuseFourthCount = false;
        lease = Guid.Empty;
        counts.Clear();
        capture.Counted.Clear();

        using var passed = await ExecuteAsync("enrolled", enrollment, expected: 0);
        Assert.Equal("passed", passed.RootElement.GetProperty("status").GetString());
        Assert.True(passed.RootElement.GetProperty("lease_released").GetBoolean());
        Assert.Equal(4, originals.Count);
        Assert.Equal(4, capture.Completed.Count);
        Assert.Equal(capture.Counted.Count, counts.Count);
        Assert.Equal(0, Volatile.Read(ref firstOversizeBody));
        Assert.All(counts.Values, count => Assert.InRange(count.Body.Length, 1, writerBodyLimit));
        Assert.All(passed.RootElement.GetProperty("samples").EnumerateArray(), row =>
            Assert.True(row.GetProperty("native").GetProperty("native_render_matches_count").GetBoolean()));

        lease = Guid.Empty;
        Volatile.Write(ref interrupt, true);
        var interrupted = Arguments("interrupted", capture.ExpectedRecipe);
        var settingsPath = await WriteEnrollmentAsync("interrupted", enrollment);
        await InterruptAsync([.. interrupted, "--admission", settingsPath]);

        async Task InterruptAsync(string[] args)
        {
            var executable = Environment.GetEnvironmentVariable("AIR_TUNING_NATIVE_CLI");
            var start = new ProcessStartInfo(executable ?? Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet")
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            if (executable is null) start.ArgumentList.Add(Path.Combine(AppContext.BaseDirectory, "air.dll"));
            foreach (var arg in args) start.ArgumentList.Add(arg);
            using var child = Process.Start(start) ?? throw new InvalidOperationException("Could not start the Tune process.");
            try
            {
                await entered.Task.WaitAsync(ct);
                using var signal = Process.Start(new ProcessStartInfo("kill")
                {
                    ArgumentList = { "-INT", child.Id.ToString(CultureInfo.InvariantCulture) },
                    UseShellExecute = false,
                }) ?? throw new InvalidOperationException("Could not interrupt the Tune process.");
                await signal.WaitForExitAsync(ct);
                Assert.Equal(0, signal.ExitCode);
                await Task.WhenAll(disconnected.Task, released.Task, child.WaitForExitAsync(ct)).WaitAsync(ct);
                Assert.Equal(1, child.ExitCode);
                using var artifact = JsonDocument.Parse(await File.ReadAllBytesAsync(FilePath("interrupted.json"), ct));
                Assert.NotEqual("passed", artifact.RootElement.GetProperty("status").GetString());
                Assert.True(artifact.RootElement.GetProperty("lease_released").GetBoolean());
                Assert.Equal(4, capture.Completed.Count);
            }
            finally
            {
                if (!child.HasExited)
                {
                    child.Kill(entireProcessTree: true);
                    using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(4));
                    await child.WaitForExitAsync(cleanup.Token);
                }
            }
        }

        async Task<string> WriteEnrollmentAsync(string name, TuneWriterEnrollment settings)
        {
            var path = FilePath(name + "-admission.json");
            await File.WriteAllBytesAsync(path, JsonSerializer.SerializeToUtf8Bytes(settings,
                TuneWriterEnrollmentJson.Default.TuneWriterEnrollment), ct);
            return path;
        }

        async Task<JsonDocument> ExecuteAsync(string name, TuneWriterEnrollment? settings, int expected)
        {
            var args = Arguments(name, capture.ExpectedRecipe);
            if (settings is not null)
            {
                args = [.. args, "--admission", await WriteEnrollmentAsync(name, settings)];
            }
            var result = await RunCliAsync("tune", args[1..], null, ct, start =>
            {
                if (Environment.GetEnvironmentVariable("AIR_TUNING_NATIVE_CLI") is not { } binary) return;
                start.FileName = binary;
                start.ArgumentList.RemoveAt(0);
            });
            Assert.True(expected == result.ExitCode, FormattableString.Invariant(
                $"Writer limit {writerBodyLimit}, first HTTP 413 body {Volatile.Read(ref firstOversizeBody)} bytes. {Encoding.UTF8.GetString(result.Stderr)}"));
            return JsonDocument.Parse(await File.ReadAllBytesAsync(FilePath(name + ".json"), ct));
        }

        async Task ServeAsync(HttpContext ctx)
        {
            Interlocked.Increment(ref calls);
            Assert.Equal(WriterTuningRequest.Path, ctx.Request.Path.Value);
            Assert.Equal("Bearer " + proof, ctx.Request.Headers.Authorization);
            var request = await BoundedJsonFrame.ReadAsync(ctx.Request.Body, TuningTransportJson.Default.WriterTuningRequest,
                RemoteManagerProtocol.MaximumMetadata, ctx.RequestAborted);
            Assert.True(request.IsValid());
            if (request.BodyLength > writerBodyLimit)
            {
                Interlocked.CompareExchange(ref firstOversizeBody, request.BodyLength, 0);
                ctx.Response.StatusCode = StatusCodes.Status413PayloadTooLarge;
                return;
            }
            var body = new byte[request.BodyLength];
            await ctx.Request.Body.ReadExactlyAsync(body, ctx.RequestAborted);
            Assert.Equal(0, await ctx.Request.Body.ReadAsync(new byte[1], ctx.RequestAborted));
            ManagerTuningReply reply;
            switch (request.Action)
            {
                case WriterTuningAction.Acquire:
                    Assert.Equal(Guid.Empty, lease);
                    lease = request.Lease;
                    Assert.NotNull(await capture.AcquireAsync(engine, request.Model, request.Profile,
                        request.RecipeSha256.ToLowerInvariant(), ct));
                    reply = new(TuningBrokerOutcome.Held, MaximumBodyBytes: advertisedBodyLimit);
                    break;

                case WriterTuningAction.Count:
                    Assert.Equal(lease, request.Lease);
                    Assert.Equal(512, TuningBrokerProtocol.ReadTextAllowance(body, request.Model));
                    if (refuseFourthCount && counts.Count == 3)
                    {
                        ctx.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
                        return;
                    }
                    var digest = TuningBrokerProtocol.Digest(body);
                    var prior = counts.GetValueOrDefault(digest);
                    if (prior.Receipt is null)
                    {
                        var result = await capture.CountAsync(body, ct);
                        prior = (body, new(digest, digest, result, 512, 32_768, 8));
                        counts.Add(digest, prior);
                    }
                    reply = new(TuningBrokerOutcome.Held, Count: prior.Receipt);
                    break;

                case WriterTuningAction.Start:
                    Assert.Equal(lease, request.Lease);
                    if (Volatile.Read(ref interrupt))
                    {
                        entered.TrySetResult();
                        try { await Task.Delay(Timeout.InfiniteTimeSpan, ctx.RequestAborted).WaitAsync(ct); }
                        catch (OperationCanceledException) when (ctx.RequestAborted.IsCancellationRequested)
                        {
                            disconnected.TrySetResult();
                        }
                        return;
                    }
                    var frozen = counts[TuningBrokerProtocol.Digest(body)];
                    var original = new TuningOriginal(request.Original!.Value, frozen.Receipt, TuningOriginalPhase.Retired, Use: Guid.NewGuid());
                    originals.Add(original.Request, original);
                    using (var response = await capture.StartAsync(original.Request, frozen.Body, ct))
                    {
                        ctx.Response.ContentType = response.Content.Headers.ContentType!.ToString();
                        await response.Content.CopyToAsync(ctx.Response.Body, ctx.RequestAborted);
                    }
                    return;

                case WriterTuningAction.Observe:
                    Assert.Equal(lease, request.Lease);
                    if (request.Original is { } missing && !originals.ContainsKey(missing))
                    {
                        reply = new(TuningBrokerOutcome.Held);
                        break;
                    }
                    var witness = Assert.IsType<TuneWitness>(await capture.ObserveAsync(request.Challenge, request.Original, ct));
                    var recorded = request.Original is { } id ? originals[id] : null;
                    var sample = witness.Sample is { } measured && recorded is { } joined
                        ? new TuningNativeMeasurement(measured.Request, joined.Use!.Value, joined.Count.BodySha256,
                            joined.Count.RenderedTokensSha256, true, true, 1, 0, measured.PromptTokens, measured.OutputAllowance,
                            measured.ReusedTokens, measured.ServedOutputTokens, measured.DecodeWorkTokens,
                            measured.PrefillMicroseconds, measured.DecodeMicroseconds, ContextReserve: 8) : null;
                    reply = new(TuningBrokerOutcome.Held, Observation: new(lease, Guid.NewGuid(),
                        new(request.Challenge, new string('A', 64), new string('B', 64), 0, 0, 32_768, 1, 1),
                        8, true, witness.Target, witness.Hardware, sample), Original: recorded);
                    break;

                case WriterTuningAction.Release:
                    Assert.Equal(lease, request.Lease);
                    Assert.True(await capture.ReleaseAsync(ct));
                    if (Volatile.Read(ref interrupt)) released.TrySetResult();
                    reply = new(TuningBrokerOutcome.Released);
                    break;

                default:
                    throw new InvalidOperationException("Unexpected tuning command.");
            }

            await BoundedJsonFrame.WriteAsync(ctx.Response.Body, reply, TuningTransportJson.Default.ManagerTuningReply,
                RemoteManagerProtocol.MaximumMetadata, ctx.RequestAborted);
        }
    }
}
