using System.Globalization;
using System.Text;
using Arboreal.InferenceRouter.Monitoring;

namespace Arboreal.InferenceRouter.Cli;

internal sealed partial class AirTop
{
    private static readonly string[] HostHeaders = ["Host", "Kind", "Availability", "In flight", "Serving"];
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
        var rows = new List<TopRow>();
        var unassigned = new SortedDictionary<string, HostMember>(StringComparer.Ordinal);
        foreach (var host in inventory)
        {
            if (host.Kind != "unassigned")
            {
                var members = host.Engines.Distinct(StringComparer.Ordinal).Select(id =>
                    new HostMember(id, id is null ? null : engines.GetValueOrDefault(id))).ToArray();
                rows.Add(HostRow(host, members, snapshot.SnapshotTime, stale));
                continue;
            }
            foreach (var id in host.Engines)
                if (!string.IsNullOrEmpty(id))
                    _ = unassigned.TryAdd(id, new HostMember(id, engines.GetValueOrDefault(id), host.ManagerLinks));
        }
        if (unassigned.Count > 0)
            rows.Add(UnassignedRow([.. unassigned.Values], snapshot.SnapshotTime, stale));
        _hosts = new(HostHeaders, [.. rows]);
    }

    private static TopRow HostRow(HostInventoryRow host, HostMember[] members, DateTimeOffset? observedAt, bool stale)
    {
        bool provider = host.Kind == "provider";
        bool declaredProvider = host.Provenance == "provider-declaration";
        var kind = provider ? "Provider" : host.Locality switch
        {
            "local" => "Local machine",
            "remote" => "Remote machine",
            _ => "Machine",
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
        var links = ManagerLinks(host.ManagerLinks).ToArray();
        var connection = links.Length > 0
            ? links.All(link => link.State == links[0].State) ? ManagerState(links[0].State) : "Mixed manager links"
            : host.Provenance == "local-execution" ? "Local router" : "Unknown";
        var detail = new StringBuilder().Append(name).Append("  ").Append(kind)
            .Append("\nIdentity ").Append(identity).Append("  ").Append(Text(host.Id))
            .Append('\n').Append(stale ? "Last connection " : "Connection ").Append(connection);
        if (provider) detail.Append("\nProvider availability unknown.");
        else if (host.Provenance != "local-execution") detail.Append("\nPhysical reachability unknown.");
        AppendStatusTime(detail, observedAt, stale);
        foreach (var link in links) AppendManagerLink(detail, link);
        foreach (var member in members) AppendHostEngine(detail, member.Id, member.Gauge, declaredProvider);

        var key = $"host/{host.Kind}/{host.Provenance}/{host.Id}";
        return new(key, kind, name, detail.ToString(), Cells: HostCells(host.Name, kind, members, provider, declaredProvider, stale));
    }

    private static TopRow UnassignedRow(HostMember[] members, DateTimeOffset? observedAt, bool stale)
    {
        const string name = "Unassigned";
        var detail = new StringBuilder(name).Append("\nExecution host unknown for these engines.");
        AppendStatusTime(detail, observedAt, stale);
        foreach (var member in members)
        {
            AppendHostEngine(detail, member.Id, member.Gauge, declaredProvider: false);
            foreach (var link in ManagerLinks(member.Links)) AppendManagerLink(detail, link);
        }
        return new("unassigned-hosts", name, name, detail.ToString(),
            Cells: HostCells(name, "—", members, provider: false, declaredProvider: false, stale));
    }

    private static string[] HostCells(string name, string kind, HostMember[] members, bool provider, bool declaredProvider, bool stale)
    {
        var gauges = members.Select(static member => member.Gauge).OfType<MonitorEngine>().ToArray();
        long total = gauges.Sum(static engine => (long)engine.Inflight);
        bool incomplete = gauges.Length != members.Length;
        var inFlight = gauges.Length == 0 ? "Unknown" : total.ToString(CultureInfo.InvariantCulture) + (incomplete ? " known" : "");
        var models = gauges.Where(engine => (declaredProvider || EngineReady(engine)) && !engine.LoadedModels.IsDefault)
            .SelectMany(static engine => engine.LoadedModels).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
        var serving = models.Length == 0 ? incomplete ? "Unknown" : declaredProvider ? "None configured" : "None observed" :
            (declaredProvider ? "Configured " : "") + string.Join(", ", models.Take(2).Select(model => Text(model, 22))) +
            (models.Length > 2 ? FormattableString.Invariant($" +{models.Length - 2}") : "") + (incomplete ? " (partial)" : "");
        var availability = stale ? "Stale" : provider ? "Unknown" : EngineAvailability(members);
        return [Text(name, 24), kind, availability, inFlight, serving];
    }

    private static string EngineAvailability(HostMember[] members)
    {
        int ready = members.Count(static member => EngineReady(member.Gauge));
        if (ready == members.Length) return "Engines ready";
        if (ready > 0) return FormattableString.Invariant($"{ready}/{members.Length} engines ready");
        if (members.Any(static member => member.Gauge?.SwitchingToward is not null)) return "Switching";
        return members.Any(static member => member.Gauge?.Healthy is null) ? "Unknown" : "No ready engine";
    }

    private static bool EngineReady(MonitorEngine? engine) => engine is { Healthy: true, SwitchingToward: null };

    private static IEnumerable<HostLinkObservation> ManagerLinks(HostLinkObservation[]? links) =>
        (links ?? []).OfType<HostLinkObservation>().Where(static link => link.State is "reachable" or "not-accepting" or "unavailable");

    private static void AppendStatusTime(StringBuilder detail, DateTimeOffset? observedAt, bool stale)
    {
        if (observedAt is { } when)
            detail.Append(CultureInfo.InvariantCulture, $"\n{(stale ? "Stale status received" : "Status received")} {when:HH:mm:ss} UTC");
    }

    private static void AppendManagerLink(StringBuilder detail, HostLinkObservation link) =>
        detail.Append(CultureInfo.InvariantCulture, $"\n{ManagerState(link.State)} at {link.ObservedAt:HH:mm:ss} UTC");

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

    private readonly record struct HostMember(string? Id, MonitorEngine? Gauge, HostLinkObservation[]? Links = null);
}
