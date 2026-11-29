using System.Net;
using Arboreal.InferenceRouter.Cli;
using Arboreal.InferenceRouter.Monitoring;

namespace Arboreal.InferenceRouter.Tests;

public sealed class HostInventoryTests
{
    [Fact]
    public async Task ConfiguredInventoryGroupsHintsAndLeavesOtherLoopbackRoutesUnassigned()
    {
        string path = TestRepositoryFile("samples/router.hosts-inventory.toml");
        var before = RouterConfigLoader.LoadForReload(await File.ReadAllTextAsync(path), path);
        await using var router = new RouterCore(before.Config, null, null, TimeProvider.System, reload: before);
        var rows = Assert.IsType<HostInventoryRow[]>(router.GetStats().Hosts);
        Assert.Equal(4, rows.Length);
        var local = Assert.Single(rows, row => row.Id == "fixture-local");
        Assert.Equal(["local-a", "local-b"], local.Engines);
        Assert.Equal("configured-hint", local.Provenance);
        Assert.Equal("local", local.Locality);
        var remote = Assert.Single(rows, row => row.Id == "fixture-remote");
        Assert.Equal(local.Name, remote.Name);
        Assert.Equal("remote", remote.Locality);
        Assert.All(rows, row => Assert.Null(row.ManagerLinks));
        Assert.Equal("provider", Assert.Single(rows, row => row.Id == "fixture-provider").Kind);
        Assert.Equal("unknown", Assert.Single(rows, row => row.Kind == "unassigned").Id);

        var original = await File.ReadAllTextAsync(path);
        var changed = RouterConfigLoader.LoadForReload(original.Replace("Workbench", "Renamed", StringComparison.Ordinal), path);
        Assert.Equal(ConfigReloadStatus.Applied, before.Compare(changed, out var added, out var removed));
        Assert.Empty(added);
        Assert.Empty(removed);
        var result = await router.ApplyConfigurationAsync(changed, 1, CancellationToken.None);
        Assert.Equal(ConfigReloadStatus.Applied, result.Status);
        Assert.Equal("Renamed", Assert.Single(Assert.IsType<HostInventoryRow[]>(router.GetStats().Hosts), row => row.Id == local.Id).Name);

        var mismatched = original.Replace("[engine.local-b.inventory]\nkind = \"machine\"\nid = \"fixture-local\"\nname = \"Workbench\"",
            "[engine.local-b.inventory]\nkind = \"machine\"\nid = \"fixture-local\"\nname = \"Different\"", StringComparison.Ordinal);
        Assert.Throws<RouterConfigException>(() => RouterConfigLoader.Load(mismatched));
    }

