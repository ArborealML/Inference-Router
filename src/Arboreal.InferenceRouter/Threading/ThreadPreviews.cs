using System.Buffers;
using System.Text;
using System.Text.Json;

namespace Arboreal.InferenceRouter;

public sealed record ThreadPreviewRow(string ThreadId, string TicketId, string? Title, string Model, string State);
public sealed record ThreadPreviewDetail(string TicketId, string User, string Reply);
public sealed record ThreadPreviewSnapshot(ThreadPreviewRow[] Threads, ThreadPreviewDetail? Detail);

// Keep one bounded reply tail per thread. Entries contain neither the original body nor the ticket.
internal sealed class ThreadPreviews
{
    internal const int Capacity = 64;
    private const int ReplyBytes = 16384;
    private readonly Lock _gate = new();
    private readonly Dictionary<string, Entry> _threads = new(StringComparer.Ordinal);
    private readonly LinkedList<string> _order = new();

    private sealed class Entry(ThreadPreviewRow row, string user)
    {
        internal ThreadPreviewRow Row = row;
        internal readonly string User = user;
        internal readonly byte[] Bytes = new byte[ReplyBytes];
        internal int End, Length;
        internal bool Truncated;

        internal void Append(ReadOnlySpan<byte> bytes)
        {
            if (bytes.Length > ReplyBytes - Length) Truncated = true;
            if (bytes.Length > ReplyBytes) bytes = bytes[^ReplyBytes..];
            int first = Math.Min(bytes.Length, ReplyBytes - End);
            bytes[..first].CopyTo(Bytes.AsSpan(End));
            bytes[first..].CopyTo(Bytes);
            Length = Math.Min(ReplyBytes, Length + bytes.Length);
            End = (End + bytes.Length) % ReplyBytes;
        }

        internal string Read()
        {
            if (!Truncated) return Encoding.UTF8.GetString(Bytes, 0, Length);
            var tail = new byte[Length];
            Bytes.AsSpan(End).CopyTo(tail);
            Bytes.AsSpan(0, End).CopyTo(tail.AsSpan(Length - End));
            int i = 0;
            while (i < tail.Length && (tail[i] & 0xc0) == 0x80) i++;
            return "…" + Encoding.UTF8.GetString(tail.AsSpan(i));
        }
    }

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
            if (_threads.TryGetValue(ticket.ThreadId, out var entry) && entry.Row.TicketId == ticket.Id)
                entry.Row = entry.Row with { State = ticket.State.ToString() };
    }

    internal void Observe(RouterTicket ticket, ReadOnlySpan<byte> batch)
    {
        Entry? entry;
        lock (_gate)
            if (!_threads.TryGetValue(ticket.ThreadId, out entry) || entry.Row.TicketId != ticket.Id) return;
        // Keep the single-data-line path borrowed. Join multiline SSE fields only when necessary.
        ReadOnlySpan<byte> first = default;
        ArrayBufferWriter<byte>? joined = null;
        bool hasData = false;
        while (!batch.IsEmpty)
        {
            int end = batch.IndexOfAny((byte)'\n', (byte)'\r');
            if (end < 0) break;
            var line = batch[..end];
            bool crlf = batch[end..].StartsWith("\r\n"u8);
            batch = batch[(end + (crlf ? 2 : 1))..];
            if (line.IsEmpty)
            {
                if (hasData) ObserveEvent(entry, joined is null ? first : joined.WrittenSpan);
                hasData = false;
                joined = null;
            }
            else if (line.StartsWith("data:"u8) || line.SequenceEqual("data"u8))
            {
                var value = line.Length > 4 ? line[5..] : default;
                if (!value.IsEmpty && value[0] == (byte)' ') value = value[1..];
                if (!hasData) first = value;
                else
                {
                    if (joined is null)
                    {
                        joined = new ArrayBufferWriter<byte>();
                        joined.Write(first);
                    }
                    joined.Write("\n"u8);
                    joined.Write(value);
                }
                hasData = true;
            }
        }
    }

    private static void ObserveEvent(Entry entry, ReadOnlySpan<byte> data)
    {
        try
        {
            var r = new Utf8JsonReader(data);
            if (!r.Read() || !Property(ref r, "choices"u8) || r.TokenType != JsonTokenType.StartArray ||
                !r.Read() || !Property(ref r, "delta"u8) || !Property(ref r, "content"u8) ||
                r.TokenType != JsonTokenType.String) return;
            if (!r.ValueIsEscaped)
            {
                lock (entry) entry.Append(r.ValueSpan);
                return;
            }
            var rented = ArrayPool<byte>.Shared.Rent(r.ValueSpan.Length);
            try
            {
                int count = r.CopyString(rented);
                lock (entry) entry.Append(rented.AsSpan(0, count));
            }
            finally { ArrayPool<byte>.Shared.Return(rented, clearArray: true); }
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException) { /* Preview is best effort. */ }
    }

    private static bool Property(ref Utf8JsonReader reader, ReadOnlySpan<byte> name)
    {
        if (reader.TokenType != JsonTokenType.StartObject) return false;
        while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
        {
            bool match = reader.ValueTextEquals(name);
            if (!reader.Read()) return false;
            if (match) return true;
            reader.Skip();
        }
        return false;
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
                    lock (entry) detail = new(entry.Row.TicketId, entry.User, entry.Read());
            }
            return new(rows, detail);
        }
    }
}
