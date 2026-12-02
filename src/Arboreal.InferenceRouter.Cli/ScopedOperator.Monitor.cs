using System.Globalization;
using System.Net;
using System.Text.Json;
using Arboreal.InferenceRouter.Monitoring;
using Arboreal.InferenceRouter.Server;

namespace Arboreal.InferenceRouter.Cli;

internal static partial class ScopedOperator
{
    internal sealed record Selection(string? Ticket, string? Model);

    // The UI and poller access this state under the same monitor lock.
    internal sealed class MonitorView(string? ticket)
    {
        internal Selection Selected { get; private set; } = new(ticket, null);
        internal TopFrame Current { get; private set; } = Empty("Checking read enrollment");

        internal void Select(string? target, string? model)
        {
            Selected = new(target, model);
            Current = Current with { Caption = "AIR | Scoped activity", TicketDetail = null, Events = new(Current.Events.ColumnNames, []),
                Rows = new(null, Current.Rows.Gauges, []), Filtered = target is not null || model is not null,
                Scope = target is null ? "Reading selected group activity…" : $"Reading ticket {target}…" };
        }

        internal void Publish(Selection requested, TopFrame next)
        {
            if (!ReferenceEquals(Selected, requested)) return;
            Current = next with { Engines = next.Engines.ReuseIfUnchanged(Current.Engines),
                Queues = next.Queues.ReuseIfUnchanged(Current.Queues), Events = next.Events.ReuseIfUnchanged(Current.Events),
                Threads = next.Threads.ReuseIfUnchanged(Current.Threads), Hosts = next.Hosts.ReuseIfUnchanged(Current.Hosts) };
        }

        internal void Revoke()
        {
            Selected = new(null, null);
            Current = Empty("Scoped operator read unavailable");
        }
    }

    private static async Task<int> MonitorAsync(string path, Binding binding, string? ticket, CancellationToken ct)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var gate = new Lock();
        var view = new MonitorView(ticket);
        var history = new Queue<RouterEvent>(128);
        bool denied = false;
        long cursor = 0;
        var polling = PollAsync();
        try
        {
            TopScreen.Run(() => { lock (gate) return view.Current; }, row => Select(row.Ticket, row.Queue), () => Select(null, null),
                ticket is not null, static (_, _) => { }, scoped: true, stopped: () => { lock (gate) return denied || stop.IsCancellationRequested; });
        }
        finally
        {
            await stop.CancelAsync().ConfigureAwait(false);
            await polling.ConfigureAwait(false);
        }
        if (!denied) return 0;
        Console.Error.WriteLine("Scoped operator read unavailable.");
        return 1;

        void Select(string? target, string? queue)
        {
            lock (gate) view.Select(target, queue);
        }

