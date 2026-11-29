using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using Arboreal.InferenceRouter.Lifecycle;

namespace Arboreal.InferenceRouter.Tests;

public sealed class DockerResidentAdoptionTests
{
    [Theory]
    [InlineData("serve", "gpu", 0, true)]
    [InlineData("other", "gpu", 0, false)]
    [InlineData("serve", "cpu", 0, false)]
    [InlineData("serve", "gpu", 1024, false)]
    public void ComparesEffectiveContainerWithImageDefaultsAndLaunchOverrides(
        string command, string device, long memory, bool matches)
    {
        var plan = new DockerCreateRequest { Image = "pinned", Labels = new(StringComparer.Ordinal),
            Cmd = ["serve"], Env = ["DEVICE=gpu"] };
        using var image = JsonDocument.Parse("""{"Env":["BASE=1","DEVICE=cpu"],"Entrypoint":["/start"]}""");
        using var inspect = JsonDocument.Parse($$$$$"""
            {"Config":{"Image":"pinned","Labels":{},"Entrypoint":["/start"],"Cmd":["{{{{{command}}}}}"],"Env":["DEVICE={{{{{device}}}}}","BASE=1"]},
             "HostConfig":{"IpcMode":"private","ShmSize":67108864,"Memory":{{{{{memory}}}}},"MemorySwap":0,"NanoCpus":0,
             "RestartPolicy":{"Name":"no","MaximumRetryCount":0},"LogConfig":{"Type":"json-file","Config":{}}}}
            """);
        Assert.Equal(matches, DockerLifecycleProvider.MatchesResidentCreate(plan, inspect.RootElement, image.RootElement));
    }

