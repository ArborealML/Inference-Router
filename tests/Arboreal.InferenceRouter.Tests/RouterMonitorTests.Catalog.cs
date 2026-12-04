using System.Net;
using System.Net.Http.Headers;
using Arboreal.InferenceRouter.Cli;
using Arboreal.InferenceRouter.Monitoring;

namespace Arboreal.InferenceRouter.Tests;

public sealed partial class RouterMonitorTests
{
    [Fact]
    public async Task CatalogRefreshIsConditionalAndClearsAuthorizedRowsOnDenial()
    {
        var requests = new List<string?>();
        var response = Catalog("listener", 2, Placements);
        using var handler = new CatalogHandler((request, _) =>
        {
            Assert.Equal(HttpMethod.Get, request.Method);
            switch (request.RequestUri!.AbsolutePath)
            {
                case "/admin/status":
                    return Task.FromResult(Json("""{"Engines":[],"QueueDepths":{"work":1}}"""));
                case "/admin/catalog":
                    requests.Add(request.Headers.IfNoneMatch.SingleOrDefault()?.Tag);
                    return Task.FromResult(response());
                default:
                    throw new InvalidOperationException("Unexpected monitor route");
            }
        });
        using var http = new HttpClient(handler) { BaseAddress = new Uri("http://monitor.test") };
        using var monitor = new RouterMonitor(http);
        var top = new AirTop(monitor);

        await monitor.RefreshCatalogAsync(CancellationToken.None);
        Assert.Empty(requests);
        monitor.WatchCatalog(true);
        await monitor.RefreshCatalogAsync(CancellationToken.None);
        var catalog = monitor.Snapshot().Catalog;
        var table = top.Read().Models;
        Assert.NotNull(catalog);
        Assert.Equal(3, table!.Rows);

        response = static () => new(HttpStatusCode.NotModified);
        await monitor.RefreshCatalogAsync(CancellationToken.None);
        Assert.Same(catalog, monitor.Snapshot().Catalog);
        Assert.Same(table, top.Read().Models);
        Assert.Equal([null, "\"listener-2\""], requests);

        response = static () => new(HttpStatusCode.ServiceUnavailable);
        await monitor.RefreshCatalogAsync(CancellationToken.None);
        await monitor.RefreshAsync(CancellationToken.None);
        Assert.Same(catalog, monitor.Snapshot().Catalog);
        Assert.Equal("HTTP 503", monitor.Snapshot().CatalogError);
        Assert.Equal(1, monitor.Snapshot().Gauges!.QueueDepths["work"]);
        Assert.Null(monitor.Snapshot().StatusError);
        Assert.Same(table, top.Read().Models);

        response = static () => new(HttpStatusCode.Forbidden);
        await monitor.RefreshCatalogAsync(CancellationToken.None);
        Assert.Null(monitor.Snapshot().Catalog);
        Assert.Equal("Catalog unavailable (HTTP 403).", top.Read().ModelsMessage);
        Assert.Equal(0, top.Read().Models!.Rows);

        response = Catalog("listener", 3, "[]");
        await monitor.RefreshCatalogAsync(CancellationToken.None);
        Assert.Null(requests[^1]);
        Assert.Equal("No configured model placements.", top.Read().ModelsMessage);
        Assert.Null(monitor.Snapshot().CatalogError);
    }

    [Fact]
    public async Task CatalogPreservesPlacementIdentityAndEveryAdvertisedPair()
    {
        var response = Catalog("listener", 5, Placements);
        using var handler = new CatalogHandler((_, _) => Task.FromResult(response()));
        using var http = new HttpClient(handler) { BaseAddress = new Uri("http://monitor.test") };
        using var monitor = new RouterMonitor(http);
        var top = new AirTop(monitor);
        monitor.WatchCatalog(true);

        await monitor.RefreshCatalogAsync(CancellationToken.None);
        var initial = top.Read().Models!;
        Assert.Equal("cold", initial[0, 0]);
        Assert.Equal("No profiles", initial[0, 2]);
        Assert.Contains("Default profile missing-tier", initial.At(0)!.Detail, StringComparison.Ordinal);
        Assert.Equal("peer-a", initial[1, 1]);
        Assert.Equal("65,537 × 4 · 256k × 1/2 · 1M × 1", initial[1, 2]);
        var selected = initial.At(1)!;
        Assert.Contains("fast  262,144 × 2 (default)", selected.Detail, StringComparison.Ordinal);
        Assert.Contains("fast-copy  262,144 × 2", selected.Detail, StringComparison.Ordinal);
        Assert.Contains("largest  1,048,576 × 1", selected.Detail, StringComparison.Ordinal);
        Assert.Contains("Aliases shared-alias", selected.Detail, StringComparison.Ordinal);
        Assert.Equal("peer-b", initial[2, 1]);
        Assert.NotEqual(selected.Id, initial.At(2)!.Id);

        response = Catalog("listener", 6, Placements.Replace("\"cold\"", "\"z-cold\"", StringComparison.Ordinal));
        await monitor.RefreshCatalogAsync(CancellationToken.None);
        var moved = top.Read().Models!;
        int position = moved.Locate(selected.Id, 1);
        Assert.Equal(0, position);
        Assert.Equal(selected.Id, moved.At(position)!.Id);

        response = Catalog("listener", 4, "[]");
        await monitor.RefreshCatalogAsync(CancellationToken.None);
        Assert.Equal("invalid response", monitor.Snapshot().CatalogError);
        Assert.Same(moved, top.Read().Models);

        response = Catalog("new-listener", 1, """
            [{"Name":"peer-b","Models":[{"Id":"shared","Aliases":[],"Profiles":[]}]}]
            """);
        await monitor.RefreshCatalogAsync(CancellationToken.None);
        var remaining = top.Read().Models!;
        Assert.Equal("new-listener", monitor.Snapshot().Catalog?.Instance);
        Assert.Null(monitor.Snapshot().CatalogError);
        Assert.Equal("peer-b", remaining[remaining.Locate(selected.Id, position), 1]);
    }

