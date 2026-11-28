using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using Arboreal.InferenceRouter.Lifecycle;
using Observer = Arboreal.InferenceRouter.SuccessorObserver;

namespace Arboreal.InferenceRouter.Tests;

public sealed partial class HostClosedRouteStagingTests
{
    private static readonly string[] FirstCatalogEffects = ["create", "start"];
    [Theory]
    [InlineData("before-dispatch")]
    [InlineData("accepted")]
    [InlineData("created")]
    [InlineData("start-anchored")]
    [InlineData("started")]
    [InlineData("applied")]
    [InlineData("uncertain-create")]
    public async Task CatalogFirstLaunchResumesOnlyTheOriginalOperation(string cut)
    {
        if (!OperatingSystem.IsLinux()) return;
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var ct = guard.Token;
        var fixture = BuildCatalogInitialFixture("/tmp/catalog-initial.sock", hip: false, mixed: true);
        var scope = fixture.Startup.Authority.Scope.Reservation;
        var head = new SupervisedFixtureHead();
        var authority = new CatalogInitialFixtureEffects(head, fixture.Approval, cut);
        var initial = await RunAsync();
        Assert.Null(initial);
        var journal = new SupervisedLaunchJournal(scope, head);
        var prior = Assert.IsType<SupervisedLaunchSnapshot>(journal.Read());
        var original = Assert.IsType<CatalogInitialJournalState>(prior.Frame.CatalogInitial).Genesis;
        Assert.Equal(fixture.Target.Key, original.Approval.Selected);
        Assert.Equal(fixture.Target.Intent, original.Intent);
        Assert.Equal(1, original.Operation.Epoch);
        Assert.Null(await RunAsync(fixture.Startup.Configured.Catalog.Targets.First(target => target.Key != fixture.Target.Key).Key));

        if (cut == "uncertain-create")
        {
            Assert.Equal(3, prior.Head.Revision);
            Assert.Null(await RunAsync());
            Assert.Equal(prior.Head, head.Current);
            Assert.Equal("create", Assert.Single(authority.Effects));
            Assert.Equal(HostCheckpointPhase.LaunchDispatching, HostEffectCheckpoint.ReadInstalledState(fixture.Checkpoint).Phase);
            return;
        }

        var terminal = Assert.IsType<SupervisedLaunchSnapshot>(await RunAsync());
        Assert.Equal(5, terminal.Head.Revision);
        Assert.Equal(original.Operation, terminal.Frame.InitialReceipt(fixture.Approval.Head)?.Operation);
        Assert.Equal(original.Operation, HostReservation.ReadEnrolled(scope).Record.State.Pending);
        Assert.Equal(original.Operation, HostEffectCheckpoint.ReadInstalledState(fixture.Checkpoint).AppliedLaunch?.Operation);
        Assert.Equal(FirstCatalogEffects, authority.Effects);

        var successor = new EnrolledSuccessorFileJournal(scope, fixture.Approval.Head, head);
        using var promoted = Assert.IsAssignableFrom<IEnrolledSuccessorIssueFence>(successor.TryEnter(scope));
        var successorHead = Assert.IsType<SuccessorIssueHead>(promoted.ReadHead());
        Assert.Equal(terminal.Head.Digest, successorHead.Digest);
        Assert.Equal(original.Operation, successorHead.InitialResident.Operation);

        async Task<SupervisedLaunchSnapshot?> RunAsync(EnrolledPlanKey? target = null)
        {
            using var reservation = HostReservation.OpenEnrolled(scope);
            using var checkpoint = HostEffectCheckpoint.Open(fixture.Checkpoint);
            var launcher = new CatalogInitialLaunch(reservation, checkpoint, fixture.Checkpoint, head, fixture.Startup,
                authority.ReadHostAsync, authority.ReadEffectsAsync, authority.SubmitAsync, _ => Task.FromResult(true));
            return await launcher.RunAsync(target ?? fixture.Target.Key, ct);
        }
    }

