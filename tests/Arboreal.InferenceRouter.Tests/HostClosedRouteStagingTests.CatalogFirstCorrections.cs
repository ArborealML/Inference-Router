using System.Text.Json;
using System.Text.Json.Nodes;
using Arboreal.InferenceRouter.Lifecycle;
using Observer = Arboreal.InferenceRouter.SuccessorObserver;

namespace Arboreal.InferenceRouter.Tests;

public sealed partial class HostClosedRouteStagingTests
{
    [Theory]
    [InlineData("checkpoint-temporary")]
    [InlineData("reservation-temporary")]
    [InlineData("reservation-lock")]
    [InlineData("catalog-alias")]
    [InlineData("catalog-symlink")]
    [InlineData("catalog-writable")]
    public void CatalogFirstLaunchPreparationRejectsAliasesAndUnprotectedDerivedStorage(string mismatch)
    {
        if (!OperatingSystem.IsLinux()) return;
        var reservation = ReservationPath;
        var checkpoint = FirstCatalogCheckpoint;
        var substituted = StockPath("outside-catalog");
        var catalog = HostReservationScope.CatalogDirectory(reservation);
        switch (mismatch)
        {
            case "checkpoint-temporary": reservation = checkpoint + ".checkpoint.new"; break;
            case "reservation-temporary": checkpoint = reservation + ".new"; break;
            case "reservation-lock": checkpoint = reservation + ".lock"; break;
            case "catalog-alias": checkpoint = catalog; break;
            case "catalog-symlink":
                Directory.CreateDirectory(substituted);
                Directory.CreateSymbolicLink(catalog, substituted);
                break;
            case "catalog-writable":
                Directory.CreateDirectory(catalog);
                File.SetUnixFileMode(catalog, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute | UnixFileMode.GroupWrite);
                break;
        }

        Assert.Throws<IOException>(() => new Observer.CatalogFirstLocalSettings(1, reservation, new("catalog-local", 1), checkpoint).Provision());
        Assert.False(File.Exists(reservation));
        Assert.False(File.Exists(checkpoint + ".checkpoint"));
        if (Directory.Exists(substituted)) Assert.Empty(Directory.EnumerateFileSystemEntries(substituted));
    }

    [Theory]
    [InlineData("exact", true)]
    [InlineData("defaults-omitted", true)]
    [InlineData("image-env", false)]
    [InlineData("image-label", false)]
    [InlineData("new-device", false)]
    [InlineData("limit", false)]
    [InlineData("log-driver", false)]
    [InlineData("privileged", false)]
    [InlineData("cgroup-rule", false)]
    public void CatalogFirstLaunchChecksEffectivePinnedImageAndOnlyKnownDockerDefaults(string difference, bool accepts)
    {
        using var scopedImage = JsonDocument.Parse("""
            {"Cmd":["image-command"],"Entrypoint":["entry"],"Env":["BASE=image","OVERRIDE=image"],"Labels":{"image":"pin"}}
            """);
        using var frozen = JsonDocument.Parse("""
            {"Image":"pin","Env":["OVERRIDE=approved"],"Labels":{"arboreal.router":"scoped"},"HostConfig":{
             "Devices":[{"PathOnHost":"/dev/dri/renderD129","PathInContainer":"/dev/dri/renderD129","CgroupPermissions":"rwm"}],
             "Mounts":[{"Type":"bind","Source":"/fixture/local","Target":"/fixture/work"}]}}
            """);
        var plan = Assert.IsType<DockerCreateRequest>(frozen.RootElement.Deserialize(DockerJsonContext.Default.DockerCreateRequest));
        var inspected = Assert.IsType<JsonObject>(JsonNode.Parse("""
            {"Config":{"Image":"pin","Cmd":["image-command"],"Entrypoint":["entry"],"Env":["OVERRIDE=approved","BASE=image"],
             "Labels":{"arboreal.router":"scoped","image":"pin"}},"HostConfig":{"Privileged":false,"NetworkMode":"bridge",
             "IpcMode":"private","ShmSize":67108864,"Memory":0,"MemorySwap":0,"NanoCpus":0,
             "RestartPolicy":{"Name":"no","MaximumRetryCount":0},"LogConfig":{"Type":"json-file","Config":{}},
             "Devices":[{"PathOnHost":"/dev/dri/renderD129","PathInContainer":"/dev/dri/renderD129","CgroupPermissions":"rwm"}],
             "Mounts":[{"Type":"bind","Source":"/fixture/local","Target":"/fixture/work"}]}}
            """));
        var config = inspected["Config"]!;
        var host = Assert.IsType<JsonObject>(inspected["HostConfig"]);
        switch (difference)
        {
            case "defaults-omitted":
                foreach (var field in new[] { "IpcMode", "ShmSize", "Memory", "MemorySwap", "NanoCpus", "RestartPolicy", "LogConfig" })
                    host.Remove(field);
                break;
            case "image-env": config["Env"]![1] = "BASE=drift"; break;
            case "image-label": config["Labels"]!["image"] = "drift"; break;
            case "new-device": host["Devices"]![0]!["PathOnHost"] = "/dev/dri/renderD130"; break;
            case "limit": host["Memory"] = 10485760; break;
            case "log-driver": host["LogConfig"]!["Type"] = "syslog"; break;
            case "privileged": host["Privileged"] = true; break;
            case "cgroup-rule": host["DeviceCgroupRules"] = JsonNode.Parse("""["c 1:5 rwm"]"""); break;
        }
        using var actual = JsonDocument.Parse(inspected.ToJsonString());
        Assert.Equal(accepts, DockerLifecycleProvider.MatchesFirstResidentCreate(plan, actual.RootElement, scopedImage.RootElement));
    }