    [Fact]
    public async Task CatalogRejectsConflictingDuplicatePlacementsAndUnexpectedValidation()
    {
        Func<HttpResponseMessage> response = static () => new(HttpStatusCode.NotModified);
        using var handler = new CatalogHandler((_, _) => Task.FromResult(response()));
        using var http = new HttpClient(handler) { BaseAddress = new Uri("http://monitor.test") };
        using var monitor = new RouterMonitor(http);
        monitor.WatchCatalog(true);

        await monitor.RefreshCatalogAsync(CancellationToken.None);
        Assert.Null(monitor.Snapshot().Catalog);
        Assert.Equal("invalid response", monitor.Snapshot().CatalogError);

        response = Catalog("listener", 1, """
            [{"Name":"peer","Models":[{"Id":"x","Aliases":[],"Profiles":[]},{"Id":"x","Aliases":["collision"],"Profiles":[]}]}]
            """);
        await monitor.RefreshCatalogAsync(CancellationToken.None);
        Assert.Null(monitor.Snapshot().Catalog);
        Assert.Equal("invalid response", monitor.Snapshot().CatalogError);
    }

    [Fact(Timeout = 15_000)]
    public async Task LeavingModelsCancelsAnOutstandingReadAndDiscardsAnyLateResult()
    {
        using var bound = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var entered = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int calls = 0;
        using var handler = new CatalogHandler(async (request, ct) =>
        {
            Assert.Equal(HttpMethod.Get, request.Method);
            Assert.Equal("/admin/catalog", request.RequestUri!.AbsolutePath);
            Assert.Empty(request.Headers.IfNoneMatch);
            if (++calls == 1)
            {
                entered.TrySetResult(ct);
                await release.Task;
                return Catalog("previous-visit", 9, Placements)();
            }
            return Catalog("current-visit", 1, "[]")();
        });
        using var http = new HttpClient(handler) { BaseAddress = new Uri("http://monitor.test") };
        using var monitor = new RouterMonitor(http);

        monitor.WatchCatalog(true);
        var outstanding = monitor.RefreshCatalogAsync(bound.Token);
        try
        {
            var requestToken = await entered.Task.WaitAsync(bound.Token);
            monitor.WatchCatalog(false);
            monitor.WatchCatalog(true);
            await ConfigReloadWireTests.WaitUntilAsync(() => requestToken.IsCancellationRequested, bound.Token);
            await monitor.RefreshCatalogAsync(bound.Token);
            Assert.Equal(1, calls);
        }
        finally { release.TrySetResult(); }
        await outstanding.WaitAsync(bound.Token);

        Assert.Null(monitor.Snapshot().Catalog);
        Assert.Null(monitor.Snapshot().CatalogError);
        await monitor.RefreshCatalogAsync(bound.Token);
        Assert.Equal("current-visit", monitor.Snapshot().Catalog?.Instance);
        Assert.Equal(2, calls);
    }

    private static Func<HttpResponseMessage> Catalog(string instance, int generation, string engines) => () =>
    {
        var result = Json(FormattableString.Invariant(
            $$"""{"Instance":"{{instance}}","Generation":{{generation}},"DefaultModel":"shared-alias","Engines":{{engines}}}"""));
        result.Headers.ETag = new EntityTagHeaderValue(FormattableString.Invariant($"\"{instance}-{generation}\""));
        return result;
    };

    private const string Placements = """
        [{"Name":"peer-b","Models":[{"Id":"shared","Aliases":[],"Profiles":[]}]},
         {"Name":"peer-a","Models":[{"Id":"shared","Aliases":["shared-alias"],"DefaultProfile":"fast","Profiles":[
           {"Name":"largest","MaxContext":1048576,"MaxSlots":1},{"Name":"fast","MaxContext":262144,"MaxSlots":2},
           {"Name":"odd","MaxContext":65537,"MaxSlots":4},{"Name":"single","MaxContext":262144,"MaxSlots":1},
           {"Name":"fast-copy","MaxContext":262144,"MaxSlots":2}]},
           {"Id":"cold","Aliases":[],"DefaultProfile":"missing-tier","Profiles":[]}]}]
        """;

    private sealed class CatalogHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            respond(request, cancellationToken);
    }
}
