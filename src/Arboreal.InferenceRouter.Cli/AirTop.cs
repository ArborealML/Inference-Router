using System.Globalization;
using System.Text;
using Arboreal.InferenceRouter.Monitoring;

namespace Arboreal.InferenceRouter.Cli;

internal sealed partial class AirTop(RouterMonitor monitor)
{
    private string? _queue;
    private MonitorGauges? _lastGauges;
    private TopRow[] _gaugeRows = [];
    private TopTable _engines = new(EngineHeaders, []);
    private TopTable _queues = new(QueueHeaders, []);
    private static readonly string[] EngineHeaders = ["Engine", "State", "In flight", "Profile", "Loaded model", "Switch target", "Context", "Slots"];
    private static readonly string[] QueueHeaders = ["Model", "Queued"];
    private static readonly string[] EventHeaders = ["UTC", "Event", "Engine", "Ticket", "Model"];
    private TopFrame? _frame;
    private long _revision = -1;
    private long _second = -1;

    internal static async Task<int> RunAsync(string[] args, bool json)
    {
        string server = Program.DefaultServer;
        string? ticket = null;
        for (int i = 0; i < args.Length; i++)
        {
            var flag = args[i];
            if (flag is not ("-s" or "--server" or "--ticket") || ++i >= args.Length) return Usage();
            var value = args[i];
            if (string.IsNullOrWhiteSpace(value) || value[0] == '-') return Usage();
            if (flag == "--ticket") ticket = value;
            else server = value;
        }
        if (json || !Uri.TryCreate(server.TrimEnd('/') + "/", UriKind.Absolute, out var uri) ||
            uri.Scheme is not ("http" or "https") || uri.Query.Length != 0 || uri.Fragment.Length != 0 ||
            ticket is "." or "..") return Usage();
        if (Console.IsInputRedirected || Console.IsOutputRedirected)
        {
            Console.Error.WriteLine("air top requires an interactive terminal. Use air status for redirected output.");
            return 2;
        }

        using var handler = new SocketsHttpHandler { AllowAutoRedirect = false };
        using var http = new HttpClient(handler) { BaseAddress = uri };
        using var client = new RouterMonitor(http, includeRequests: true);
        using var lifetime = new CancellationTokenSource();
        client.Follow(ticket);
        var top = new AirTop(client);
        var work = client.RunAsync(lifetime.Token);
        try
        {
            TopScreen.Run(top.Read, top.Open, top.Back, ticket is not null, client.WatchPreviews, watchModels: client.WatchCatalog);
        }
        finally
        {
            await lifetime.CancelAsync().ConfigureAwait(false);
            try { await work.ConfigureAwait(false); }
            catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
        }
        return 0;
    }

    private static int Usage()
    {
        Console.Error.WriteLine("usage: air top [-s|--server URL] [--ticket ID]");
        return 2;
    }

    internal void Open(TopRow row)
    {
        if (row.Ticket is not null) monitor.Follow(row.Ticket);
        else if (row.Queue is not null)
        {
            monitor.Follow(null);
            _queue = RouterMonitor.ReportedModel(row.Queue);
            _frame = null;
        }
    }

    internal void Back()
    {
        if (monitor.Snapshot().TicketId is not null) monitor.Follow(null);
        else { _queue = null; _frame = null; }
    }