    [Fact]
    public void CatalogFirstLaunchDescriptorScanIncludesNonLeaderTables()
    {
        if (!OperatingSystem.IsLinux() || !File.Exists("/dev/full")) return;
        var process = StockPath("process");
        var leader = Path.Combine(process, "task", "123");
        var sibling = Path.Combine(process, "task", "124");
        SetupThread(leader);
        SetupThread(sibling);
        var fd = Path.Combine(sibling, "fd", "4");
        File.CreateSymbolicLink(fd, "/dev/full");
        var scan = new Observer.CatalogInitialDevices.ProcessDescriptorScan([(1, 7)], _ => false, CancellationToken.None);
        Assert.False(scan.ObserveProcess(process, 123));
        File.Delete(fd);
        Assert.True(scan.ObserveProcess(process, 123));

        static void SetupThread(string path)
        {
            Directory.CreateDirectory(Path.Combine(path, "fd"));
            File.WriteAllText(Path.Combine(path, "stat"), "123 (worker) S " + string.Join(' ', Enumerable.Repeat("1", 25)));
        }
    }

    [Theory]
    [InlineData("rw", true)]
    [InlineData("rw,hidepid=2", false)]
    [InlineData("rw,subset=pid", false)]
    [InlineData("rw,hidepid=off", true)]
    public void CatalogFirstLaunchRejectsRestrictedProcMountViews(string superOptions, bool visible)
    {
        Assert.Equal(visible, Observer.CatalogInitialDevices.IsCompleteProcMount(
            $"17 1 0:5 / /proc rw,nosuid,nodev,noexec - proc proc {superOptions}".Split(' ')));
    }

    [Theory]
    [InlineData("delayed")]
    [InlineData("deadline")]
    [InlineData("different-instance")]
    [InlineData("late-authority-read")]
    public async Task CatalogFirstLaunchWaitsOnlyForItsOwnAppliedListener(string outcome)
    {
        if (!OperatingSystem.IsLinux()) return;
        var fixture = BuildCatalogInitialFixture("/tmp/catalog-initial.sock", hip: false, mixed: false);
        var plan = fixture.Target.Plan;
        var genesis = new CatalogInitialGenesis(fixture.Approval, fixture.Target.Intent,
            new(1, Guid.NewGuid(), HostMutationKind.Launch, plan.Engine, plan.Model, plan.Tier, plan.Digest()), new string('A', 64));
        var instance = new string('A', 64);
        var clock = new ReadinessDeadlineTests.ManualClock();
        using var fallback = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var deadline = ReadinessDeadline.Start(clock, TimeSpan.FromMilliseconds(150), CancellationToken.None);
        var witness = new HeldServingGeneration(null!, new(plan.Model, plan.Tier!, 8192, 1));
        var observations = 0;
        var authorityReadEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var authorityRead = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var result = CatalogInitialLaunch.WaitForServingAsync(deadline, genesis, instance, _ =>
        {
            var step = Interlocked.Increment(ref observations);
            CatalogInitialHostEvidence? evidence = outcome == "different-instance"
                ? new(fixture.Approval, false, new string('B', 64), true, witness)
                : outcome == "late-authority-read" || step > 1
                    ? new(fixture.Approval, false, instance, true, witness) : null;
            return ValueTask.FromResult(evidence);
        }, _ =>
        {
            if (outcome != "late-authority-read") return Task.FromResult(true);
            authorityReadEntered.TrySetResult();
            return authorityRead.Task;
        });

        if (outcome == "late-authority-read")
        {
            await authorityReadEntered.Task.WaitAsync(fallback.Token);
            clock.AdvanceTo(150, fireTimers: false);
            authorityRead.TrySetResult(true);
        }
        else if (outcome != "different-instance")
        {
            var pollDue = TimeSpan.FromMilliseconds(75).Ticks;
            while (clock.NextDue != pollDue)
                await Task.Delay(1, fallback.Token);
            if (outcome == "delayed") clock.AdvanceTo(75);
            else
            {
                // Deliver the poll wake at expiry before the owner timer can deliver cancellation.
                var pollWake = clock.CaptureCallback(pollDue);
                clock.AdvanceTo(150, fireTimers: false);
                pollWake();
            }
        }

        var loaded = await result.WaitAsync(fallback.Token);
        if (outcome == "delayed") Assert.Same(witness, loaded?.Serving);
        else Assert.Null(loaded);
        var expectedObservations = outcome == "delayed" ? 2 : outcome == "late-authority-read" ? 0 : 1;
        Assert.Equal(expectedObservations, Volatile.Read(ref observations));
        Assert.Equal(HostEffectCheckpointState.Genesis, HostEffectCheckpoint.ReadInstalledState(fixture.Checkpoint));
    }
}
