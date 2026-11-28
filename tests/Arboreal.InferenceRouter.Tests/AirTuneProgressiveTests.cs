using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using Arboreal.InferenceRouter.Cli;
using CliProgram = Arboreal.InferenceRouter.Cli.Program;

namespace Arboreal.InferenceRouter.Tests;

public sealed class AirTuneProgressiveTests : IDisposable
{
    private const string Seed = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";
    private const string Model = "illustrative-model";
    private static readonly string s_baseline = Path.Combine(AppContext.BaseDirectory, "AirTuneFixtures", "baseline.json");
    private static readonly Recipe[] s_recipes =
    [
        new("base-a", 65_536, 4, '1'),
        new("base-b", 65_536, 4, '2'),
        new("wide", 131_072, 4, '3'),
        new("narrow", 131_072, 2, '4'),
        new("long", 262_144, 1, '5'),
    ];
    private readonly DirectoryInfo _output = Directory.CreateTempSubdirectory("air-tune-progressive-");

    [Theory(Timeout = 30_000)]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ConfiguredContextsOutsideTheLadderStayVisibleWithoutInterruptingTheGrid(bool enrolled)
    {
        if (!OperatingSystem.IsLinux()) return;
        var odd = new Recipe("72k", 73_728, 4, '6');
        var rounded = new Recipe("256k-decimal", 256_000, 2, '7');
        Recipe[] recipes = [s_recipes[0], odd, s_recipes[3], rounded, s_recipes[4]];
        var fixture = new Capture(recipes);
        var host = enrolled ? recipes : [s_recipes[0], s_recipes[3], s_recipes[4]];
        var (exit, evidence) = await RunAsync("grid", fixture, false, hostRecipes: host);
        using (evidence)
        {
            Assert.Equal(0, exit);
            var root = evidence.RootElement;
            var tiers = root.GetProperty("tiers").EnumerateArray().ToArray();
            Assert.Equal([65_536, 73_728, 98_304, 131_072, 200_704, 256_000, 262_144, 524_288, 786_432, 1_048_576],
                tiers.Select(tier => tier.GetProperty("nominal_context").GetInt64()));
            AssertOffLadder(tiers[1], odd, enrolled);
            AssertOffLadder(tiers[5], rounded, enrolled);
            Assert.Equal(2, tiers[3].GetProperty("incoming_cap").GetInt32());
            Assert.Equal(1, tiers[6].GetProperty("incoming_cap").GetInt32());
            Assert.Equal("base-a", Text(root.GetProperty("recommendation"), "profile"));
        }
        Assert.Equal(["base-a", "narrow", "long"], fixture.Acquisitions.ToArray());
        Assert.Equal(fixture.Acquisitions.ToArray(), fixture.Releases.ToArray());
    }

    [Fact(Timeout = 30_000)]
    public async Task OnlyOffLadderEnrollmentSavesAnUnsupportedRecordWithoutAcquisition()
    {
        if (!OperatingSystem.IsLinux()) return;
        var odd = new Recipe("72k", 73_728, 4, '6');
        var fixture = new Capture([odd]);
        var (exit, evidence) = await RunAsync("grid", fixture, true);
        using (evidence)
        {
            Assert.Equal(1, exit);
            Assert.Equal("no_supported_recipe", Text(evidence.RootElement, "reason"));
            var tier = Assert.Single(evidence.RootElement.GetProperty("tiers").EnumerateArray(),
                row => row.GetProperty("nominal_context").GetInt32() == odd.Context);
            AssertOffLadder(tier, odd, true);
        }
        Assert.Empty(fixture.Acquisitions);
        Assert.Empty(fixture.Starts);
    }

    [Theory(Timeout = 30_000)]
    [InlineData("unknown", '6')]
    [InlineData("base-a", 'z')]
    public async Task AnUnknownProfileOrMalformedDigestStillRefusesTheRun(string profile, char digest)
    {
        if (!OperatingSystem.IsLinux()) return;
        var fixture = new Capture([s_recipes[0]]);
        var args = Arguments("grid", fixture.Recipes, false, 12, hostRecipes: [new(profile, 65_536, 4, digest)]);
        Assert.Equal(1, await CliProgram.RunAsync(args, fixture, fixture.Clock));
        Assert.False(File.Exists(PathOf("grid.json")));
        Assert.Empty(fixture.Acquisitions);
        Assert.Empty(fixture.Starts);
    }

