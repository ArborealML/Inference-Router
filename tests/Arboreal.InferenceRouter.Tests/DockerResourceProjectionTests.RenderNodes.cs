using System.Text.Json;
using System.Text.Json.Nodes;
using Arboreal.InferenceRouter.Lifecycle;

namespace Arboreal.InferenceRouter.Tests;

public sealed partial class DockerResourceProjectionTests
{
    private const string RenderSingle = """["/dev/dri/renderD129"]""";
    private const string RenderPair = """["/dev/dri/renderD129", "/dev/dri/renderD128"]""";
    private const string RenderOnlyResources = "device_paths = " + RenderSingle;

    [Theory]
    [InlineData(RenderSingle)]
    [InlineData(RenderPair)]
    [InlineData("""["/dev/dri/renderD129", "/dev/kfd"]""")]
    public void RenderDevicesProjectTheExactPathsAndOrderInBothFormats(string paths)
    {
        using var nodes = JsonDocument.Parse(paths);
        var mappings = string.Join(",", nodes.RootElement.EnumerateArray().Select(node => $$"""
            {"PathOnHost":{{node.GetRawText()}},"PathInContainer":{{node.GetRawText()}},"CgroupPermissions":"rwm"}
            """));
        using var toml = Project(LoadToml($"device_paths = {paths}"));
        using var json = Project(LoadJson($$""" "resources":{"device_paths":{{paths}}}"""));
        var expected = $$"""{"Devices":[{{mappings}}]}""";
        JsonEqual(expected, toml.RootElement.GetProperty("HostConfig"));
        JsonEqual(expected, json.RootElement.GetProperty("HostConfig"));
    }

