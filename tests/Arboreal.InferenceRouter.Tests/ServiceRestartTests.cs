using System.Net;
using System.Text;
using System.Text.Json;
using Arboreal.InferenceRouter.Cli;
using Arboreal.InferenceRouter.Lifecycle;
using Arboreal.InferenceRouter.Server;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Arboreal.InferenceRouter.Tests;

public sealed class ServiceRestartTests : IDisposable
{
    private const string Model = "test-model";
    private const string Chat = "/v1/chat/completions";
    private const string Configuration = """
        default_model = "test-model"

        [scheduler]
        max_inflight_per_engine = 1

        [engine.fake]
        kind = "openai-compatible"
        endpoint = "http://127.0.0.1:9/v1"

        [engine.fake.catalog."test-model"]
        """;

    private readonly DirectoryInfo _dir = Directory.CreateTempSubdirectory("air-restart-");
    private string ConfigurationPath => Path.Join(_dir.FullName, "router.toml");

    [Theory(Timeout = 20_000)]
    [InlineData(true)]
    [InlineData(false)]
    public async Task DrainPreservesQueueStreamResponseAndPhysicalUseUntilReplacementReady(bool validatedConfiguration)
    {
        if (!OperatingSystem.IsLinux()) return;
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = limit.Token;
        using var fake = new FakeEngineHandler { HoldCompletions = true };
        var deliveryHeld = ConfigReloadWireTests.Gate();
        var releaseDelivery = ConfigReloadWireTests.Gate();
        await using var app = await StartAsync(fake, ct, beforeStart: server => server.Use(async (HttpContext context, RequestDelegate next) =>
        {
            await next(context);
            if (context.Request.Headers.ContainsKey("X-Hold-Finish"))
                context.Response.OnCompleted(async () =>
                {
                    deliveryHeld.TrySetResult();
                    await releaseDelivery.Task.WaitAsync(ct);
                });
        }));
        var router = app.Services.GetRequiredService<RouterCore>();
        var engine = router.Engines["fake"];
        var current = Ready();
        var successor = Ready();
        var inactive = new AirServiceRestart.ServiceState("", "inactive", "dead", "notify", "success");
        var inactiveObserved = ConfigReloadWireTests.Gate();
        var nextReady = ConfigReloadWireTests.Gate();
        using var output = new StringWriter();
        using var errors = new StringWriter();
        var original = ServerApp.BackgroundConfiguration.Read(ConfigurationPath);
        using var control = new AirServiceRestart.Listener(Socket(current));
        var listening = control.RunAsync(router, app.Lifetime, original.Fingerprint,
            () => ServerApp.BackgroundConfiguration.Read(ConfigurationPath).Fingerprint);
        var stopped = app.WaitForShutdownAsync(ct);
        Task<AirServiceRestart.ServiceState> ReadService(CancellationToken _)
        {
            if (nextReady.Task.IsCompleted) return Task.FromResult(successor);
            if (!stopped.IsCompletedSuccessfully) return Task.FromResult(current);
            inactiveObserved.TrySetResult();
            return Task.FromResult(inactive);
        }

        using var http = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
        using var observer = await http.GetAsync("/admin/events?ticket=quiet", HttpCompletionOption.ResponseHeadersRead, ct);
        using var firstBody = PostMessage("first", stream: true);
        firstBody.Headers.Add("X-Hold-Finish", "1");
        using var first = await http.SendAsync(firstBody, HttpCompletionOption.ResponseHeadersRead, ct);
        using var queuedBody = PostMessage("second", stream: false);
        var queued = http.SendAsync(queuedBody, ct);
        var queuedReached = false;
        try
        {
            await ConfigReloadWireTests.WaitUntilAsync(() => fake.CompletionCalls == 1 &&
                router.Events.Replay(0).Count(evt => evt.Kind == "request.enqueued") == 2, ct);
            Assert.True(engine.TryBeginForward(ct, named: true));
            var reserved = router.AcceptEngineAdmin("fake");
            Assert.Same(engine, reserved);
            try
            {
                var restart = AirServiceRestart.RestartAsync(_dir.FullName, ReadService, output, errors, ct);
                await ConfigReloadWireTests.WaitUntilAsync(() => router.ServiceDraining, ct);
                using var overlapping = new StringWriter();
                Assert.Equal(1, await AirServiceRestart.RestartAsync(_dir.FullName, _ => Task.FromResult(current),
                    TextWriter.Null, overlapping, ct));
                Assert.Contains("already draining", overlapping.ToString(), StringComparison.Ordinal);
                using var lateBody = PostMessage("late", stream: true);
                using var late = await http.SendAsync(lateBody, ct);
                await AssertDrainingAsync(late, ct);
                using var switchBody = new StringContent("""{"engine":"fake","model":"test-model"}""", Encoding.UTF8, "application/json");
                using var lateSwitch = await http.PostAsync("/admin/switch", switchBody, ct);
                await AssertDrainingAsync(lateSwitch, ct);
                Assert.False(restart.IsCompleted);

                fake.ReleaseGate();
                using var second = await queued;
                queuedReached = true;
                second.EnsureSuccessStatusCode();
                Assert.Contains("pong", await second.Content.ReadAsStringAsync(ct), StringComparison.Ordinal);
                Assert.Contains("data: [DONE]", await first.Content.ReadAsStringAsync(ct), StringComparison.Ordinal);
                await deliveryHeld.Task.WaitAsync(ct);
                Assert.Equal(["first", "second"], fake.ExecutionOrder);
                Assert.False(app.Lifetime.ApplicationStopping.IsCancellationRequested);
                router.ReleaseEngineAdmin(reserved!);
                reserved = null;
                engine.EndForward(named: true);
                Assert.False(app.Lifetime.ApplicationStopping.IsCancellationRequested);
                releaseDelivery.TrySetResult();

                await listening.WaitAsync(ct);
                await stopped.WaitAsync(ct);
                await inactiveObserved.Task.WaitAsync(ct);
                Assert.True(control.RestartCommitted);
                Assert.False(restart.IsCompleted);
                Assert.Empty(await observer.Content.ReadAsStringAsync(ct));

                if (!validatedConfiguration) await File.AppendAllTextAsync(ConfigurationPath, "\n# changed after commit", ct);
                var replacementConfig = ServerApp.BackgroundConfiguration.Read(ConfigurationPath);
                await using var replacement = await StartAsync(fake, ct, writeConfiguration: false);
                using var newControl = new AirServiceRestart.Listener(Socket(successor));
                var replacementLoop = newControl.RunAsync(replacement.Services.GetRequiredService<RouterCore>(),
                    replacement.Lifetime, replacementConfig.Fingerprint, () => replacementConfig.Fingerprint);
                try
                {
                    nextReady.TrySetResult();
                    Assert.Equal(validatedConfiguration ? 0 : 1, await restart);
                    if (validatedConfiguration)
                    {
                        Assert.Contains("AIR restarted and is ready.", output.ToString(), StringComparison.Ordinal);
                        Assert.Empty(errors.ToString());
                    }
                    else
                    {
                        Assert.DoesNotContain("AIR restarted and is ready.", output.ToString(), StringComparison.Ordinal);
                        Assert.Contains("different configuration", errors.ToString(), StringComparison.Ordinal);
                    }
                }
                finally
                {
                    replacement.Lifetime.StopApplication();
                    await replacementLoop.WaitAsync(ct);
                }
            }
            finally
            {
                if (reserved is not null)
                {
                    router.ReleaseEngineAdmin(reserved);
                    engine.EndForward(named: true);
                }
            }
        }
        finally
        {
            releaseDelivery.TrySetResult();
            fake.ReleaseGate();
            if (!queuedReached)
            {
                using var second = await queued;
            }
            app.Lifetime.StopApplication();
            await listening.WaitAsync(ct);
        }
    }

