using System.Text.Json.Serialization;

namespace Arboreal.InferenceRouter;

public sealed record ThreadPreviewRow(string ThreadId, string TicketId, string? Title, string Model, string State);
public sealed record ThreadPreviewDetail(string TicketId, string User, string Reply)
{
    public ThreadPreviewChoice[] Choices { get; init; } = [];
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool Omitted { get; init; }
}
public sealed record ThreadPreviewChoice(int Index, string Content, string Reasoning, ThreadPreviewToolCall[] ToolCalls)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool Truncated { get; init; }
}
public sealed record ThreadPreviewToolCall(int? Index, string? Id, string Name, string Arguments)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool Legacy { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool Truncated { get; init; }
}
public sealed record ThreadPreviewSnapshot(ThreadPreviewRow[] Threads, ThreadPreviewDetail? Detail);

// Keep one bounded projection per thread. Entries contain neither the original body nor the ticket.
internal sealed partial class ThreadPreviews
{
    internal const int Capacity = 64;
    private readonly Lock _gate = new();
    private readonly Dictionary<string, Entry> _threads = new(StringComparer.Ordinal);
    private readonly LinkedList<string> _order = new();

    internal void Start(RouterTicket ticket, string user)
    {
        lock (_gate)
        {
            if (_threads.ContainsKey(ticket.ThreadId)) _order.Remove(ticket.ThreadId);
            else if (_threads.Count == Capacity)
            {
                _threads.Remove(_order.Last!.Value);
                _order.RemoveLast();
            }
            var row = new ThreadPreviewRow(WireText.Ident(ticket.ThreadId), ticket.Id,
                ticket.ThreadTitle is { } title ? WireText.Ident(title) : null,
                WireText.Ident(ticket.Model), ticket.State.ToString());
            _threads[ticket.ThreadId] = new(row, user);
            _order.AddFirst(ticket.ThreadId);
        }
    }

    internal void UpdateState(RouterTicket ticket)
    {
        lock (_gate)
        {
            if (!_threads.TryGetValue(ticket.ThreadId, out var entry) || entry.Row.TicketId != ticket.Id) return;
            entry.Row = entry.Row with { State = ticket.State.ToString() };
            if (ticket.State is TicketState.Completed or TicketState.Cancelled or TicketState.Failed)
                lock (entry) entry.Closed = true;
        }
    }

    internal void Observe(RouterTicket ticket, ReadOnlySpan<byte> batch)
    {
        Entry? entry;
        lock (_gate)
            if (!_threads.TryGetValue(ticket.ThreadId, out entry) || entry.Row.TicketId != ticket.Id) return;
        // The relay supplies complete blocks from one upstream pump in publication order.
        ObserveBatch(entry, batch);
    }

    internal ThreadPreviewSnapshot Snapshot(string? ticket)
    {
        lock (_gate)
        {
            var rows = new ThreadPreviewRow[_order.Count];
            ThreadPreviewDetail? detail = null;
            int i = 0;
            foreach (string id in _order)
            {
                var entry = _threads[id];
                rows[i++] = entry.Row;
                if (ticket == entry.Row.TicketId || (ticket is null && i == 1))
                    lock (entry) detail = entry.Snapshot();
            }
            return new(rows, detail);
        }
    }
}