    [Theory]
    [InlineData("foreign")]
    [InlineData("wrong-device")]
    [InlineData("stale")]
    [InlineData("no-approval")]
    [InlineData("alias")]
    public async Task CatalogFirstLaunchRefusesUnprovedPristineAuthority(string difference)
    {
        if (!OperatingSystem.IsLinux()) return;
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var fixture = BuildCatalogInitialFixture("/tmp/catalog-initial.sock", hip: true, mixed: false);
        var scope = fixture.Startup.Authority.Scope.Reservation;
        var head = new SupervisedFixtureHead();
        var approval = fixture.Approval;
        if (difference == "wrong-device") approval = approval with { Devices = [approval.Devices[0]] };
        using var reservation = HostReservation.OpenEnrolled(scope);
        using var checkpoint = HostEffectCheckpoint.Open(fixture.Checkpoint);
        var submitCount = 0;
        var launcher = new CatalogInitialLaunch(reservation, checkpoint, fixture.Checkpoint, head, fixture.Startup,
            _ => ValueTask.FromResult<CatalogInitialHostEvidence?>(difference == "no-approval" ? null :
                new(approval, difference != "foreign", difference == "foreign" ? new string('F', 64) : null, difference == "foreign")),
            (_, _) => ValueTask.FromResult<CatalogInitialEffects?>(new(new(null), new(null))),
            (_, _, _, _) => { submitCount++; return ValueTask.CompletedTask; }, _ => Task.FromResult(difference != "stale"));
        var selected = difference == "alias" ? fixture.Target.Key with { Model = "alias" } : fixture.Target.Key;
        Assert.Null(await launcher.RunAsync(selected, guard.Token));
        Assert.Null(head.Current);
        Assert.Equal(0, submitCount);
        Assert.Equal(0, reservation.Enrolled?.Record.Revision);
        Assert.Equal(HostEffectCheckpointState.Genesis, checkpoint.State);
    }

    private CatalogInitialFixture BuildCatalogInitialFixture(string writerSocket, bool hip, bool mixed,
        HostReservationScope? provisioned = null, bool nativeDevice = false)
    {
        const string image = "sha256:aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
        const string manifest = "example/first@sha256:bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";
        const string model = "example-model";
        const string first = "render";
        const string initialTier = "exact";
        const string slot = "first-slot";
        var toml = new StringBuilder("auto_switch = true\n");
        AppendEngine(first, 29281, nativeDevice ? "nano_cpus = 1000000000" : hip ? "device_paths = [\"/dev/kfd\", \"/dev/dri/renderD129\"]" :
            "device_paths = [\"/dev/dri/renderD129\"]", mixTiers: mixed);
        if (mixed)
        {
            AppendEngine("hip", 29282, "device_paths = [\"/dev/kfd\", \"/dev/dri/renderD129\"]", mixTiers: false);
            AppendEngine("cpu", 29283, "nano_cpus = 1000000000", mixTiers: false);
            toml.AppendLine("""
                [engine.remote]
                kind = "openai-compatible"
                endpoint = "http://127.0.0.1:29284/v1"
                model_hint = "remote-model"
                """);
        }

        var text = toml.ToString();
        var checkpoint = FirstCatalogCheckpoint;
        var reservation = provisioned ?? new Observer.CatalogFirstLocalSettings(1, ReservationPath, new("first-partition", 1), checkpoint).Provision();
        var scope = new CatalogAuthorityScope(reservation, slot);
        var projectionInput = new Observer.CatalogFirstProjectionInput(1, scope, "first-daemon", "first-router", ["amd"],
            mixed ? ["render-route"] : [],
            mixed ? [new(first, "render-route"), new("hip", "hip-route"), new("cpu", "cpu-route")] : [new(first, "render-route")],
            new(first, model, initialTier));
        var projection = Observer.CatalogFirstProjection.Create(projectionInput, text);
        var catalog = projection.Snapshot.Catalog;
        var startup = new CheckedEnrolledStartup(RouterConfigLoader.PrepareEnrolledConfiguration(text, slot, projection.Claim, catalog),
            projection.Snapshot);
        Assert.Equal(mixed ? 3 : 1, catalog.Engines.Length);
        Assert.Equal(mixed ? 4 : 1, catalog.Approvals.Length);
        if (mixed)
        {
            Assert.Contains("remote", startup.Configured.Configuration.Engines.Keys);
            var cpu = Assert.Single(catalog.Approvals, row => row.Plan.Key.Engine == "cpu");
            var create = System.Text.Json.JsonSerializer.Deserialize(Convert.FromBase64String(cpu.Launch.Intent.CreateBytes),
                DockerJsonContext.Default.DockerCreateRequest);
            Assert.Null(create?.HostConfig?.Devices);
            Assert.Null(create?.HostConfig?.DeviceRequests);
        }
        var selected = Assert.Single(startup.Configured.Catalog.Targets, target => target.Key == new EnrolledPlanKey(first, model, initialTier));
        // The partition covers KFD even when the Vulkan recipe maps only its render node.
        var approval = new CatalogInitialApproval(scope, catalog.Head, selected.Key, selected.PlanDigest, selected.Intent.CreateDigest,
            selected.Image, SupervisedApiVersion, writerSocket, selected.Endpoint,
            nativeDevice ? Guid.Parse(File.ReadAllText("/proc/sys/kernel/random/boot_id")) : Guid.NewGuid(), 1, 1, 1,
            nativeDevice ? [ReadFixtureCharacterDevice()] :
            [new("amd", "/dev/dri/renderD129", 226, 129, new string('D', 64)), new("amd", "/dev/kfd", 508, 0, new string('E', 64))]);
        return new(text, startup, projection.Claim, selected, approval, checkpoint, projectionInput);

        void AppendEngine(string name, int port, string resources, bool mixTiers)
        {
            toml.AppendLine(CultureInfo.InvariantCulture, $$"""
                [engine.{{name}}]
                kind = "openai-compatible"
                endpoint = "http://127.0.0.1:{{port}}/v1"
                lifecycle_owner = "router"

                [engine.{{name}}.docker]
                socket = "unix://{{writerSocket}}"
                api_version = "{{SupervisedApiVersion}}"
                image = "example/first:1"
                image_id = "{{image}}"
                image_repo_digest = "{{manifest}}"
                image_platform = "linux/amd64"
                router_id = "first-router"
                host_port = {{port}}

                [engine.{{name}}.docker.resources]
                {{resources}}

                [engine.{{name}}.catalog.{{model}}]
                default_profile = "{{initialTier}}"
                serving = [{ name = "{{initialTier}}", max_context = 8192, max_slots = 1, docker = { command = ["controlled-backend"] } }{{
                    (mixTiers ? ", { name = \"wide\", max_context = 16384, max_slots = 1, docker = { command = [\"other-recipe\"] } }" : "")}}]
                """);
        }
    }