    [Theory(Timeout = 30_000)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CliMatchesWorkRanksThreeWavesAndPropagatesTheWinningOccupancy(bool exhaustive)
    {
        if (!OperatingSystem.IsLinux()) return;
        var fixture = new Capture(s_recipes);
        var (exit, evidence) = await RunAsync("grid", fixture, exhaustive);
        using (evidence)
        {
            Assert.Equal(0, exit);
            var root = evidence.RootElement;
            Assert.Equal("air_tune_progressive_run", Text(root, "kind"));
            Assert.Equal(1, root.GetProperty("schema_version").GetInt32());
            Assert.Equal("passed", Text(root, "status"));
            Assert.Equal(exhaustive, root.GetProperty("exhaustive").GetBoolean());
            Assert.Equal("untested", Text(root, "long_decode"));
            Assert.Equal("untested", Text(root, "singleton_262144_ttft"));
            Assert.Equal("separate_singleton_run", Text(root, "near_window_stress"));
            Assert.Null(TuneRunEvidence.ReadSummary(File.ReadAllBytes(PathOf("grid.json"))));
            var tiers = root.GetProperty("tiers").EnumerateArray().ToArray();
            Assert.Equal([65_536, 98_304, 131_072, 200_704, 262_144, 524_288, 786_432, 1_048_576],
                tiers.Select(row => row.GetProperty("nominal_context").GetInt64()));
            Assert.Equal("unsupported", Text(tiers[1], "status"));
            Assert.Equal("unsupported", Text(tiers[3], "status"));
            Assert.Equal(JsonValueKind.Null, tiers[1].GetProperty("incoming_cap").ValueKind);
            var first = tiers[0].GetProperty("winner");
            Assert.Equal("base-a", Text(first, "profile"));
            Assert.Equal(2, first.GetProperty("occupancy").GetInt32());
            Assert.Equal(4, first.GetProperty("physical_lanes").GetInt32());
            Assert.Equal(32, first.GetProperty("median_output_tokens_per_second").GetDecimal());
            Assert.Equal(TimeSpan.FromSeconds(64).Ticks, first.GetProperty("p95_ttft_ticks").GetInt64());
            Assert.Equal("base-a", Text(root.GetProperty("recommendation"), "profile"));
            var points = tiers[0].GetProperty("recipes")[0].GetProperty("points");
            Assert.Equal("passed", Text(points[0], "status"));
            Assert.Equal("service_floor_missed", Text(points[0], "reason"));
            Assert.False(points[0].GetProperty("eligible").GetBoolean());
            Assert.Equal(10, points[0].GetProperty("median_output_tokens_per_second").GetDecimal());
            Assert.Equal("passed", Text(points[3], "status"));
            Assert.Equal([16m, 32m, 64m], points[1].GetProperty("waves").EnumerateArray()
                .Select(wave => wave.GetProperty("output_tokens_per_second").GetDecimal()));
            var firstWave = points[1].GetProperty("waves")[0];
            Assert.Equal(2, firstWave.GetProperty("overlapped_requests").GetArrayLength());
            Assert.Equal(TimeSpan.FromSeconds(64).Ticks, firstWave.GetProperty("first_dispatch_to_last_terminal_ticks").GetInt64());
            Assert.Equal(71, firstWave.GetProperty("resources").GetProperty("disk_read_bytes").GetInt64());
            Assert.Equal(3, firstWave.GetProperty("resources").GetProperty("page_faults").GetInt64());
            Assert.Equal(JsonValueKind.Null, firstWave.GetProperty("resources").GetProperty("peak_gpu_memory_bytes").ValueKind);
            Assert.Equal("cold", Text(tiers[0].GetProperty("recipes")[0].GetProperty("warmup"), "cache_condition"));

            Assert.Equal(exhaustive ? 4 : 2, tiers[2].GetProperty("incoming_cap").GetInt32());
            var wider = tiers[2].GetProperty("recipes")[0];
            Assert.Equal(exhaustive ? "passed" : "untested", Text(wider, "status"));
            if (!exhaustive) Assert.Equal("physical_lanes_above_cap", Text(wider, "reason"));
            Assert.Equal(exhaustive ? 4 : 1, tiers[4].GetProperty("incoming_cap").GetInt32());
        }
        Assert.Equal(exhaustive ? ["base-a", "base-b", "wide", "narrow", "long"] : ["base-a", "base-b", "narrow", "long"],
            fixture.Releases.ToArray());
        var starts = fixture.Starts.ToArray();
        var left = starts.Where(row => row.Profile == "base-a").OrderBy(static row => row.Nonce).ToArray();
        var right = starts.Where(row => row.Profile == "base-b").OrderBy(static row => row.Nonce).ToArray();
        Assert.Equal(31, left.Length);
        Assert.Equal(left.Select(static row => row.Digest), right.Select(static row => row.Digest));
        var common = starts.Where(row => row.Profile == "narrow").OrderBy(static row => row.Nonce).ToArray();
        Assert.Equal(left.Where(static row => row.Occupancy <= 2).Select(static row => row.Digest), common.Select(static row => row.Digest));
        Assert.False(fixture.Held);
    }

    [Theory(Timeout = 30_000)]
    [InlineData("unequal_count", "matched_work_unverified", true, 0)]
    [InlineData("mutated_count", "matched_work_unverified", true, 0)]
    [InlineData("no_output_room", "matched_work_unverified", true, 0)]
    [InlineData("bad_context", "preflight_refusal", true, 0)]
    [InlineData("policy_drift", "matched_environment_changed", true, 0)]
    [InlineData("host_drift", "matched_environment_changed", true, 0)]
    [InlineData("bad_overlap", "owned_overlap_unproved", true, 6)]
    [InlineData("missing_native", "native_evidence_unavailable", true, 1)]
    [InlineData("hardware_drift", "resident_hardware_changed", true, 1)]
    [InlineData("generation_drift", "settlement_unproved", false, 1)]
    [InlineData("held_release", "admission_release_unproved", false, 10)]
    public async Task AdverseLaterRecipePreservesReleasedLowerTierWithoutPromotingTheSearch(string mode,
        string reason, bool released, int expectedStarts)
    {
        if (!OperatingSystem.IsLinux()) return;
        Recipe[] recipes = [s_recipes[0], s_recipes[3], s_recipes[4]];
        var fixture = new Capture(recipes, "narrow", mode);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var running = RunAsync("grid", fixture, false, cancellationToken: timeout.Token);
        if (mode == "held_release")
        {
            await fixture.Blocked.Task.WaitAsync(timeout.Token);
            fixture.Advance(TimeSpan.FromSeconds(5));
        }
        var (exit, evidence) = await running;
        using (evidence)
        {
            Assert.Equal(1, exit);
            var root = evidence.RootElement;
            Assert.Equal("inconclusive", Text(root, "status"));
            Assert.Equal(reason, Text(root, "reason"));
            Assert.Equal(JsonValueKind.Null, root.GetProperty("recommendation").ValueKind);
            var tiers = root.GetProperty("tiers");
            Assert.Equal("base-a", Text(tiers[0].GetProperty("winner"), "profile"));
            var affected = tiers[2].GetProperty("recipes")[0];
            Assert.Equal(released, affected.GetProperty("lease_released").GetBoolean());
            Assert.Equal("untested", Text(tiers[4], "status"));
        }
        Assert.Equal(expectedStarts, fixture.Starts.Count(row => row.Profile == "narrow"));
        Assert.DoesNotContain(fixture.Starts, row => row.Profile == "long");
        Assert.Equal(!released, fixture.Held);
        fixture.Unblock();
    }

    [Theory(Timeout = 30_000)]
    [InlineData(1000, 200_000)]
    [InlineData(1, 1000)]
    public async Task AllFloorMissesStopTheLadderAfterAllStablePointsAreMeasured(int minimumRate, int maxP95TtftMs)
    {
        if (!OperatingSystem.IsLinux()) return;
        var fixture = new Capture([s_recipes[0], s_recipes[3]]);
        var (exit, evidence) = await RunAsync("grid", fixture, false, minimumRate, maxP95TtftMs);
        using (evidence)
        {
            Assert.Equal(1, exit);
            Assert.Equal("no_eligible_point", Text(evidence.RootElement, "reason"));
            var tiers = evidence.RootElement.GetProperty("tiers");
            Assert.Equal("failed", Text(tiers[0], "status"));
            Assert.Equal("untested", Text(tiers[2], "status"));
            Assert.All(tiers[0].GetProperty("recipes")[0].GetProperty("points").EnumerateArray(), point =>
            {
                Assert.Equal("passed", Text(point, "status"));
                Assert.False(point.GetProperty("eligible").GetBoolean());
            });
        }
        Assert.Equal(31, fixture.Starts.Count);
        Assert.Equal("base-a", Assert.Single(fixture.Releases));
    }

    [Fact(Timeout = 30_000)]
    public async Task DefinitiveNativeFailureLimitsTheRecipePrefixAndPreservesItsEligiblePoint()
    {
        if (!OperatingSystem.IsLinux()) return;
        var fixture = new Capture([s_recipes[0], s_recipes[3]], "base-a", "retry_at_three");
        var (exit, evidence) = await RunAsync("grid", fixture, false);
        using (evidence)
        {
            Assert.Equal(0, exit);
            var tiers = evidence.RootElement.GetProperty("tiers");
            var recipe = tiers[0].GetProperty("recipes")[0];
            Assert.Equal("failed", Text(recipe, "status"));
            Assert.Equal("native_workload_mismatch", Text(recipe, "reason"));
            Assert.True(recipe.GetProperty("lease_released").GetBoolean());
            Assert.Equal("passed", Text(tiers[0], "status"));
            Assert.Equal(2, tiers[0].GetProperty("winner").GetProperty("occupancy").GetInt32());
            Assert.Equal("untested", Text(recipe.GetProperty("points")[3], "status"));
            Assert.Equal("failure_limited_prefix", Text(recipe.GetProperty("points")[3], "reason"));
            Assert.Equal(2, tiers[2].GetProperty("incoming_cap").GetInt32());
        }
        Assert.DoesNotContain(fixture.Starts, row => row.Occupancy == 4);
        Assert.Equal(["base-a", "narrow"], fixture.Releases.ToArray());
    }

    [Fact(Timeout = 30_000)]
    public async Task LateAcquiredLeaseNeverStartsAndRetiresUnderAnIndependentBudget()
    {
        if (!OperatingSystem.IsLinux()) return;
        var fixture = new Capture([s_recipes[0], s_recipes[3]], "base-a", "late_acquire");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var running = RunAsync("grid", fixture, false, cancellationToken: timeout.Token);
        await fixture.Blocked.Task.WaitAsync(timeout.Token);
        fixture.Advance(TimeSpan.FromSeconds(5));
        var (exit, evidence) = await running;
        using (evidence)
        {
            Assert.Equal(1, exit);
            Assert.Equal("admission_unproved", Text(evidence.RootElement, "reason"));
        }
        Assert.Empty(fixture.Starts);
        Assert.Empty(fixture.Releases);
        fixture.Unblock();
        await fixture.Released.Task.WaitAsync(timeout.Token);
        Assert.Equal("base-a", Assert.Single(fixture.Releases));
        Assert.False(fixture.Held);
    }

    [Theory(Timeout = 30_000)]
    [InlineData("cancel_drains")]
    [InlineData("cancel_holds")]
    [InlineData("cancel_callback_holds")]
    public async Task CancellationRequiresIndependentDrainBeforeAnyFurtherRecipe(string mode)
    {
        if (!OperatingSystem.IsLinux()) return;
        var cooperative = mode == "cancel_drains";
        var fixture = new Capture([s_recipes[0], s_recipes[3]], "base-a", mode);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        using var cancellation = new CancellationTokenSource();
        var running = RunAsync("grid", fixture, false, cancellationToken: cancellation.Token);
        await fixture.Blocked.Task.WaitAsync(deadline.Token);
        await cancellation.CancelAsync();
        if (!cooperative)
        {
            if (mode == "cancel_callback_holds") await fixture.CancelCallbackEntered.Task.WaitAsync(deadline.Token);
            var cleanupAt = fixture.Clock.GetTimestamp() + TimeSpan.FromSeconds(25).Ticks;
            while (fixture.Clock.NextDue != cleanupAt && !running.IsCompleted) await Task.Delay(1, deadline.Token);
            Assert.False(running.IsCompleted);
            fixture.Advance(TimeSpan.FromSeconds(25));
        }
        var (exit, evidence) = await running.WaitAsync(deadline.Token);
        using (evidence)
        {
            Assert.Equal(1, exit);
            Assert.Equal(cooperative ? "budget_exhausted" : "settlement_unproved", Text(evidence.RootElement, "reason"));
        }
        Assert.Equal("base-a", Assert.Single(fixture.Starts).Profile);
        Assert.Equal(!cooperative, fixture.Held);
        fixture.Unblock();
    }

    [Fact(Timeout = 30_000)]
    public async Task StockProcessHasNoAuthorityAndProgressiveEvidenceCannotReplaceAFile()
    {
        if (!OperatingSystem.IsLinux()) return;
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var backend = new TcpListener(IPAddress.Loopback, 0);
        backend.Start();
        var args = Arguments("grid", s_recipes, false, 12, endpoint:
            string.Create(CultureInfo.InvariantCulture, $"http://127.0.0.1:{((IPEndPoint)backend.LocalEndpoint).Port}/v1"));
        var result = await CliCompletionProcessTests.RunCliAsync("tune", args[1..], null, deadline.Token);
        Assert.Equal(1, result.ExitCode);
        Assert.Empty(result.Stdout);
        var bytes = await File.ReadAllBytesAsync(PathOf("grid.json"), deadline.Token);
        using var evidence = JsonDocument.Parse(bytes);
        Assert.Equal("admission_unavailable", Text(evidence.RootElement, "reason"));
        Assert.Equal(JsonValueKind.Null, evidence.RootElement.GetProperty("recommendation").ValueKind);
        var recipe = evidence.RootElement.GetProperty("tiers")[0].GetProperty("recipes")[0];
        Assert.Equal(JsonValueKind.Null, recipe.GetProperty("resident").ValueKind);
        Assert.Equal(JsonValueKind.Null, recipe.GetProperty("rendered_counts").ValueKind);
        Assert.Equal(JsonValueKind.Null, recipe.GetProperty("warmup").ValueKind);
        var fixture = new Capture(s_recipes);
        Assert.Equal(1, await CliProgram.RunAsync(args, fixture, fixture.Clock, deadline.Token));
        Assert.Equal(bytes, File.ReadAllBytes(PathOf("grid.json")));
        Assert.Empty(fixture.Starts);
        Assert.Empty(fixture.Acquisitions);
        Assert.False(backend.Pending());
    }

    private async Task<(int Exit, JsonDocument Evidence)> RunAsync(string name, Capture fixture, bool exhaustive,
        decimal minimumRate = 12, int maxP95TtftMs = 200_000, Recipe[]? hostRecipes = null,
        CancellationToken cancellationToken = default)
    {
        var result = await CliProgram.RunAsync(Arguments(name, fixture.Recipes, exhaustive, minimumRate, maxP95TtftMs,
                hostRecipes: hostRecipes),
            fixture, fixture.Clock, cancellationToken);
        return (result, JsonDocument.Parse(File.ReadAllBytes(PathOf(name + ".json"))));
    }

    private string[] Arguments(string name, Recipe[] recipes, bool exhaustive, decimal floor,
        int maxP95TtftMs = 200_000, string endpoint = "http://capture.invalid/v1", Recipe[]? hostRecipes = null)
    {
        var config = PathOf("router.toml");
        var host = PathOf("host.json");
        File.WriteAllText(config, $$"""
            [engine.fixture]
            kind = "openai-compatible"
            endpoint = "{{endpoint}}"
            [engine.fixture.catalog.illustrative-model]
            aliases = ["requested-model"]
            """ + "\nserving = [" + string.Join(", ", recipes.Select(row => string.Create(CultureInfo.InvariantCulture,
                $"{{ name = \"{row.Profile}\", max_context = {row.Context}, max_slots = {row.Lanes} }}"))) + "]\n");
        var plan = new TuneProgressiveHost(1, "air_tune_progressive_host", new(floor, maxP95TtftMs),
            (hostRecipes ?? recipes).Select(static row => new TuneRecipeEnrollment(row.Profile, row.Digest)).ToArray());
        File.WriteAllBytes(host, JsonSerializer.SerializeToUtf8Bytes(plan, AirTuneProgressiveJsonContext.Default.TuneProgressiveHost));
        string[] args = ["tune", "run", "--progressive", "--config", config, "--engine", "fixture", "--model", "requested-model",
            "--seed", Seed, "--max-concurrency", "4", "--host-record", host, "--out", PathOf(name + ".json")];
        return exhaustive ? [.. args, "--exhaustive"] : args;
    }

    private string PathOf(string name) => Path.Combine(_output.FullName, name);
    public void Dispose() => _output.Delete(recursive: true);

    private static void AssertOffLadder(JsonElement tier, Recipe recipe, bool enrolled)
    {
        Assert.Equal(recipe.Context, tier.GetProperty("nominal_context").GetInt64());
        Assert.Equal("unsupported", Text(tier, "status"));
        Assert.Equal("context_outside_ladder", Text(tier, "reason"));
        Assert.Equal(JsonValueKind.Null, tier.GetProperty("incoming_cap").ValueKind);
        var only = Assert.Single(tier.GetProperty("recipes").EnumerateArray());
        Assert.Equal(recipe.Profile, Text(only, "profile"));
        Assert.Equal(recipe.Lanes, only.GetProperty("physical_lanes").GetInt32());
        Assert.Equal(enrolled ? recipe.Digest : null, Text(only, "recipe_sha256"));
        Assert.Equal("unsupported", Text(only, "status"));
        Assert.Equal("context_outside_ladder", Text(only, "reason"));
        Assert.Empty(only.GetProperty("points").EnumerateArray());
        Assert.Equal(JsonValueKind.Null, only.GetProperty("rendered_counts").ValueKind);
    }

    private static string? Text(JsonElement row, string key) => row.GetProperty(key).GetString();
    private static string Digest(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));
    private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);
    private sealed record Recipe(string Profile, int Context, int Lanes, char Id)
    {
        internal string Digest => new(Id, 64);
    }
    private sealed record Start(string Profile, string Nonce, string Digest, int Occupancy);

    private sealed class Capture(Recipe[] recipes, string? affected = null, string? adverse = null) : ITuneAdmission
    {
        private readonly AirTuneRecord _baseline = AirTuneRecord.Parse(File.ReadAllBytes(s_baseline))!;
        private readonly TaskCompletionSource _unblock = NewSignal();
        private int _held;
        private int _generation;
        internal ReadinessDeadlineTests.ManualClock Clock { get; } = new();
        internal Recipe[] Recipes => recipes;
        internal ConcurrentQueue<Start> Starts { get; } = new();
        internal ConcurrentQueue<string> Releases { get; } = new();
        internal ConcurrentQueue<string> Acquisitions { get; } = new();
        internal TaskCompletionSource Blocked { get; } = NewSignal();
        internal TaskCompletionSource CancelCallbackEntered { get; } = NewSignal();
        internal TaskCompletionSource Released { get; } = NewSignal();
        internal bool Held => Volatile.Read(ref _held) != 0;
        internal void Unblock() => _unblock.TrySetResult();
        internal void Advance(TimeSpan elapsed) => Clock.AdvanceToTicks(Clock.GetTimestamp() + elapsed.Ticks);

        public async ValueTask<ITuneResident?> AcquireAsync(EngineDefinition engine, string model, string profile,
            string expectedRecipeSha256, CancellationToken cancellationToken)
        {
            Assert.Equal("fixture", engine.Name);
            Assert.Equal(Model, model);
            Assert.Equal(0, Interlocked.Exchange(ref _held, 1));
            var recipe = Assert.Single(recipes, row => row.Profile == profile);
            Assert.Equal(recipe.Digest, expectedRecipeSha256);
            Acquisitions.Enqueue(profile);
            var mode = profile == affected ? adverse : null;
            if (mode == "late_acquire")
            {
                Blocked.SetResult();
                await _unblock.Task;
            }
            return new Resident(this, recipe, ++_generation, mode);
        }

        private sealed class Resident : ITuneProgressiveResident
        {
            private readonly Capture _owner;
            private readonly Recipe _recipe;
            private readonly int _generation;
            private readonly string? _mode;
            private readonly TuneTarget _target;
            private readonly TuneHardware _hardware;
            private readonly TuneHardware _shifted;
            private readonly object _gate = new();
            private readonly Dictionary<string, WorkloadRequest> _coordinates = new(StringComparer.Ordinal);
            private readonly Dictionary<string, int> _counts = new(StringComparer.Ordinal);
            private List<TuneNativeSample> _samples = [];
            private TaskCompletionSource _allSent = NewSignal();
            private int _active;
            private Guid[]? _overlap;
            private bool _first = true;

            internal Resident(Capture owner, Recipe recipe, int generation, string? mode)
            {
                _owner = owner;
                _recipe = recipe;
                _generation = generation;
                _mode = mode;
                var node = JsonNode.Parse(File.ReadAllText(s_baseline))!;
                var target = node["target"]!;
                target["tier"]!["value"] = recipe.Profile;
                target["recipe_sha256"]!["value"] = recipe.Digest;
                target["nominal_context"]!["value"] = recipe.Context;
                target["observed_context"]!["value"] = recipe.Context;
                target["usable_context"]!["value"] = mode == "bad_context" ? 128 : recipe.Context - 8;
                target["configured_slots"]!["value"] = recipe.Lanes;
                target["observed_slots"]!["value"] = recipe.Lanes;
                if (mode == "policy_drift") target["cache_policy_sha256"]!["value"] = new string('f', 64);
                _target = target.Deserialize(AirTuneRunJsonContext.Default.TuneTarget)!;
                _hardware = owner._baseline.Hardware;
                var hardware = node["hardware"]!;
                hardware["cpu_quota"] = JsonNode.Parse("""{"kind":"finite","value":{"quota_us":50000,"period_us":100000}}""");
                _shifted = hardware.Deserialize(AirTuneRunJsonContext.Default.TuneHardware)!;
                Add("warmup", 1, 0, 1);
                for (var level = 1; level <= 4; level++)
                for (var wave = 1; wave <= 3; wave++)
                for (var worker = 1; worker <= level; worker++)
                    Add("grid", level, wave, worker);

                void Add(string kind, int level, int wave, int worker)
                {
                    var gen = new AirTuneTextGenerator(Seed, "matched-grid-v1", level, wave, worker);
                    _coordinates.Add(gen.Nonce, new(kind, level, wave, worker, gen.Nonce));
                }
            }

            private TuneWitness Idle(Guid challenge, bool terminal = false) => new(challenge, _owner._baseline.InstanceId.Value!,
                terminal && _mode == "generation_drift" ? _generation + 1 : _generation, true, 0, 0, 8, true, _target,
                terminal && _mode == "hardware_drift" ? _shifted : _hardware,
                HostId: _mode == "host_drift" ? new string('d', 32) : new string('c', 32));

            public ValueTask<TuneWitness?> ObserveAsync(Guid challenge, Guid? request, CancellationToken cancellationToken)
            {
                Assert.Null(request);
                Assert.Equal(0, Volatile.Read(ref _active));
                return ValueTask.FromResult<TuneWitness?>(Idle(challenge));
            }

            public Task<int> CountAsync(byte[] body, CancellationToken cancellationToken)
            {
                using var json = JsonDocument.Parse(body);
                var root = json.RootElement;
                Assert.Equal(Model, Text(root, "model"));
                Assert.Equal(512, root.GetProperty("max_tokens").GetInt32());
                Assert.Equal(0, root.GetProperty("temperature").GetInt32());
                Assert.Equal("none", Text(root, "reasoning_effort"));
                var content = Text(root.GetProperty("messages")[0], "content")!;
                Assert.Equal(258, content.Count(static character => character == '\n'));
                var tokens = _mode == "no_output_room" ? _recipe.Context - 8 : content.Length / 4 + (_mode == "unequal_count" ? 1 : 0);
                _counts.Add(Digest(body), tokens);
                if (_mode == "mutated_count") body[^1] ^= 1;
                return Task.FromResult(tokens);
            }

            public async Task<HttpResponseMessage> StartAsync(Guid request, byte[] body, CancellationToken cancellationToken)
            {
                using var json = JsonDocument.Parse(body);
                var content = Text(json.RootElement.GetProperty("messages")[0], "content")!;
                var nonce = content[6..70];
                var point = _coordinates[nonce];
                var waitingForCancel = _mode is "cancel_holds" or "cancel_drains" or "cancel_callback_holds";
                var digest = Digest(body);
                var tokens = _counts[digest];
                _owner.Starts.Enqueue(new(_recipe.Profile, nonce, digest, point.Concurrency));
                Task admitted;
                lock (_gate)
                {
                    _active++;
                    _samples.Add(new(request, true, true, _mode == "retry_at_three" && point.Concurrency == 3 ? 2 : 1, 0, tokens, 512,
                        _mode == "missing_native" ? null : 0, 512, 514, 70, 90, NativeRenderMatchesCount: true));
                    if (_active == point.Concurrency)
                    {
                        var overlap = _mode == "bad_overlap" && point.Concurrency > 1 ? _active - 1 : _active;
                        _overlap = _samples.Take(overlap).Select(static row => row.Request).ToArray();
                        if (!waitingForCancel)
                        {
                            var rate = _recipe.Context == 65_536 ? Rate(point) : 16;
                            _owner.Advance(TimeSpan.FromSeconds(512d * point.Concurrency / rate));
                            _allSent.SetResult();
                        }
                    }
                    admitted = _allSent.Task;
                }
                try
                {
                    if (waitingForCancel)
                    {
                        using var heldCallback = _mode == "cancel_callback_holds"
                            ? cancellationToken.UnsafeRegister(_ =>
                            {
                                _owner.CancelCallbackEntered.SetResult();
                                _owner._unblock.Task.GetAwaiter().GetResult();
                            }, null)
                            : default;
                        _owner.Blocked.SetResult();
                        if (_mode == "cancel_holds") await _owner._unblock.Task;
                        else if (_mode == "cancel_callback_holds") await _owner.CancelCallbackEntered.Task;
                        else await admitted.WaitAsync(cancellationToken);
                    }
                    else await admitted.WaitAsync(cancellationToken);
                    return Reply(tokens);
                }
                finally { Interlocked.Decrement(ref _active); }
            }

            private static int Rate(WorkloadRequest point) => point.Concurrency switch
            {
                1 => 10,
                2 => 16 << (point.Wave - 1),
                3 => 32,
                _ => 16,
            };

            private static HttpResponseMessage Reply(int tokens)
            {
                var payload = "data: {\"model\":\"illustrative-model\",\"choices\":[{\"index\":0,\"delta\":{\"content\":\"answer\"}}]}\n\n" +
                    string.Create(CultureInfo.InvariantCulture, $"data: {{\"model\":\"{Model}\",\"choices\":[{{\"index\":0,\"finish_reason\":\"length\"}}],\"usage\":{{\"prompt_tokens\":{tokens},\"completion_tokens\":512}}}}\n\n") +
                    "data: [DONE]\n\n";
                return new(HttpStatusCode.OK) { Content = new StringContent(payload, new MediaTypeHeaderValue("text/event-stream")) };
            }

            public ValueTask<TuneWaveWitness?> ObserveWaveAsync(Guid challenge, IReadOnlyList<Guid> requests, CancellationToken cancellationToken)
            {
                lock (_gate)
                {
                    Assert.Equal(0, _active);
                    Assert.Equal(requests.Order(), _samples.Select(static row => row.Request).Order());
                    var result = new TuneWaveWitness(Idle(challenge, terminal: true), _overlap, [.. _samples],
                        new(71, 3, 1024, null), _first ? 12_000 : null, _first ? "cold" : "steady");
                    _first = false;
                    _samples = [];
                    _overlap = null;
                    _allSent = NewSignal();
                    return ValueTask.FromResult<TuneWaveWitness?>(result);
                }
            }

            public async Task<bool> ReleaseAsync(CancellationToken cancellationToken)
            {
                Assert.Equal(0, Volatile.Read(ref _active));
                if (_mode == "held_release")
                {
                    _owner.Blocked.SetResult();
                    await _owner._unblock.Task;
                    return false;
                }
                Assert.Equal(1, Interlocked.Exchange(ref _owner._held, 0));
                _owner.Releases.Enqueue(_recipe.Profile);
                _owner.Released.TrySetResult();
                return true;
            }
        }
    }
}