    [Fact(Timeout = 20_000)]
    public async Task CancellationInvalidConfigAndOlderInvocationLeaveServiceOpen()
    {
        if (!OperatingSystem.IsLinux()) return;
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = limit.Token;
        using var fake = new FakeEngineHandler();
        await using var app = await StartAsync(fake, ct);
        var router = app.Services.GetRequiredService<RouterCore>();
        var current = Ready();
        using var older = new StringWriter();
        Task<AirServiceRestart.ServiceState> Read(CancellationToken _) => Task.FromResult(current);
        Assert.Equal(1, await AirServiceRestart.RestartAsync(_dir.FullName, Read, TextWriter.Null, older, ct));
        Assert.Contains("older service", older.ToString(), StringComparison.Ordinal);
        Assert.False(router.ServiceDraining);

        using var control = new AirServiceRestart.Listener(Socket(current));
        var original = ServerApp.BackgroundConfiguration.Read(ConfigurationPath);
        var listening = control.RunAsync(router, app.Lifetime, original.Fingerprint,
            () => ServerApp.BackgroundConfiguration.Read(ConfigurationPath).Fingerprint);
        try
        {
            Assert.True(router.TryTrackServiceResponse());
            using var interest = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var restart = AirServiceRestart.RestartAsync(_dir.FullName, Read, TextWriter.Null, TextWriter.Null, interest.Token);
            try
            {
                await ConfigReloadWireTests.WaitUntilAsync(() => router.ServiceDraining, ct);
                await interest.CancelAsync();
                Assert.Equal(130, await restart);
                await ConfigReloadWireTests.WaitUntilAsync(() => !router.ServiceDraining, ct);
            }
            finally { router.ReleaseServiceResponse(); }
            Assert.False(control.RestartCommitted);

            await File.WriteAllTextAsync(ConfigurationPath, "[ malformed", ct);
            using var invalid = new StringWriter();
            Assert.Equal(1, await AirServiceRestart.RestartAsync(_dir.FullName, Read, TextWriter.Null, invalid, ct));
            Assert.Contains("could not validate", invalid.ToString(), StringComparison.Ordinal);
            Assert.False(router.ServiceDraining);
            Assert.False(app.Lifetime.ApplicationStopping.IsCancellationRequested);

            using var http = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
            using var admitted = PostMessage("after-abort", stream: false);
            using var response = await http.SendAsync(admitted, ct);
            response.EnsureSuccessStatusCode();
            Assert.Equal(1, fake.CompletionCalls);
        }
        finally
        {
            app.Lifetime.StopApplication();
            await listening.WaitAsync(ct);
        }
    }