        async Task PollAsync()
        {
            try
            {
                while (!stop.IsCancellationRequested)
                {
                    Selection selection;
                    lock (gate) selection = view.Selected;
                    var batch = new List<RouterEvent>();
                    var snapshot = await ReadAsync(path, binding, selection.Ticket, stop.Token, (client, token) =>
                        ObserveAsync(client, cursor, batch, token)).ConfigureAwait(false);
                    lock (gate)
                    {
                        if (!ReferenceEquals(view.Selected, selection)) continue;
                        foreach (var e in batch)
                        {
                            if (history.Count == 128) history.Dequeue();
                            history.Enqueue(e);
                            cursor = e.Seq;
                        }
                        view.Publish(selection, Frame(snapshot, history, selection.Model));
                    }
                    await Task.Delay(TimeSpan.FromSeconds(1), stop.Token).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
            catch (Exception e) when (Unavailable(e))
            {
                lock (gate)
                {
                    history.Clear();
                    view.Revoke();
                    denied = true;
                }
            }
        }
    }

    private static async Task ObserveAsync(HttpClient client, long cursor, List<RouterEvent> batch, CancellationToken ct)
    {
        var path = new Uri(FormattableString.Invariant($"admin/events?since={cursor}"), UriKind.Relative);
        using var reply = await client.GetAsync(path, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        if (reply.StatusCode != HttpStatusCode.OK || reply.Headers.CacheControl?.NoStore != true ||
            reply.Content.Headers.ContentType?.MediaType != "text/event-stream") throw new InvalidDataException();
        using var stream = await reply.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using var window = CancellationTokenSource.CreateLinkedTokenSource(ct);
        window.CancelAfter(TimeSpan.FromMilliseconds(250));
        try
        {
            await foreach (var item in MonitorEventReader.ReadAsync(stream, window.Token).ConfigureAwait(false))
            {
                if (item.Seq <= cursor || string.IsNullOrEmpty(item.Kind) ||
                    item.TicketId is not null && !ProtectedIngressProtocol.IsTicket(item.TicketId)) throw new InvalidDataException();
                cursor = item.Seq;
                batch.Add(item);
                if (batch.Count == 64) return;
            }
            throw new EndOfStreamException();
        }
        catch (OperationCanceledException) when (window.IsCancellationRequested && !ct.IsCancellationRequested) { }
    }

    private static TopFrame Empty(string caption)
    {
        var table = new TopTable(["Scope"], []);
        return new(caption, new(null, [], []), table, table, table, caption, null, false, table, null, table, caption);
    }

    private static TopFrame Frame(OperatorReadback view, Queue<RouterEvent> history, string? model)
    {
        var gauges = view.Gauges;
        var engines = Array(gauges, "Engines").Select(e =>
        {
            var name = AirTop.Text(String(e, "Engine"));
            var count = Count(e, "Inflight");
            return new TopRow(name, "Engine", name, $"Engine {name}\nGroup in flight {count}", Cells: [name, count]);
        }).ToArray();
        var queueMap = Field(gauges, "QueueDepths");
        if (queueMap.ValueKind != JsonValueKind.Object) throw new InvalidDataException();
        var queues = queueMap.EnumerateObject().Select(q =>
        {
            var name = AirTop.Text(q.Name);
            var count = Count(queueMap, q.Name);
            return new TopRow(name, "Queue", name, $"Model {name}\nGroup queued {count}", Queue: q.Name, Cells: [name, count]);
        }).ToArray();
        var threads = Array(gauges, "Threads").Select(t =>
        {
            var name = AirTop.Text(String(t, "ThreadId"));
            return new TopRow(name, "Thread", name, $"Thread {name}\nGroup counters. Thread previews are unavailable in this scope.",
                Cells: [name, Count(t, "Enqueued"), Count(t, "Completed")]);
        }).ToArray();
        var events = history.Reverse().Where(e => (view.Ticket is null || view.Ticket.Id == e.TicketId) &&
            (model is null || RouterMonitor.ReportedModel(model) == e.Model)).Select(e =>
        {
            var time = e.Timestamp.UtcDateTime.ToString("HH:mm:ss", CultureInfo.InvariantCulture);
            var kind = AirTop.Text(e.Kind);
            string[] cells = [time, kind, AirTop.Text(e.Engine), AirTop.Text(e.TicketId), AirTop.Text(e.Model)];
            return new TopRow(e.Seq.ToString(CultureInfo.InvariantCulture), "Event", kind, string.Join("  ", cells),
                Ticket: e.TicketId, Cells: cells);
        }).ToArray();
        var funding = Display(view with { Ticket = null });
        var ledger = new TopRow("funding", "Ledger", "Group funding", funding);
        const string scope = "Recent group activity. Enter on an event to inspect its ticket.";
        var caption = "AIR | " + (view.Ticket is { } ticket ? $"Ticket {ticket.Id} | " : "") + "Scoped group " + view.Group;
        return new(caption, new(null, engines, events), new(["Engine", "Group in flight"], engines),
            new(["Model", "Group queued"], queues), new(["UTC", "Event", "Engine", "Ticket", "Model"], events), scope,
            view.Ticket is not null ? Display(view, receiptFirst: true) : null, model is not null || view.Ticket is not null,
            new(["Thread", "Enqueued", "Completed"], threads), null, new(["Funding"], [ledger]), funding);

        static JsonElement.ArrayEnumerator Array(JsonElement data, string key) =>
            Field(data, key) is { ValueKind: JsonValueKind.Array } field ? field.EnumerateArray() : throw new InvalidDataException();
        static string Count(JsonElement data, string key) => Integer(data, key)?.ToString(CultureInfo.InvariantCulture) ?? "unknown";
    }
}