    internal TopFrame Read()
    {
        var state = monitor.Snapshot();
        var now = DateTimeOffset.UtcNow;
        long second = now.ToUnixTimeSeconds();
        if (_frame is not null && _revision == state.Revision && _second == second) return _frame;
        _revision = state.Revision;
        _second = second;
        var age = state.SnapshotTime is { } t
            ? FormattableString.Invariant($"{Math.Max(0, second - t.ToUnixTimeSeconds())}s") : "unavailable";
        var status = $"feed {state.Feed} | status {age}" + (state.StatusError is null ? "" : $" stale ({state.StatusError})");
        TopRow? followed = null;
        if (state.TicketId is { } id)
        {
            var item = state.Ticket;
            var phase = item?.State ?? state.TicketError ?? "looking up";
            if (item is not null && state.TicketError is not null) phase += " (stale: " + state.TicketError + ")";
            followed = new("followed", "Ticket", $"{Text(id)}  {Text(phase)}",
                $"Following {Text(id)}\nState {Text(phase)}\nModel {Text(item?.Model)}   Engine {Text(item?.Engine)}" +
                $"\nThread {Text(item?.ThreadId)}\nError {Text(item?.ErrorCode)} {Text(item?.Error, 1600)}" +
                (item?.CommercialLiability is { } liability ? FormattableString.Invariant(
                    $"\nCommercial liability {liability.Disposition}  maximum {liability.MaximumMicroUsd} microdollars") : "") +
                (item?.CommercialAttemptState is { } attempt ? $"\nCommercial attempt {Text(attempt)}" : "") +
                (state.TicketError is not null ? "" : item?.QueueDispatch is { } observation ? FormatDispatch(observation) :
                    item?.QueueWaitReason is { } reason ? $"\nQueue wait {Text(reason)}  Scope {Text(item.QueueWaitScope)}" : ""));
        }
        if (!ReferenceEquals(_lastGauges, state.Gauges))
        {
            _lastGauges = state.Gauges;
            _gaugeRows = GaugeRows(_lastGauges);
            _engines = new(EngineHeaders, _gaugeRows.Where(row => row.Queue is null).ToArray());
            _queues = new(QueueHeaders, _gaugeRows.Where(row => row.Queue is not null).ToArray());
        }
        RefreshHosts(state);
        RefreshModels(state.Catalog);
        var rows = new List<TopRow>();
        var scope = state.TicketId is { } ticket ? "ticket " + Text(ticket) :
            _queue is null ? "all models" : "reported model " + Text(_queue);
        rows.Add(new("history", "History", "Observed history · " + scope,
            FormattableString.Invariant($"Retained {state.History.Length} events and boundaries; evicted {state.Evicted}. Queue depths come from status.\nEnter follows a ticket or filters a queue. Esc returns. Tab focuses details. q quits.")));
        foreach (var entry in state.History.Reverse())
        {
            string key = entry.Number.ToString(CultureInfo.InvariantCulture);
            if (entry.Event is not { } e)
            {
                rows.Add(new("event/" + key, "History", entry.Boundary ?? "", entry.Boundary ?? "",
                    Cells: ["—", entry.Boundary ?? "Feed boundary", "", "", ""]));
                continue;
            }
            if (state.TicketId is { } selected && !string.Equals(selected, e.TicketId, StringComparison.Ordinal)) continue;
            if (state.TicketId is null && _queue is not null && !string.Equals(_queue, e.Model, StringComparison.Ordinal)) continue;
            string when = e.Timestamp.UtcDateTime.ToString("HH:mm:ss", CultureInfo.InvariantCulture);
            string summary = $"{when} {Text(e.Kind)}  {Text(e.TicketId)}  {Text(e.Model)}";
            rows.Add(new("event/" + key, "Activity", summary,
                FormattableString.Invariant($"{e.Timestamp:O}  {Text(e.Kind)}\nTicket {Text(e.TicketId)}   Thread {Text(e.ThreadId)}\nEngine {Text(e.Engine)}   Model {Text(e.Model)}\nReason {Text(e.Reason, 1600)}") +
                    (e.QueueDispatch is { } observation ? FormatDispatch(observation, historical: true) : ""),
                Ticket: e.TicketId, Cells: [when, Text(e.Kind), Text(e.Engine), Text(e.TicketId), Text(e.Model)]));
        }
        var history = rows.ToArray();
        _frame = new("AIR | " + status, new TopRows(followed, _gaugeRows, history), _engines, _queues,
            new TopTable(EventHeaders, history[1..]),
            FormattableString.Invariant($"History · {scope} · {state.History.Length} retained · {state.Evicted} evicted"),
            followed?.Detail, state.TicketId is not null || _queue is not null, ThreadTable(state.Previews), state.PreviewError,
            _hosts, _hostsMessage, _models, state.CatalogError, ModelsMessage(state));
        return _frame;
    }

    private static TopTable ThreadTable(ThreadPreviewSnapshot? previews)
    {
        var rows = new List<TopRow>();
        foreach (var row in previews?.Threads ?? [])
        {
            var title = Text(row.Title ?? row.ThreadId);
            var detail = previews?.Detail is { } d && d.TicketId == row.TicketId
                ? ThreadDetail(d) : "Loading preview…";
            rows.Add(new(row.ThreadId, "Thread", title, detail,
                PreviewTicket: row.TicketId, Cells: [title, Text(row.Model), Text(row.State)]));
        }
        return new(["Thread", "Model", "State"], rows.ToArray());
    }