    [Theory]
    [InlineData("[]")]
    [InlineData("""["/dev/kfd"]""")]
    [InlineData("""["/dev/dri/renderD129","/dev/dri/renderD129"]""")]
    [InlineData("""["/dev/dri/renderD129","/dev/kfd","/dev/kfd"]""")]
    [InlineData("""["/dev/dri/renderD"]""")]
    [InlineData("""["/dev/dri/renderD01"]""")]
    [InlineData("""["/dev/dri/renderD+129"]""")]
    [InlineData("""["/dev/dri/renderD１２９"]""")]
    [InlineData("""["/dev/dri/renderD129 "]""")]
    [InlineData("""["/dev/dri/../dri/renderD129"]""")]
    [InlineData("""["/dev/dri/renderD129:/dev/dri/renderD129:rwm"]""")]
    [InlineData("""["/dev/dri"]""")]
    [InlineData("""["/dev/dri/card0"]""")]
    [InlineData("""["/dev/dri/renderD129","/dev/mem"]""")]
    [InlineData("""["/dev/dri/renderD129","/dev/kfd/"]""")]
    public void MalformedRenderDeviceListsRefuseBothConfigFormats(string paths)
    {
        var toml = Assert.Throws<RouterConfigException>(() => LoadToml($"device_paths = {paths}"));
        var json = Assert.Throws<RouterConfigException>(() => LoadJson($$""" "resources":{"device_paths":{{paths}}}"""));
        Assert.Contains("device_paths", toml.Message, StringComparison.Ordinal);
        Assert.Contains("device_paths", json.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("[129]")]
    [InlineData(""" "/dev/dri/renderD129" """)]
    public void DevicePathsMustBeAnArrayOfStringsInBothFormats(string paths)
    {
        var toml = Assert.Throws<RouterConfigException>(() => LoadToml($"device_paths = {paths}"));
        var json = Assert.Throws<RouterConfigException>(() => LoadJson($$""" "resources":{"device_paths":{{paths}}}"""));
        Assert.StartsWith("TOML parse error:", toml.Message, StringComparison.Ordinal);
        Assert.Contains("device_paths", json.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void RenderNodesConflictWithAnNvidiaResourceRequestInBothFormats()
    {
        var toml = Assert.Throws<RouterConfigException>(() => LoadToml("gpu = { all = true }\n" + RenderOnlyResources));
        var json = Assert.Throws<RouterConfigException>(() => LoadJson($$""" "resources":{"gpu":{"all":true},"device_paths":{{RenderSingle}}}"""));
        Assert.Contains("gpu cannot be combined with device_paths", toml.Message, StringComparison.Ordinal);
        Assert.Contains("gpu cannot be combined with device_paths", json.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("exact")]
    [InlineData("extra")]
    [InlineData("missing")]
    [InlineData("absent")]
    [InlineData("duplicate")]
    [InlineData("reordered")]
    [InlineData("substitute")]
    [InlineData("host-path")]
    [InlineData("container-path")]
    [InlineData("permissions")]
    [InlineData("nvidia")]
    public void ResidentAdoptionRequiresTheExactModeledDeviceSettings(string difference)
    {
        using var projected = Project(LoadToml("device_paths = " + RenderPair));
        var create = projected.RootElement.Deserialize(DockerJsonContext.Default.DockerCreateRequest)!;
        var inspect = JsonNode.Parse($$$"""
            {
              "Config":{"Image":"{{{PinnedId}}}","StopTimeout":30,"Labels":{"arboreal.router":"fixture-router",
                "arboreal.engine":"fixture","arboreal.model":"model","arboreal.profile":""}
              },
              "HostConfig":{"IpcMode":"private","ShmSize":67108864,"Memory":0,"MemorySwap":0,"NanoCpus":0,
                "RestartPolicy":{"Name":"no","MaximumRetryCount":0},"LogConfig":{"Type":"json-file","Config":{}},
                "Devices":[
                  {"PathOnHost":"/dev/dri/renderD129","PathInContainer":"/dev/dri/renderD129","CgroupPermissions":"rwm"},
                  {"PathOnHost":"/dev/dri/renderD128","PathInContainer":"/dev/dri/renderD128","CgroupPermissions":"rwm"}
                ]}
            }
            """)!;
        var host = inspect["HostConfig"]!.AsObject();
        var devices = host["Devices"]!.AsArray();
        switch (difference)
        {
            case "extra":
                devices.Add(JsonNode.Parse("""{"PathOnHost":"/dev/kfd","PathInContainer":"/dev/kfd","CgroupPermissions":"rwm"}"""));
                break;
            case "missing": devices.RemoveAt(1); break;
            case "absent": host.Remove("Devices"); break;
            case "duplicate": devices[1] = devices[0]!.DeepClone(); break;
            case "reordered":
                var first = devices[0];
                devices.RemoveAt(0);
                devices.Add(first);
                break;
            case "substitute":
                devices[0]!["PathOnHost"] = "/dev/dri/renderD130";
                devices[0]!["PathInContainer"] = "/dev/dri/renderD130";
                break;
            case "host-path": devices[0]!["PathOnHost"] = "/dev/dri/renderD130"; break;
            case "container-path": devices[0]!["PathInContainer"] = "/dev/dri/renderD130"; break;
            case "permissions": devices[0]!["CgroupPermissions"] = "rw"; break;
            case "nvidia":
                host["DeviceRequests"] = JsonNode.Parse("""[{"Driver":"","Count":-1,"Capabilities":[["gpu"]]}]""");
                break;
        }
        using var image = JsonDocument.Parse("{}");
        using var effective = JsonDocument.Parse(inspect.ToJsonString());
        Assert.Equal(difference == "exact", DockerLifecycleProvider.MatchesResidentCreate(create, effective.RootElement, image.RootElement));
    }

    [Theory]
    [InlineData("""["/dev/kfd", "/dev/dri/renderD129", "/dev/dri/renderD128"]""")]
    [InlineData("""["/dev/dri/renderD129", "/dev/dri/renderD128", "/dev/dri/renderD130"]""")]
    [InlineData(RenderSingle)]
    [InlineData("""["/dev/dri/renderD130", "/dev/dri/renderD128"]""")]
    [InlineData("""["/dev/dri/renderD128", "/dev/dri/renderD129"]""")]
    public void GenericEnrollmentBindsBothPlanDigestAndFrozenRenderDeviceIntent(string changedPaths)
    {
        if (!OperatingSystem.IsLinux()) return;
        var (original, claim, authority) = EnrollRenderNodes(RenderPair);
        var (changed, nextClaim, nextAuthority) = EnrollRenderNodes(changedPaths);
        var approved = Assert.Single(authority.Approvals);
        var nextApproval = Assert.Single(nextAuthority.Approvals);
        Assert.Equal(approved.Plan.Key, nextApproval.Plan.Key);
        Assert.NotEqual(approved.Plan.PlanDigest, nextApproval.Plan.PlanDigest);
        Assert.NotEqual(approved.Launch.Intent.CreateDigest, nextApproval.Launch.Intent.CreateDigest);
        Assert.Contains("approved launch payload mismatch", Assert.Throws<RouterConfigException>(() =>
            RouterConfigLoader.PrepareEnrolledCatalog(changed, claim.Head.Slot, claim, authority)).Message, StringComparison.Ordinal);
        Assert.Contains("approved launch payload mismatch", Assert.Throws<RouterConfigException>(() =>
            RouterConfigLoader.PrepareEnrolledCatalog(original, nextClaim.Head.Slot, nextClaim, nextAuthority)).Message, StringComparison.Ordinal);

        var wrongIntent = HostInitialLaunchIntent.Freeze(approved.Launch.Intent.Plan,
            Convert.FromBase64String(nextApproval.Launch.Intent.CreateBytes));
        var wrongApproval = approved with { Launch = approved.Launch with { Intent = wrongIntent } };
        Assert.Contains("approved launch payload mismatch", Assert.Throws<RouterConfigException>(() =>
            RouterConfigLoader.PrepareEnrolledCatalog(original, claim.Head.Slot, claim,
                authority with { Approvals = [wrongApproval] })).Message, StringComparison.Ordinal);
    }

    [Fact]
    public void RenderNodeEnrollmentChecksCurrentApprovalAndKeepsLegacyPairRestricted()
    {
        if (!OperatingSystem.IsLinux()) return;
        var (toml, claim, authority) = EnrollRenderNodes(RenderSingle);
        var approved = Assert.Single(authority.Approvals);
        var accepted = Assert.Single(RouterConfigLoader.PrepareEnrolledCatalog(toml, claim.Head.Slot, claim, authority).Targets);
        Assert.Equal(approved.Plan.PlanDigest, accepted.PlanDigest);
        Assert.Equal(approved.Launch.Intent, accepted.Intent);
        Assert.Contains("current commissioned head mismatch", Assert.Throws<RouterConfigException>(() =>
            RouterConfigLoader.PrepareEnrolledCatalog(toml, claim.Head.Slot, claim with { Head = claim.Head with { Revision = 0 } },
                authority)).Message, StringComparison.Ordinal);
        Assert.Contains("device coverage mismatch", Assert.Throws<RouterConfigException>(() =>
            RouterConfigLoader.PrepareEnrolledCatalog(toml, claim.Head.Slot, claim with { Devices = ["another-device"] },
                authority)).Message, StringComparison.Ordinal);
        Assert.Contains("configured plan coverage mismatch", Assert.Throws<RouterConfigException>(() =>
            RouterConfigLoader.PrepareEnrolledCatalog(toml, claim.Head.Slot, claim,
                authority with { Approvals = [] })).Message, StringComparison.Ordinal);

        var member = new EnrolledPairMember("fixture", "model", "tier", approved.Plan.Configuration, approved.Plan.BackendRoute);
        var legacy = new EnrolledPairClaim(claim.Head, [member], claim.Devices);
        var legacyAuthority = new EnrolledPairAuthority(authority.Head,
            [new(member, accepted.EngineGrant.SocketPath, accepted.Endpoint, accepted.PlanDigest)], authority.Devices);
        Assert.Contains("effective launch device coverage mismatch", Assert.Throws<RouterConfigException>(() =>
            RouterConfigLoader.PrepareEnrolledPair(toml, claim.Head.Slot, legacy, _ => legacyAuthority)).Message, StringComparison.Ordinal);
    }

    private static (string Toml, EnrolledCatalogClaim Claim, EnrolledCatalogAuthority Authority) EnrollRenderNodes(string paths)
    {
        const string socketPath = "/run/example/docker.sock";
        const string configuration = "fixture-config";
        const string route = "fixture-route";
        var toml = $$"""
            [engine.fixture]
            kind = "openai-compatible"
            endpoint = "http://127.0.0.1:18066/v1"
            lifecycle_owner = "router"

            [engine.fixture.docker]
            socket = "unix://{{socketPath}}"
            image = "example/llama:1"
            image_id = "{{PinnedId}}"
            image_repo_digest = "{{Manifest}}"
            image_platform = "linux/amd64"
            router_id = "fixture-router"
            host_port = 18066

            [engine.fixture.docker.resources]
            device_paths = {{paths}}

            [engine.fixture.catalog.model]
            serving = [{ name = "tier", max_context = 2048, docker = { command = ["llama-server"] } }]
            """;
        var engine = RouterConfigLoader.Load(toml).Engines["fixture"];
        var resolver = new VerifiedDispatchTargetResolver(engine);
        var (target, plan, create) = resolver.ResolveProjection("model", "tier", resident: null, configuration, route);
        var intent = HostInitialLaunchIntent.Freeze(plan, JsonSerializer.SerializeToUtf8Bytes(create, DockerJsonContext.Default.DockerCreateRequest));
        var offer = new EnrolledCatalogPlan(new("fixture", "model", "tier"), configuration, route, target.Endpoint, target.PlanDigest);
        var head = new EnrolledPairHead("fixture-slot", "fixture-partition", "fixture-daemon", "fixture-router", 1, 1, new string('A', 64));
        var engineGrant = new EnrolledCatalogEngineGrant(engine.Name, head.Daemon, socketPath);
        var claim = new EnrolledCatalogClaim(head, [engineGrant], [offer], ["fixture-device"]);
        var authority = new EnrolledCatalogAuthority(head, claim.Engines,
            [new(offer, new(intent, engine.Docker!.ImageIdentity!, engine.Docker.ApiVersion))], claim.Devices, []);
        return (toml, claim, authority);
    }
}