    private static CatalogInitialDevice ReadFixtureCharacterDevice()
    {
        var resolved = Assert.IsAssignableFrom<FileSystemInfo>(Directory.ResolveLinkTarget("/sys/dev/char/1:7", returnFinalTarget: true)).FullName;
        var identity = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(resolved + "\n" + File.ReadAllText(Path.Combine(resolved, "uevent")))));
        return new("amd", "/dev/full", 1, 7, identity);
    }

    private string FirstCatalogCheckpoint => Path.Combine(_directory.FullName, "first-resident.lock");

    private sealed record CatalogInitialFixture(string Toml, CheckedEnrolledStartup Startup, EnrolledCatalogClaim Claim,
        CheckedEnrolledTarget Target, CatalogInitialApproval Approval, string Checkpoint, Observer.CatalogFirstProjectionInput ProjectionInput);

    private sealed class CatalogInitialFixtureEffects(SupervisedFixtureHead head, CatalogInitialApproval approval, string cut)
    {
        private static readonly string Instance = new('A', 64);
        private SuccessorDaemonAuditFrame? _create;
        private SuccessorDaemonAuditFrame? _start;
        private bool _cutConsumed;
        internal List<string> Effects { get; } = [];

        internal ValueTask<CatalogInitialHostEvidence?> ReadHostAsync(CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            if (!_cutConsumed && CutReached())
            {
                _cutConsumed = true;
                return ValueTask.FromResult<CatalogInitialHostEvidence?>(null);
            }
            return ValueTask.FromResult<CatalogInitialHostEvidence?>(new(approval, head.Current is null,
                _create is null ? null : Instance, _start is not null));
        }

        internal ValueTask<CatalogInitialEffects?> ReadEffectsAsync(HostMutation operation, CancellationToken ct) =>
            ValueTask.FromResult<CatalogInitialEffects?>(new(new(_create), new(_start)));

        internal ValueTask SubmitAsync(SupervisedLaunchCommand command, string path, ReadOnlyMemory<byte> bytes, CancellationToken ct)
        {
            var current = Assert.IsType<SupervisedLaunchJournalHead>(head.Current);
            if (current.Revision == 3)
            {
                Assert.Null(_create);
                var intent = new SuccessorDaemonIngressIntent(SuccessorDaemonIngressKind.Create, command, 3, current.Digest, path, null, bytes);
                _create = cut == "uncertain-create" ? new(intent, null, null) : new(intent, HttpStatusCode.Created, Instance);
                Effects.Add("create");
            }
            else
            {
                Assert.Equal(4, current.Revision);
                Assert.NotNull(_create);
                Assert.Null(_start);
                _start = new(new(SuccessorDaemonIngressKind.Start, command, 4, current.Digest, path, Instance, bytes), HttpStatusCode.NoContent, Instance);
                Effects.Add("start");
            }
            return ValueTask.CompletedTask;
        }

        private bool CutReached() => cut switch
        {
            "before-dispatch" => head.Current?.Revision == 0,
            "accepted" => head.Current?.Revision == 2,
            "created" => head.Current?.Revision == 3 && _create is not null,
            "start-anchored" => head.Current?.Revision == 4 && _start is null,
            "started" => head.Current?.Revision == 4 && _start is not null,
            "applied" => head.Current?.Revision == 5,
            _ => false,
        };
    }
}