    private static string ThreadDetail(ThreadPreviewDetail detail)
    {
        var text = new StringBuilder("User\n").Append(PreviewText(detail.User));
        var choices = detail.Choices ?? [];
        var primary = Array.Find(choices, static choice => choice?.Index == 0);
        AppendChoice(text, primary, detail.Reply);
        foreach (var choice in choices)
        {
            if (choice is null || choice.Index == 0) continue;
            text.Append(CultureInfo.InvariantCulture, $"\n\nChoice {choice.Index}");
            AppendChoice(text, choice, choice.Content);
        }
        if (detail.Omitted) text.Append("\n\nSome preview details were omitted.");
        return text.ToString();
    }

    private static void AppendChoice(StringBuilder text, ThreadPreviewChoice? choice, string? content)
    {
        if (choice?.Reasoning is { Length: > 0 } reasoning) text.Append("\n\nReasoning\n").Append(PreviewText(reasoning));
        if (choice?.ToolCalls is { Length: > 0 } calls)
        {
            text.Append("\n\nTool calls");
            foreach (var call in calls)
            {
                if (call is null) continue;
                text.Append('\n').Append(Text(call.Name));
                if (call.Id is { } id) text.Append("  ").Append(Text(id));
                else if (call.Index is { } index) text.Append(CultureInfo.InvariantCulture, $"  #{index}");
                text.Append('\n').Append(PreviewText(call.Arguments));
            }
        }
        text.Append("\n\nAssistant\n").Append(PreviewText(content));
    }

    private static string PreviewText(string? value) => string.IsNullOrEmpty(value) ? "—" :
        string.Join('\n', value.Split('\n').Select(line => line.Length == 0 ? "" : Text(line, 16385)));

    private static string RequestDetail(TicketSnapshot ticket)
    {
        var phase = ticket.Engine is null ? "Queued (unassigned)" : Text(ticket.State);
        var profile = ticket.ExactProfile is { } exact ? "exact " + Text(exact)
            : ticket.PreferredProfile is { } preferred ? "preferred " + Text(preferred) : "automatic";
        return $"\n{Text(ticket.Id)}  {phase}  {Text(ticket.Model)}  {profile}  required {Count(ticket.RequiredContext ?? 0)}" +
            $"  dispatched {Text(ticket.DispatchedProfile)}\n  Thread {Text(ticket.ThreadId)}  Title {Text(ticket.ThreadTitle)}  tmux {Text(ticket.TmuxSession)}";
    }

