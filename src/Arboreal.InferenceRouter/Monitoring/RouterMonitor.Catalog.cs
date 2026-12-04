using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;

namespace Arboreal.InferenceRouter.Monitoring;

internal sealed record MonitorCatalog
{
    public required string Instance { get; init; }
    public required long Generation { get; init; }
    public required string DefaultModel { get; init; }
    public required MonitorCatalogEngine[] Engines { get; init; }
}

internal sealed record MonitorCatalogEngine(string Name, MonitorCatalogModel[] Models);

internal sealed record MonitorCatalogModel
{
    public required string Id { get; init; }
    public required string[] Aliases { get; init; }
    public string? DefaultProfile { get; init; }
    public required MonitorCatalogProfile[] Profiles { get; init; }
    public long? ConfiguredContextWindow { get; init; }
}

internal sealed record MonitorCatalogProfile
{
    public required string Name { get; init; }
    public required long MaxContext { get; init; }
    public required int MaxSlots { get; init; }
}

public sealed partial class RouterMonitor
{
    private const int CatalogLimit = 2 * 1024 * 1024;
    private readonly SemaphoreSlim _catalogWake = new(0, 1);
    private bool _catalogVisible;
    private long _catalogVisit;
    private MonitorCatalog? _catalog;
    private EntityTagHeaderValue? _catalogTag;
    private string? _catalogError;
    private Func<Task>? _cancelCatalogRead;
    private Task? _catalogCancellation;

    internal void WatchCatalog(bool visible)
    {
        lock (_gate)
        {
            if (_catalogVisible == visible) return;
            _catalogVisible = visible;
            _catalogVisit++;
            _revision++;
            if (!visible)
            {
                ClearCatalog();
                _catalogError = null;
                if (_cancelCatalogRead is { } cancel) _catalogCancellation ??= cancel();
            }
            WakeCatalog();
        }
    }

    // Caller holds the monitor gate. Events and reconnects coalesce into one read.
    private void WakeCatalog()
    {
        if (_catalogWake.CurrentCount == 0) _catalogWake.Release();
    }

    private void ClearCatalog()
    {
        _catalog = null;
        _catalogTag = null;
    }

    private async Task PollCatalogAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            bool visible;
            lock (_gate) visible = _catalogVisible;
            if (!visible)
            {
                await _catalogWake.WaitAsync(ct).ConfigureAwait(false);
                continue;
            }

            _ = await _catalogWake.WaitAsync(TimeSpan.Zero, ct).ConfigureAwait(false);
            await RefreshCatalogAsync(ct).ConfigureAwait(false);
            await _catalogWake.WaitAsync(TimeSpan.FromSeconds(2), ct).ConfigureAwait(false);
        }
    }

    internal async Task RefreshCatalogAsync(CancellationToken ct)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        long visit;
        EntityTagHeaderValue? tag;
        lock (_gate)
        {
            if (!_catalogVisible || _cancelCatalogRead is not null) return;
            _cancelCatalogRead = deadline.CancelAsync;
            visit = _catalogVisit;
            tag = _catalogTag;
        }

        try
        {
            deadline.CancelAfter(TimeSpan.FromSeconds(4));
            using var request = new HttpRequestMessage(HttpMethod.Get, new Uri("admin/catalog", UriKind.Relative));
            if (tag is not null) request.Headers.IfNoneMatch.Add(tag);
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token).ConfigureAwait(false);
            MonitorCatalog? catalog = null;
            if (response.StatusCode == HttpStatusCode.NotModified)
            {
                if (tag is null) throw new JsonException("Unsolicited catalog validation.");
            }
            else
            {
                response.EnsureSuccessStatusCode();
                catalog = await ReadBodyAsync(response, MonitorJson.Default.MonitorCatalog, CatalogLimit, deadline.Token).ConfigureAwait(false);
                ValidateCatalog(catalog);
            }

            lock (_gate)
            {
                if (visit != _catalogVisit) return;
                if (catalog is not null)
                {
                    if (_catalog is { } previous && catalog.Instance == previous.Instance && catalog.Generation < previous.Generation)
                        throw new JsonException("Catalog generation regressed.");
                    _catalog = catalog;
                    _catalogTag = response.Headers.ETag is { Tag: not "*" } next ? next : null;
                    _revision++;
                }
                else if (_catalogError is not null) _revision++;
                _catalogError = null;
            }
        }
        catch (Exception e) when (Recoverable(e, ct))
        {
            lock (_gate)
            {
                if (visit != _catalogVisit) return;
                if (e is HttpRequestException { StatusCode: HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden or HttpStatusCode.NotFound })
                    ClearCatalog();
                _catalogError = ReadError(e);
                _revision++;
            }
        }
        finally
        {
            Task? cancellation;
            lock (_gate)
            {
                cancellation = _catalogCancellation;
                _catalogCancellation = null;
                _cancelCatalogRead = null;
            }
            if (cancellation is not null) await cancellation.ConfigureAwait(false);
        }
    }

    private static void ValidateCatalog(MonitorCatalog catalog)
    {
        if (string.IsNullOrEmpty(catalog.Instance) || catalog.Generation <= 0 || catalog.DefaultModel is null || catalog.Engines is null)
            throw new JsonException("Invalid catalog.");

        var placements = new HashSet<(string Engine, string Model)>();
        foreach (var engine in catalog.Engines)
        {
            if (engine is null || string.IsNullOrEmpty(engine.Name) || engine.Models is null)
                throw new JsonException("Invalid catalog engine.");
            foreach (var model in engine.Models)
            {
                if (model is null || string.IsNullOrEmpty(model.Id) || model.Aliases is null ||
                    model.Aliases.Any(static alias => alias is null) || model.Profiles is null ||
                    model.Profiles.Any(static profile => profile is null || string.IsNullOrEmpty(profile.Name) ||
                        profile.MaxContext <= 0 || profile.MaxSlots <= 0) ||
                    !placements.Add((engine.Name, model.Id)))
                    throw new JsonException("Invalid catalog placement.");
            }
        }
    }
}
