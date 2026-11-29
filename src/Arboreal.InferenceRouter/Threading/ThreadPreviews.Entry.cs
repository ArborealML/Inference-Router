using System.Buffers;
using System.Text;

namespace Arboreal.InferenceRouter;

internal sealed partial class ThreadPreviews
{
    private const int TextBytes = 16_384;
    private const int PrimaryReplyBytes = 8_192;
    private const int PrimaryReasoningBytes = 2_048;
    private const int AlternateFieldBytes = 384;
    private const int AlternateChoices = 3;
    private const int ToolNameBytes = 128;
    private const int ToolArgumentsBytes = 512;
    private const int ToolBytes = ToolNameBytes + ToolArgumentsBytes;
    private const int AlternatesStart = PrimaryReplyBytes + PrimaryReasoningBytes;
    private const int ToolsStart = AlternatesStart + 2 * AlternateFieldBytes * AlternateChoices;
    private const int MaxTools = (TextBytes - ToolsStart) / ToolBytes;

    private sealed class Entry
    {
        private readonly byte[] _bytes = new byte[TextBytes];
        private readonly Choice _primary;
        private readonly string _user;
        private List<Choice>? _alternates;
        private List<Call>? _tools;
        internal ThreadPreviewRow Row;
        internal bool Closed;
        internal bool Omitted;

        internal Entry(ThreadPreviewRow row, string user)
        {
            Row = row;
            _user = user;
            _primary = new(0, new TextTail(_bytes));
        }

        // Plain reply streams use the full existing allowance. Structured previews
        // partition the same storage so one growing field cannot erase the others.
        private void PrepareStructured()
        {
            if (_primary.Reasoning is not null) return;
            _primary.Content.ReduceCapacity(PrimaryReplyBytes);
            _primary.Reasoning = new TextTail(_bytes.AsMemory(PrimaryReplyBytes, PrimaryReasoningBytes));
        }

        private Choice? FindChoice(int index)
        {
            if (index == 0) return _primary;
            if (_alternates is not null)
                foreach (var choice in _alternates)
                    if (choice.Index == index) return choice;
            return null;
        }

        private Choice? AddChoice(int index)
        {
            if (FindChoice(index) is { } existing) return existing;
            _alternates ??= new List<Choice>(AlternateChoices);
            if (_alternates.Count == AlternateChoices)
            {
                Omitted = true;
                return null;
            }
            PrepareStructured();
            var start = AlternatesStart + _alternates.Count * 2 * AlternateFieldBytes;
            var choice = new Choice(index, new TextTail(_bytes.AsMemory(start, AlternateFieldBytes)))
            {
                Reasoning = new TextTail(_bytes.AsMemory(start + AlternateFieldBytes, AlternateFieldBytes)),
            };
            _alternates.Add(choice);
            return choice;
        }

        internal void AppendChoice(int index, ReadOnlySpan<byte> text, bool reasoning)
        {
            if (text.IsEmpty || AddChoice(index) is not { } choice) return;
            if (reasoning) PrepareStructured();
            (reasoning ? choice.Reasoning! : choice.Content).Append(text);
        }

        internal Call? ResolveCall(int choice, int? index, string? id, bool legacy)
        {
            Call? indexed = null;
            Call? identified = null;
            if (_tools is not null)
                foreach (var call in _tools)
                {
                    if (call.Choice != choice || call.Legacy != legacy) continue;
                    if (legacy) return call;
                    if (index is not null && call.Index == index) indexed = call;
                    if (id is not null && call.Id == id) identified = call;
                }
            if ((indexed is not null && identified is not null && indexed != identified) ||
                (indexed?.Id is { } establishedId && id is not null && establishedId != id) ||
                (identified?.Index is { } establishedIndex && index is not null && establishedIndex != index))
            {
                Omitted = true;
                return null;
            }
            if ((indexed ?? identified) is { } known)
            {
                known.Index ??= index;
                known.Id ??= id;
                return known;
            }

            _tools ??= new List<Call>(MaxTools);
            if (_tools.Count == MaxTools || AddChoice(choice) is null)
            {
                Omitted = true;
                return null;
            }
            PrepareStructured();
            var start = ToolsStart + _tools.Count * ToolBytes;
            var added = new Call(choice, index, id, legacy, new TextTail(_bytes.AsMemory(start, ToolNameBytes)),
                new TextTail(_bytes.AsMemory(start + ToolNameBytes, ToolArgumentsBytes)));
            _tools.Add(added);
            return added;
        }