    private static TopRow[] GaugeRows(MonitorGauges? gauges)
    {
        var rows = new List<TopRow>();
        if (gauges is not null)
        {
            if (gauges.CommercialLiability is { } liability)
            {
                var summary = FormattableString.Invariant($"Commercial liability  {liability.UnresolvedMicroUsd} unresolved  {liability.SettledMicroUsd} settled");
                rows.Add(new("commercial-liability", "Commercial", summary, summary + FormattableString.Invariant(
                    $"\nMicrodollars  limit {liability.LimitMicroUsd}  provisional {liability.ProvisionalMicroUsd}\nUncertain accounts {liability.UncertainAccounts}  current writer {liability.WriterCurrent}")));
            }
            if (gauges.CommercialCapacity is { } commercial)
            {
                var summary = FormattableString.Invariant($"Commercial attempts  {commercial.ReservedAttempts} reserved  {commercial.PossibleAttempts} possible  {commercial.UnknownAttempts} unknown");
                var limits = FormattableString.Invariant($"Provider limits {commercial.ProviderAttemptLimit}  Account {commercial.AccountAttemptLimit}  Model {commercial.ModelAttemptLimit}  Key {commercial.KeyAttemptLimit}");
                rows.Add(new("commercial", "Commercial", summary, summary + "\n" + limits +
                    FormattableString.Invariant($"\nCooling scopes {commercial.CoolingScopes}  Observed rate scopes {commercial.ObservedRateScopes}  Uncertain rate scopes {commercial.UncertainRateScopes}  Next check ms {Count(commercial.NextRecheckMilliseconds ?? 0)}")));
            }
            foreach (var engine in gauges.Engines.OrderByDescending(e => e.Inflight > 0 || e.Healthy == false || e.SwitchingToward is not null)
                         .ThenBy(e => e.Engine, StringComparer.Ordinal))
            {
                var loaded = engine.LoadedModels.IsDefault ? "unknown" : engine.LoadedModels.Length == 0 ? "none" :
                    string.Join(", ", engine.LoadedModels.Take(16).Select(m => Text(m))) + (engine.LoadedModels.Length > 16 ? " …" : "");
                var label = engine.Healthy switch { true => "healthy", false => "unhealthy", _ => "unknown" };
                var summary = FormattableString.Invariant($"{Text(engine.Engine)}  {label}  inflight {engine.Inflight}  loaded {loaded}");
                if (engine.SwitchingToward is not null) summary += "  target " + Text(engine.SwitchingToward);
                var phase = engine.SwitchingToward is not null ? "Switching" : engine.Inflight > 0 ? "Busy" :
                    engine.Healthy switch { true => "Ready", false => "Unavailable", _ => "Unknown" };
                rows.Add(new("engine/" + engine.Engine, "Engine", summary,
                    summary + $"\nSwitch target {Text(engine.SwitchingToward)}\nReported profile {Text(engine.ActiveProfile)}" +
                    $"   Context {Count(engine.ActiveContextWindow)}   Slots {Count(engine.ActiveSlots)}" +
                    string.Concat((engine.Requests ?? []).Select(RequestDetail)),
                    Cells: [Text(engine.Engine), phase, engine.Inflight.ToString(CultureInfo.InvariantCulture), Text(engine.ActiveProfile),
                        loaded, Text(engine.SwitchingToward), Count(engine.ActiveContextWindow), Count(engine.ActiveSlots)]));
            }
            foreach (var (model, depth) in gauges.QueueDepths.OrderByDescending(pair => pair.Value).ThenBy(pair => pair.Key, StringComparer.Ordinal))
                rows.Add(new("queue/" + model, "Queue", FormattableString.Invariant($"{Text(model)}  {depth} queued"),
                    "Global queue depth from status. Enter filters observed activity for " + Text(model), Queue: model,
                    Cells: [Text(model), depth.ToString(CultureInfo.InvariantCulture)]));
        }
        return rows.ToArray();
    }

    private static string FormatDispatch(QueueDispatchObservation report, bool historical = false)
    {
        var text = new StringBuilder();
        var label = historical ? "Queue advisory (recorded)" : "Queue advisory";
        text.Append(CultureInfo.InvariantCulture, $"\n{label} {Text(report.Reason)}  Scope {Text(report.Scope)}");
        if (report.AcceptedDrainScope is { } drain) text.Append(CultureInfo.InvariantCulture, $"\nAccepted drain {Text(drain)}");
        if (report.Alternatives is { } alternatives)
        {
            foreach (var alternative in alternatives.Take(8))
                if (alternative is not null)
                    text.Append($"\n  {Text(alternative.Engine, 80)}  {Text(alternative.State, 40)}" +
                        (alternative.State == "observed_ready" ? " (probe only)" : "") +
                        (alternative.Reason is { } reason ? $"  {Text(reason, 80)} ({Text(alternative.Scope, 80)})" : ""));
        }
        if (report.AlternativesTruncated || report.Alternatives?.Count > 8) text.Append("\n  Other alternatives omitted");
        return text.ToString();
    }

    private static string Count(long value) => value > 0 ? value.ToString(CultureInfo.InvariantCulture) : "unreported";

    internal static string Text(string? value, int max = 160)
    {
        if (string.IsNullOrEmpty(value)) return "—";
        var result = new StringBuilder(Math.Min(max + 1, value.Length));
        foreach (var rune in value.EnumerateRunes())
        {
            if (result.Length + rune.Utf16SequenceLength > max) { result.Append('…'); break; }
            if (Rune.GetUnicodeCategory(rune) is UnicodeCategory.Control or UnicodeCategory.Format
                or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator) result.Append(' ');
            else result.Append(rune);
        }
        return result.ToString();
    }
}
