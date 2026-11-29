using System.Globalization;
using System.Text;
using Arboreal.InferenceRouter.Monitoring;

namespace Arboreal.InferenceRouter.Cli;

internal sealed partial class AirTop
{
    private static readonly string[] HostHeaders = ["Host", "Kind", "Connection", "Engines"];
    private MonitorGauges? _lastHostGauges;
    private bool _hostsStale;
    private TopTable _hosts = new(HostHeaders, []);
    private string _hostsMessage = "Host inventory unavailable.";

    private void RefreshHosts(MonitorSnapshot snapshot)
    {
        bool stale = snapshot.StatusError is not null;
        var gauges = snapshot.Gauges;
        if (ReferenceEquals(gauges, _lastHostGauges) && stale == _hostsStale) return;
        _lastHostGauges = gauges;
        _hostsStale = stale;
        _hostsMessage = gauges?.Hosts is null ? "Host inventory unavailable." :
            stale ? "Last status snapshot is stale. No hosts were listed." : "No hosts are listed.";
        if (gauges?.Hosts is not { Length: > 0 } inventory)
        {
            _hosts = new(HostHeaders, []);
            return;
        }

        var engines = new Dictionary<string, MonitorEngine>(StringComparer.Ordinal);
        foreach (var engine in gauges.Engines) _ = engines.TryAdd(engine.Engine, engine);
        var rows = inventory.Select(host => HostRow(host, engines, snapshot.SnapshotTime, stale)).ToArray();
        _hosts = new(HostHeaders, rows);
    }

    private static TopRow HostRow(HostInventoryRow host, Dictionary<string, MonitorEngine> engines,
        DateTimeOffset? observedAt, bool stale)
    {
        var kind = host.Kind switch
        {
            "machine" => host.Locality switch { "local" => "Local machine", "remote" => "Remote machine", _ => "Machine" },
            "provider" => "Provider",
            _ => "Unassigned",
        };
        var name = Text(host.Name);
        var identity = host.Provenance switch
        {
            "enrollment" => "Enrolled execution host",
            "local-execution" => "Verified local execution",
            "provider-declaration" => "Configured commercial provider",
            "configured-hint" => "Configured display hint",
            _ => "Unknown",
        };
        var links = (host.ManagerLinks ?? []).OfType<HostLinkObservation>()
            .Where(static link => link.State is "reachable" or "not-accepting" or "unavailable").ToArray();
        var connection = links.Length > 0
            ? links.All(link => link.State == links[0].State) ? ManagerState(links[0].State) : "Mixed manager links"
            : host.Provenance == "local-execution" ? "Local router" : "Unknown";
        var detail = new StringBuilder().Append(name).Append("  ").Append(kind)
            .Append("\nIdentity ").Append(identity).Append("  ").Append(Text(host.Id))
            .Append('\n').Append(stale ? "Last connection " : "Connection ").Append(connection);
        if (host.Kind == "machine" && host.Provenance != "local-execution")
            detail.Append("\nPhysical reachability unknown.");
        if (observedAt is { } when)
            detail.Append(CultureInfo.InvariantCulture, $"\n{(stale ? "Stale status received" : "Status received")} {when:HH:mm:ss} UTC");
        foreach (var link in links)
            detail.Append(CultureInfo.InvariantCulture, $"\n{ManagerState(link.State)} at {link.ObservedAt:HH:mm:ss} UTC");

        foreach (var id in host.Engines.Distinct(StringComparer.Ordinal))
            AppendHostEngine(detail, id, id is null ? null : engines.GetValueOrDefault(id), host.Provenance == "provider-declaration");

        var key = $"host/{host.Kind}/{host.Provenance}/{host.Id}";
        var listed = string.Join(", ", host.Engines.Take(4).Select(id => Text(id))) + (host.Engines.Length > 4 ? " …" : "");
        return new(key, kind, name, detail.ToString(), Cells: [name, kind, stale ? "Stale" : connection, listed]);
    }

    private static string ManagerState(string state) => state switch
    {
        "reachable" => "Manager reachable",
        "not-accepting" => "Manager not accepting work",
        _ => "Manager link unavailable",
    };

    private static void AppendHostEngine(StringBuilder detail, string? id, MonitorEngine? engine, bool declaredProvider)
    {
        detail.Append("\n\n").Append(declaredProvider ? "Provider route " : "Engine ").Append(Text(id));
        if (engine is null)
        {
            detail.Append("\nModels, in-flight work and capacity unknown.");
            return;
        }

        if (!declaredProvider)
        {
            var ready = engine.Healthy switch { true => "ready", false => "not ready", _ => "unknown" };
            detail.Append("\nEngine readiness ").Append(ready);
        }
        var models = engine.LoadedModels.IsDefault ? "unknown" : engine.LoadedModels.IsEmpty
            ? "none reported" : string.Join(", ", engine.LoadedModels.Take(16).Select(model => Text(model))) +
                (engine.LoadedModels.Length > 16 ? " …" : "");
        detail.Append(declaredProvider ? "\nConfigured models " : "\nReported models ").Append(models)
            .Append(CultureInfo.InvariantCulture, $"\nRouter in flight {engine.Inflight}");
        if (declaredProvider)
            detail.Append("\nPhysical capacity unknown.");
        else
        {
            detail.Append("\nContext ").Append(HostCount(engine.ActiveContextWindow)).Append("  Slots ").Append(HostCount(engine.ActiveSlots));
            if (engine.SwitchingToward is { } target) detail.Append("\nSwitch target ").Append(Text(target));
        }

        foreach (var request in (engine.Requests ?? []).Where(request => request?.Engine == id).Take(8))
            detail.Append("\nTicket ").Append(Text(request.Id)).Append("  ").Append(Text(request.Model)).Append("  ").Append(Text(request.State));
    }

    private static string HostCount(long value) => value > 0 ? Count(value) : "unknown";
}