        internal ThreadPreviewDetail Snapshot()
        {
            var reply = _primary.Content.Read();
            if (_primary.Reasoning is null) return new(Row.TicketId, _user, reply) { Omitted = Omitted };
            var choices = new ThreadPreviewChoice[1 + (_alternates?.Count ?? 0)];
            choices[0] = ReadChoice(_primary, reply);
            for (int i = 1; i < choices.Length; i++)
            {
                var alternative = _alternates![i - 1];
                choices[i] = ReadChoice(alternative, alternative.Content.Read());
            }
            return new(Row.TicketId, _user, reply) { Choices = choices, Omitted = Omitted };
        }

        private ThreadPreviewChoice ReadChoice(Choice choice, string content)
        {
            var tools = new List<ThreadPreviewToolCall>();
            if (_tools is not null)
                foreach (var call in _tools)
                    if (call.Choice == choice.Index && (call.Name.HasText || call.Arguments.HasText))
                        tools.Add(new(call.Index, call.Id, call.Name.Read(), call.Arguments.Read())
                        {
                            Legacy = call.Legacy,
                            Truncated = call.Name.Truncated || call.Arguments.Truncated,
                        });
            return new(choice.Index, content, choice.Reasoning!.Read(), tools.ToArray())
            {
                Truncated = choice.Content.Truncated || choice.Reasoning.Truncated,
            };
        }
    }

    private sealed class Choice(int index, TextTail content)
    {
        internal readonly int Index = index;
        internal readonly TextTail Content = content;
        internal TextTail? Reasoning;
    }

    private sealed class Call(int choice, int? index, string? id, bool legacy, TextTail name, TextTail arguments)
    {
        internal readonly int Choice = choice;
        internal readonly bool Legacy = legacy;
        internal int? Index = index;
        internal string? Id = id;
        internal readonly TextTail Name = name;
        internal readonly TextTail Arguments = arguments;
    }

    private sealed class TextTail(Memory<byte> storage)
    {
        private Memory<byte> _buffer = storage;
        private int _end;
        private int _length;
        internal bool Truncated { get; private set; }
        internal bool HasText => _length > 0;

        internal void Append(ReadOnlySpan<byte> bytes)
        {
            var buffer = _buffer.Span;
            if (bytes.Length > buffer.Length - _length) Truncated = true;
            if (bytes.Length > buffer.Length) bytes = bytes[^buffer.Length..];
            int first = Math.Min(bytes.Length, buffer.Length - _end);
            bytes[..first].CopyTo(buffer[_end..]);
            bytes[first..].CopyTo(buffer);
            _length = Math.Min(buffer.Length, _length + bytes.Length);
            _end = (_end + bytes.Length) % buffer.Length;
        }

        internal void ReduceCapacity(int capacity)
        {
            int retained = Math.Min(capacity, _length);
            if (_end != _length || retained < _length)
            {
                var temporary = ArrayPool<byte>.Shared.Rent(retained);
                try
                {
                    CopyTail(temporary.AsSpan(0, retained));
                    temporary.AsSpan(0, retained).CopyTo(_buffer.Span);
                }
                finally { ArrayPool<byte>.Shared.Return(temporary, clearArray: true); }
            }
            Truncated |= retained < _length;
            _length = retained;
            _end = retained % capacity;
            _buffer = _buffer[..capacity];
        }

        internal string Read()
        {
            if (!Truncated) return Encoding.UTF8.GetString(_buffer.Span[.._length]);
            var tail = new byte[_length];
            CopyTail(tail);
            int start = 0;
            while (start < tail.Length && (tail[start] & 0xc0) == 0x80) start++;
            return "…" + Encoding.UTF8.GetString(tail.AsSpan(start));
        }

        private void CopyTail(Span<byte> destination)
        {
            var source = _buffer.Span;
            int start = (_end + source.Length - destination.Length) % source.Length;
            int first = Math.Min(destination.Length, source.Length - start);
            source.Slice(start, first).CopyTo(destination);
            source[..(destination.Length - first)].CopyTo(destination[first..]);
        }
    }
}