    [Fact(Timeout = 20_000)]
    public async Task AcceptedModelSwitchSettlesBeforeReportingReplacementFailure()
    {
        if (!OperatingSystem.IsLinux()) return;
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = limit.Token;
        using var fake = new FakeEngineHandler { LoadedModels = [Model] };
        var launch = new HeldLaunch(fake);
        var managed = Configuration + "\n" + """
            [engine.fake.catalog."next-model".select]
            exec = "fixture-only"
            """;
        await File.WriteAllTextAsync(ConfigurationPath, managed, ct);
        await using var app = await StartAsync(fake, ct, writeConfiguration: false, lifecycle: launch);
        var router = app.Services.GetRequiredService<RouterCore>();
        var current = Ready();
        var failed = new AirServiceRestart.ServiceState("", "failed", "failed", "notify", "exit-code");
        var original = ServerApp.BackgroundConfiguration.Read(ConfigurationPath);
        using var control = new AirServiceRestart.Listener(Socket(current));
        var listening = control.RunAsync(router, app.Lifetime, original.Fingerprint, () => original.Fingerprint);
        try
        {
            using var http = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
            using var switchBody = new StringContent("""{"engine":"fake","model":"next-model"}""", Encoding.UTF8, "application/json");
            using var accepted = await http.PostAsync("/admin/switch", switchBody, ct);
            Assert.Equal(HttpStatusCode.Accepted, accepted.StatusCode);
            await launch.Entered.Task.WaitAsync(ct);
            Assert.Equal("next-model", router.Engines["fake"].SwitchingToward);
            using var failure = new StringWriter();
            var restart = AirServiceRestart.RestartAsync(_dir.FullName, _ => Task.FromResult(
                app.Lifetime.ApplicationStopping.IsCancellationRequested ? failed : current),
                TextWriter.Null, failure, ct);
            await ConfigReloadWireTests.WaitUntilAsync(() => router.ServiceDraining, ct);
            Assert.False(app.Lifetime.ApplicationStopping.IsCancellationRequested);
            launch.Release.TrySetResult();
            await listening.WaitAsync(ct);
            Assert.True(control.RestartCommitted);
            Assert.Contains(router.Events.Replay(0), evt => evt.Kind == "engine.switch_completed" && evt.Model == "next-model");
            Assert.Equal(1, await restart);
            Assert.Contains("failed to become ready", failure.ToString(), StringComparison.Ordinal);
        }
        finally
        {
            launch.Release.TrySetResult();
            app.Lifetime.StopApplication();
            await listening.WaitAsync(ct);
        }
    }