    [Theory(Timeout = 20_000)]
    [InlineData("healthy", 0, true)]
    [InlineData("numeric", 0, true)]
    [InlineData("numeric-cold", 0, true)]
    [InlineData("numeric-drift", 0, false)]
    [InlineData("native-fit-warm", 0, true)]
    [InlineData("native-fit-cold", 0, false)]
    [InlineData("native-fit-drift", 0, false)]
    [InlineData("native-fit-loser", 0, true)]
    [InlineData("retained-exited", 1, true)]
    [InlineData("retained-created", 1, true)]
    [InlineData("settings", 1, true)]
    [InlineData("readiness", 1, true)]
    [InlineData("failed-start", 1, false)]
    [InlineData("failed-readiness", 1, false)]
    [InlineData("provider-timeout", 0, false)]
    [InlineData("preflight", 0, false)]
    [InlineData("foreign", 0, false)]
    [InlineData("expired", 0, false)]
    [InlineData("expired-preflight", 0, false)]
    [InlineData("changed-census", 0, false)]
    [InlineData("unstable", 0, false)]
    [InlineData("cancel", 0, false)]
    public async Task FirstRequestOwnsAtMostOneReplacement(string scenario, int expectedStops, bool completes)
    {
        const string model = "test-model";
        const string oldId = DockerLifecycleProviderTests.FullPeerId;
        var newId = new string('d', 64);
        var automatic = scenario.StartsWith("native-fit", StringComparison.Ordinal);
        var numeric = automatic || scenario.StartsWith("numeric", StringComparison.Ordinal);
        var profile = numeric ? new ServingProfile { Name = "wide", MaxContext = 98_304 } : null;
        var docker = DockerLifecycleProviderTests.Cfg(removeStopped: false, waitTimeoutMs: 2000);
        var definition = new EngineDefinition
        {
            Name = "strata", Lifecycle = EngineLifecycleKind.Docker, LifecycleOwner = EngineLifecycleOwner.Router,
            LifecycleGroup = "shared", Endpoint = new Uri(numeric ? "http://127.0.0.1:18021/v1" : "http://localhost:18021/v1"), Docker = docker,
            ModelsEndpoint = numeric ? "/v1/models" : "/models",
            MayaContextFit = numeric ? new(automatic ? MayaContextFit.NativeRenderer : MayaContextFit.Renderer,
                model, "fixture", NumericContextIngressTests.TemplateDigest, 8) : null,
            Health = numeric ? new HealthProbeDefinition { Path = "/props", ContextPath = "default_generation_settings.n_ctx" } : null,
            Catalog = new Dictionary<string, EngineModelDefinition>
            {
                [model] = new() { Name = model, ServingProfiles = profile is null ? [] : [profile] },
            },
        };
        using var request = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var backend = new FakeEngineHandler { LoadedModels = [model], NCtx = 4096,
            ModelsStatus = scenario == "readiness" ? 503 : 200 };
        var losingFit = scenario == "native-fit-loser";
        using var maya = new NumericContextIngressTests.MayaFixture { ResidentModel = model, HoldCountAt = losingFit ? 1 : null };
        using var fast = new NumericContextIngressTests.MayaFixture { ResidentModel = model, Window = 131_072, HoldCountAt = 1, NotReady = true };
        using var daemon = new FakeDockerDaemonHandler();
        using var provider = new DockerLifecycleProvider(docker, "strata", daemon, localManaged: true);
        var image = docker.ImageIdentity!;
        var plan = provider.BuildCreateRequest(new("strata", model, profile, definition.Catalog[model]), image);
        var config = JsonSerializer.SerializeToNode(plan, DockerJsonContext.Default.DockerCreateRequest)!.AsObject();
        var host = config["HostConfig"]!.DeepClone();
        config.Remove("HostConfig");
        host["IpcMode"] = "private";
        host["ShmSize"] = 67108864;
        host["NanoCpus"] = 0;
        host["Memory"] = 0;
        host["MemorySwap"] = 0;
        host["RestartPolicy"] = new JsonObject { ["Name"] = "no", ["MaximumRetryCount"] = 0 };
        host["LogConfig"] = new JsonObject { ["Type"] = "json-file", ["Config"] = new JsonObject() };
        if (scenario is "settings" or "failed-start" or "failed-readiness") config["Cmd"] = new JsonArray("stale");
        var current = oldId;
        var inspections = 0;
        var state = scenario switch { "numeric-cold" or "native-fit-cold" => "absent", "retained-exited" => "exited", "retained-created" => "created", _ => "running" };
        var creates = 0;
        var inventories = 0;
        var preflightCancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var transientPreflight = scenario == "preflight";
        daemon.Responder = path =>
        {
            if (path.EndsWith("/version", StringComparison.Ordinal)) return (HttpStatusCode.OK, """{"ApiVersion":"1.44"}""");
            if (path.Contains("/images/", StringComparison.Ordinal))
            {
                if (scenario == "provider-timeout") throw new TimeoutException("fixture daemon timeout");
                if (transientPreflight) return (HttpStatusCode.NotFound, "{}");
                var info = JsonNode.Parse(DockerLifecycleProviderTests.Inspect())!;
                info["Config"] = new JsonObject();
                return (HttpStatusCode.OK, info.ToJsonString());
            }
            if (path.Contains("/containers/json?", StringComparison.Ordinal))
            {
                if (state == "absent" || (scenario == "changed-census" && ++inventories == 1))
                    return (HttpStatusCode.OK, "[]");
                var entry = new JsonObject { ["Id"] = current, ["ImageID"] = image.Id, ["State"] = state,
                    ["Labels"] = config["Labels"]!.DeepClone() };
                return (HttpStatusCode.OK, new JsonArray(entry).ToJsonString());
            }
            if (path.EndsWith("/json", StringComparison.Ordinal))
            {
                Assert.EndsWith($"/{current}/json", path, StringComparison.Ordinal);
                if (state == "absent") return (HttpStatusCode.NotFound, "{}");
                var sample = JsonNode.Parse(DockerLifecycleProviderTests.NativeContainerInspect(current, model,
                    state: state, running: state == "running"))!;
                sample["Config"] = config.DeepClone();
                sample["HostConfig"] = host.DeepClone();
                if (scenario == "foreign") sample["Config"]!["Labels"]!["arboreal.router"] = "another-router";
                if (scenario == "unstable") sample["RestartCount"] = ++inspections;
                if (scenario is "numeric-drift" or "native-fit-drift" && !maya.CountBodies.IsEmpty) sample["RestartCount"] = 1;
                if (scenario == "cancel") request.Cancel();
                return (HttpStatusCode.OK, sample.ToJsonString());
            }
            if (path.Contains("/stop?", StringComparison.Ordinal))
            {
                Assert.Contains($"/containers/{current}/stop?", path, StringComparison.Ordinal);
                var status = state == "running" ? HttpStatusCode.NoContent : HttpStatusCode.NotModified;
                state = "exited";
                return (status, "");
            }
            if (path.Contains("/containers/create", StringComparison.Ordinal))
            {
                current = ++creates == 1 ? newId : new string('e', 64);
                state = "created";
                return (HttpStatusCode.Created, $$"""{"Id":"{{current}}"}""");
            }
            if (daemon.Requests[^1].StartsWith("DELETE ", StringComparison.Ordinal))
            {
                Assert.EndsWith($"/containers/{newId}", path, StringComparison.Ordinal);
                Assert.Equal("created", state);
                state = "absent";
                return (HttpStatusCode.NoContent, "");
            }
            if (path.EndsWith("/start", StringComparison.Ordinal))
            {
                Assert.EndsWith($"/containers/{current}/start", path, StringComparison.Ordinal);
                if (scenario == "failed-start" && creates == 1) return (HttpStatusCode.Conflict, "");
                state = "running";
                backend.ModelsStatus = scenario == "failed-readiness" ? 503 : 200;
                return (HttpStatusCode.NoContent, "");
            }
            return (HttpStatusCode.NotFound, "{}");
        };
        var engines = new Dictionary<string, EngineDefinition> { ["strata"] = definition };
        if (losingFit)
            engines.Add("fast", new EngineDefinition
            {
                Name = "fast", Endpoint = new Uri("http://127.0.0.1:9/v1"),
                Catalog = definition.Catalog, Health = definition.Health, ModelsEndpoint = definition.ModelsEndpoint,
                MayaContextFit = definition.MayaContextFit,
            });
        var settings = new RouterConfig { AutoSwitch = true, Engines = engines,
            HttpHandlerFactory = def => def.Name == "fast" ? fast : numeric ? maya : backend };
        if (scenario is "expired" or "expired-preflight")
        {
            settings.Scheduler.SwitchWaitTimeoutMs = 200;
            daemon.AsyncResponder = async (path, token) =>
            {
                if (scenario == "expired-preflight" && path.EndsWith("/version", StringComparison.Ordinal))
                {
                    try { await Task.Delay(Timeout.InfiniteTimeSpan, token); }
                    finally { if (token.IsCancellationRequested) preflightCancelled.TrySetResult(); }
                }
                if (path.EndsWith($"/{oldId}/json", StringComparison.Ordinal))
                    await Task.Delay(TimeSpan.FromSeconds(1), token);
                return daemon.Responder(path);
            };
        }
        await using var router = new RouterCore(settings, scheduler: null, events: null, clock: TimeProvider.System,
            lifecycleFactory: def => def.Name == "strata" ? provider : null!);
        var engine = router.Engines["strata"];
        Assert.True(await engine.ProbeHealthOnceAsync(request.Token));
        Assert.True(await engine.ProbeHealthOnceAsync(request.Token));
        Assert.Empty(backend.SeenRoutes);
        router.Start();
        if (losingFit)
        {
            var initial = await Enqueue(prime: true);
            await initial.CompletionTask.WaitAsync(request.Token);
            fast.NotReady = false;
            Assert.True(await router.Engines["fast"].ProbeHealthOnceAsync(request.Token));
            var original = await Enqueue();
            await maya.CountEntered.Task.WaitAsync(request.Token);
            await fast.CountEntered.Task.WaitAsync(request.Token);
            var local = router.Engines["strata"];
            var group = router.LocalGroup("strata")!;
            var ticket = new RouterTicket("drain", "other", model, DateTimeOffset.UtcNow);
            var drain = new QueuedRequest
            {
                Ticket = ticket, Thread = new RouterThread("other", ThreadPriority.Normal(), 1, null),
                Request = new InferenceRequest { Model = model, Body = ReadOnlyMemory<byte>.Empty, Options = new() },
                PriorityNode = new(ticket, ThreadPriority.Normal(), 1), EnqueuedSeq = 1, PromptChars = 0,
            };
            Assert.Equal(LocalLifecycleGroup.Availability.Draining, group.Probe(drain, local, null, switchRequired: true));
            Assert.True(group.TryStartDrain(drain, local, null, switchRequired: true, group.Revision));
            fast.ReleaseCount.TrySetResult();
            await original.CompletionTask.WaitAsync(request.Token);
            Assert.Equal("fast", original.Engine);
            await maya.CountCancelled.Task.WaitAsync(TimeSpan.FromSeconds(2), request.Token);
            await EventuallyAsync(() => group.IsIdle, TimeSpan.FromSeconds(2), request.Token);
            Assert.Equal(LocalLifecycleGroup.Availability.Cold, group.Probe(drain, local, null, switchRequired: true));
            var lease = Assert.IsType<LocalLifecycleGroup.Lease>(group.TryReserve(drain, local, null, switchRequired: true,
                default, group.Revision));
            Assert.True(lease.Cold);
            lease.Release();
            Assert.Single(maya.InferenceBodies); // The priming inference was the only application POST here.
            Assert.Single(fast.InferenceBodies);
            Assert.Equal(2, fast.CountBodies.Count);
            Assert.DoesNotContain(daemon.Requests, path => !path.StartsWith("GET", StringComparison.Ordinal));
            return;
        }
        if (scenario is "native-fit-warm" or "native-fit-drift")
        {
            var initial = await Enqueue(prime: true);
            await initial.CompletionTask.WaitAsync(request.Token);
            Assert.Single(maya.InferenceBodies);
            maya.InferenceBodies.Clear();
        }
        var first = await Enqueue();
        if (completes)
        {
            var second = await Enqueue();
            await Task.WhenAll(first.CompletionTask, second.CompletionTask).WaitAsync(request.Token);
            if (numeric)
            {
                Assert.Equal(2, maya.InferenceBodies.Count);
                Assert.Equal(automatic ? 4 : 2, maya.CountBodies.Count);
                if (automatic)
                {
                    Assert.Equal(2, maya.NativePlans.Count);
                    Assert.All(maya.CountBodies, body => Assert.Equal(maya.InferenceBodies.First(), body));
                }
                else Assert.Equal(maya.CountBodies.ToArray(), maya.InferenceBodies.ToArray());
                Assert.Equal(98_304L, router.TryGetTicket(first.Id)?.AllocatedContext);
            }
            else Assert.Equal(2, backend.CompletionCalls);
        }
        else
        {
            var failure = await Assert.ThrowsAsync<RouterRequestException>(() => first.CompletionTask.WaitAsync(TimeSpan.FromSeconds(8)));
            Assert.Equal(0, backend.CompletionCalls);
            if (numeric)
            {
                Assert.Equal("context_fit_unavailable", first.ErrorCode);
                Assert.Equal(scenario == "native-fit-cold" ? 0 : 1, maya.CountBodies.Count);
                Assert.Empty(maya.InferenceBodies);
            }
            if (scenario is "failed-start" or "preflight")
            {
                transientPreflight = false;
                config["Cmd"] = JsonSerializer.SerializeToNode(plan, DockerJsonContext.Default.DockerCreateRequest)!["Cmd"]!.DeepClone();
                var successor = await Enqueue();
                await successor.CompletionTask.WaitAsync(request.Token);
                Assert.Equal(1, backend.CompletionCalls);
            }
            if (scenario == "expired-preflight") await preflightCancelled.Task.WaitAsync(request.Token);
            if (scenario == "provider-timeout") Assert.Contains("launch_failed", failure.Message, StringComparison.Ordinal);
            if (scenario is "provider-timeout" or "expired") Assert.DoesNotContain("still running", failure.Message, StringComparison.Ordinal);
            if (scenario is "expired" or "preflight" or "provider-timeout") Assert.Equal("switch_failed", first.ErrorCode);
        }
        Assert.Equal(expectedStops, daemon.Requests.Count(path => path.StartsWith("POST", StringComparison.Ordinal) &&
            path.Contains($"/{oldId}/stop?", StringComparison.Ordinal)));
        Assert.Equal(expectedStops * 3 + (scenario == "failed-start" ? 3 : scenario == "numeric-cold" ? 2 : 0), daemon.Requests.Count(path => !path.StartsWith("GET", StringComparison.Ordinal)));

        async Task<RouterTicket> Enqueue(bool prime = false) => await router.EnqueueAsync("client", new InferenceRequest
        {
            Model = model,
            Body = numeric
                ? """{"model":"test-model","messages":[{"role":"user","content":"hello"}],"max_tokens":1,"reasoning_effort":"none"}"""u8.ToArray()
                : """{"model":"test-model","messages":[{"role":"user","content":"hello"}]}"""u8.ToArray(),
            Options = new() { NumericContextMinimum = numeric && !automatic ? 65_536 : null,
                AutomaticContextFit = automatic && !prime, RequiredContext = prime ? 65_536 : null },
        }, request.Token);
    }

    private static async Task EventuallyAsync(Func<bool> condition, TimeSpan timeout, CancellationToken ct)
    {
        using var bound = CancellationTokenSource.CreateLinkedTokenSource(ct);
        bound.CancelAfter(timeout);
        while (!condition()) await Task.Delay(10, bound.Token);
    }
}