    [Fact]
    public async Task HostSelectionSurvivesReorderAndPollFailureAndClearsWhenVisibilityChanges()
    {
        const string engine = """
            "Engines":[{"Engine":"engine","Healthy":false,"LoadedModels":[],"Inflight":2,"SwitchingToward":null}],
            "QueueDepths":{}
            """;
        const string original = """
            {"Kind":"machine","Provenance":"enrollment","Id":"same","Name":"Shared","Locality":"remote","Engines":["engine"],
            "ManagerLinks":[{"State":"reachable","ObservedAt":"2026-01-01T10:00:00Z"}]}
            """;
        const string hint = """
            {"Kind":"machine","Provenance":"configured-hint","Id":"same","Name":"Shared","Locality":"local","Engines":["unknown"]}
            """;
        const string provider = """
            {"Kind":"provider","Provenance":"provider-declaration","Id":"sample","Name":"Provider","Engines":["engine"]}
            """;
        using var handler = new StatusHandler([
            (HttpStatusCode.OK, "{" + engine + "}"),
            (HttpStatusCode.OK, "{" + engine + ",\"Hosts\":[]}"),
            (HttpStatusCode.OK, "{" + engine + ",\"Hosts\":[{\"Kind\":\"future\"},42," + original + "," + hint + "," + provider + "]}"),
            (HttpStatusCode.OK, "{" + engine + ",\"Hosts\":[" + provider + "," + hint + "," +
                original.Replace("Shared", "Renamed\u001b", StringComparison.Ordinal).Replace("reachable", "unavailable", StringComparison.Ordinal)
                    .Replace("\u001b", "\\u001b", StringComparison.Ordinal) + "]}"),
            (HttpStatusCode.ServiceUnavailable, ""),
            (HttpStatusCode.OK, "{\"Engines\":[{\"Engine\":\"visible\",\"Inflight\":0}],\"QueueDepths\":{}}"),
            (HttpStatusCode.OK, "{" + engine + ",\"Hosts\":[" + original + "]}"),
            (HttpStatusCode.Forbidden, ""),
        ]);
        using var http = new HttpClient(handler, disposeHandler: false) { BaseAddress = new Uri("http://monitor.test") };
        using var monitor = new RouterMonitor(http, includeRequests: true);
        var top = new AirTop(monitor);

        await RefreshAsync();
        Assert.Equal("Host inventory unavailable.", top.Read().HostsMessage);
        await RefreshAsync();
        Assert.Equal("No hosts are listed.", top.Read().HostsMessage);
        await RefreshAsync();
        var table = top.Read().Hosts;
        Assert.Equal(3, table.Rows);
        var selected = Assert.IsType<TopRow>(table.At(0));
        Assert.NotEqual(selected.Id, table.At(1)?.Id);
        Assert.Contains("Manager reachable", selected.Detail, StringComparison.Ordinal);
        Assert.Contains("Engine readiness not ready", selected.Detail, StringComparison.Ordinal);
        Assert.Contains("Physical capacity unknown", table.At(2)?.Detail, StringComparison.Ordinal);
        Assert.Contains("Router in flight 2", selected.Detail, StringComparison.Ordinal);
        Assert.Contains("Slots unknown", selected.Detail, StringComparison.Ordinal);
        await RefreshAsync();
        table = top.Read().Hosts;
        int retained = table.Locate(selected.Id, 0);
        Assert.Equal(2, retained);
        var disconnected = Assert.IsType<TopRow>(table.At(retained));
        Assert.Equal(selected.Id, disconnected.Id);
        Assert.Contains("Manager link unavailable", disconnected.Detail, StringComparison.Ordinal);
        Assert.DoesNotContain('\u001b', disconnected.Detail);
        Assert.Equal(3, table.Rows);

        await RefreshAsync();
        var stale = top.Read().Hosts;
        Assert.Equal("Stale", stale[retained, 2]);
        Assert.Equal(disconnected.Id, stale.At(stale.Locate(selected.Id, retained))?.Id);
        Assert.Contains("Stale status received", stale.At(retained)?.Detail, StringComparison.Ordinal);
        await RefreshAsync();
        Assert.Equal(0, top.Read().Hosts.Rows);
        Assert.Equal("Host inventory unavailable.", top.Read().HostsMessage);
        Assert.Equal("Unknown", top.Read().Engines[0, 1]);
        await RefreshAsync();
        Assert.Equal(1, top.Read().Hosts.Rows);
        await RefreshAsync();
        Assert.Equal(0, top.Read().Hosts.Rows);

        Task RefreshAsync() => monitor.RefreshAsync(CancellationToken.None);
    }

    private static string TestRepositoryFile(string relative)
    {
        for (DirectoryInfo? current = new(AppContext.BaseDirectory); current is not null; current = current.Parent)
        {
            var candidate = Path.Combine(current.FullName, relative);
            if (File.Exists(candidate)) return candidate;
        }
        throw new FileNotFoundException(relative);
    }

    private sealed class StatusHandler(IEnumerable<(HttpStatusCode Status, string Body)> replies) : HttpMessageHandler
    {
        private readonly Queue<(HttpStatusCode Status, string Body)> _replies = new(replies);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Assert.Equal("/admin/status?requests=1", request.RequestUri!.PathAndQuery);
            var (status, body) = _replies.Dequeue();
            return Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent(body) });
        }
    }
}