    private sealed class HeldLaunch(FakeEngineHandler models) : IEngineLifecycleProvider
    {
        internal TaskCompletionSource Entered { get; } = ConfigReloadWireTests.Gate();
        internal TaskCompletionSource Release { get; } = ConfigReloadWireTests.Gate();

        public string Kind => DelegatedExecProvider.ProviderKind;

        public ValueTask<LifecycleResult> PreflightAsync(LifecycleTarget target, CancellationToken ct) =>
            ValueTask.FromResult(LifecycleResult.Ok());

        public ValueTask<IReadOnlyList<EnginePeer>> OwnedPeersAsync(LifecycleTarget target, CancellationToken ct) =>
            ValueTask.FromResult<IReadOnlyList<EnginePeer>>([]);

        public ValueTask<LifecycleResult> StopAsync(LifecycleTarget target, IReadOnlyList<EnginePeer> peers, CancellationToken ct) =>
            ValueTask.FromResult(LifecycleResult.Ok());

        public async ValueTask<LifecycleResult> LaunchAsync(LifecycleTarget target, CancellationToken ct)
        {
            Entered.TrySetResult();
            await Release.Task.WaitAsync(ct);
            models.LoadedModels = [target.Model];
            return LifecycleResult.Ok();
        }

        public ReadinessPolicy Readiness(LifecycleTarget target) => new(false, TimeSpan.FromSeconds(5));
    }

    private async Task<WebApplication> StartAsync(FakeEngineHandler fake, CancellationToken ct,
        Action<WebApplication>? beforeStart = null, bool writeConfiguration = true, IEngineLifecycleProvider? lifecycle = null)
    {
        if (writeConfiguration) await File.WriteAllTextAsync(ConfigurationPath, Configuration, ct);
        var app = ServerApp.Build(["--urls=http://127.0.0.1:0"], ConfigurationPath, null, TimeProvider.System,
            lifecycleFactory: lifecycle is null ? null : _ => lifecycle, httpHandlerFactoryForTests: _ => fake,
            background: ServerApp.BackgroundConfiguration.Read(ConfigurationPath));
        try
        {
            beforeStart?.Invoke(app);
            await app.StartAsync(ct);
            var engine = app.Services.GetRequiredService<RouterCore>().Engines["fake"];
            await ConfigReloadWireTests.WaitUntilAsync(() => engine.Healthy, ct);
            return app;
        }
        catch
        {
            await app.DisposeAsync();
            throw;
        }
    }

    private static AirServiceRestart.ServiceState Ready() => new(Guid.NewGuid().ToString("N"), "active", "running", "notify", "success");

    private string Socket(AirServiceRestart.ServiceState state) => AirServiceRestart.SocketPath(_dir.FullName, state.Invocation);

    private static HttpRequestMessage PostMessage(string tag, bool stream) => new(HttpMethod.Post, Chat)
    {
        Content = new StringContent(
            $$"""{"model":"{{Model}}","stream":{{(stream ? "true" : "false")}},"messages":[{"role":"user","content":"{{tag}}"}]}""",
            Encoding.UTF8, "application/json"),
    };

    private static async Task AssertDrainingAsync(HttpResponseMessage response, CancellationToken ct)
    {
        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.Equal(TimeSpan.FromSeconds(1), response.Headers.RetryAfter?.Delta);
        Assert.False(response.Headers.Contains("X-Inference-Ticket"));
        using var body = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(ct));
        Assert.Equal("service_draining", body.RootElement.GetProperty("error").GetProperty("code").GetString());
    }

    public void Dispose() => _dir.Delete(recursive: true);
}
