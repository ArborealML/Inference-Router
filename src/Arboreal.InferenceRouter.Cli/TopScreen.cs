using Terminal.Gui.App;
using Terminal.Gui.Input;
using Terminal.Gui.Text;
using Terminal.Gui.ViewBase;
using Terminal.Gui.Views;

namespace Arboreal.InferenceRouter.Cli;

internal sealed record TopRow(string Id, string Kind, string Summary, string Detail, string? Ticket = null,
    string? Queue = null, string? PreviewTicket = null, string[]? Cells = null);
// Each frame owns its rows. The producer never mutates them after publication.
internal sealed record TopFrame(string Caption, TopRows Rows, TopTable Engines, TopTable Queues, TopTable Events,
    string Scope, string? TicketDetail, bool Filtered, TopTable Threads, string? PreviewError, TopTable Hosts, string HostsMessage);

// TableView asks for visible cells by index. A feed event only replaces the small history
// suffix. Every engine and queue remains reachable without rebuilding the gauge rows.
internal sealed class TopRows(TopRow? followed, TopRow[] gauges, TopRow[] activity) : ITableSource, IReadOnlyList<TopRow>
{
    internal TopRow? Followed { get; } = followed;
    internal TopRow[] Gauges { get; } = gauges;
    internal TopRow[] Activity { get; } = activity;
    public int Count => (Followed is null ? 0 : 1) + Gauges.Length + Activity.Length;
    public int Rows => Count;
    public int Columns => 2;
    public string[] ColumnNames { get; } = ["View", "Observation"];
    public object this[int row, int col] => col == 0 ? this[row].Kind : this[row].Summary;
    public TopRow this[int index]
    {
        get
        {
            if (Followed is not null && index-- == 0) return Followed;
            return index < Gauges.Length ? Gauges[index] : Activity[index - Gauges.Length];
        }
    }
    public IEnumerator<TopRow> GetEnumerator()
    {
        for (int i = 0; i < Count; i++) yield return this[i];
    }
    System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();

    internal bool Matches(TopRows other) => Followed == other.Followed && ReferenceEquals(Gauges, other.Gauges)
        && Activity.AsSpan().SequenceEqual(other.Activity);
    internal int Find(string? id, int at)
    {
        if (id is null) return 0;
        if (at >= 0 && at < Count && string.Equals(this[at].Id, id, StringComparison.Ordinal)) return at;
        for (int i = 0; i < Count; i++)
            if (string.Equals(this[i].Id, id, StringComparison.Ordinal)) return i;
        return 0;
    }
}

internal sealed class TopTable(string[] headers, TopRow[] items) : ITableSource
{
    public int Rows => items.Length;
    public int Columns => headers.Length;
    public string[] ColumnNames => headers;
    public object this[int row, int col] => items[row].Cells is { } cells ? cells[col] : col == 0 ? items[row].Summary : "";
    internal TopRow? At(int index) => index >= 0 && index < Rows ? items[index] : null;

    internal TopTable ReuseIfUnchanged(TopTable previous)
    {
        if (Rows != previous.Rows || !ColumnNames.AsSpan().SequenceEqual(previous.ColumnNames)) return this;
        for (int i = 0; i < Rows; i++)
        {
            var prior = previous.At(i)!;
            var current = items[i];
            if (prior with { Cells = current.Cells } != current ||
                !prior.Cells.AsSpan().SequenceEqual(current.Cells)) return this;
        }
        return previous;
    }

    internal int Locate(string? id, int previous)
    {
        if (At(previous)?.Id == id && previous >= 0 && previous < Rows) return previous;
        int found = Array.FindIndex(items, r => r.Id == id);
        return found >= 0 ? found : Math.Clamp(previous, 0, Math.Max(0, Rows - 1));
    }
}

internal static class TopScreen
{
    private const int ThreadsPage = 3;
    private const int HostsPage = 4;

    internal static void Run(Func<TopFrame> read, Action<TopRow> open, Action back, bool follow, Action<bool, string?> watch,
        bool scoped = false, Func<bool>? stopped = null)
    {
        using var app = Application.Create();
        app.Init();
        using var window = new Window { Title = "AIR monitor" };
        using var table = new TableView { Y = 1, Width = Dim.Fill(), Height = Dim.Percent(60), FullRowSelect = true, MultiSelect = false };
        table.Style.AlwaysShowHeaders = true;
        using var detail = new ListView { Y = Pos.Bottom(table), Width = Dim.Fill(), Height = Dim.Fill(1) };
        using var help = new Label { Y = Pos.AnchorEnd(1), Width = Dim.Fill(),
            Text = "←/→ tabs  ↑/↓ rows  Enter inspect  Tab details  Esc back  q quit" };
        window.Add(table, detail, help);
        string[] titles = scoped ? ["Engines", "Queues", "Activity", "Threads", "Funding"] : ["Engines", "Queues", "Events", "Threads", "Hosts"];
        var labels = new Label[titles.Length];
        var positions = new (string? Id, int Row, int Top, int Column)[titles.Length];
        int page = follow ? 2 : 0;
        TopFrame frame = read();
        TopFrame? drawn = null;
        bool updating = false;
        string? lastDetail = null;
        int lastWidth = 0;
        string? lastPreviewTicket = null;
        string? lastHost = null;
        int lastHostHeight = 0;
        int Row() => table.Value?.SelectedCell.Y ?? 0;
        TopRow? Selected() => (table.Table as TopTable)?.At(Row());

        void ShowDetail()
        {
            if (updating) return;
            int i = page;
            var selected = Selected();
            string? ticket = i == ThreadsPage ? selected?.PreviewTicket : null;
            string? host = i == HostsPage ? selected?.Id : null;
            if (!scoped) watch(i == ThreadsPage, ticket);
            string text = selected?.Detail ?? (i switch
            {
                1 => "No queued requests.",
                2 => "No observed events.",
                ThreadsPage => scoped ? "No group threads reported. Thread previews are unavailable in this scope." : "No streamed chat requests yet.",
                HostsPage => frame.HostsMessage,
                _ => "Waiting for engine status.",
            });
            if (i == ThreadsPage && frame.PreviewError is { } error) text = "Preview unavailable (" + error + ")\n" + text;
            if (i == 2) text = (frame.TicketDetail is { } ticketDetail ? ticketDetail + "\n" : "") + frame.Scope + "\n" + text;
            int width = Math.Max(1, detail.Viewport.Width - 1);
            int height = Math.Max(1, detail.Viewport.Height);
            if (width == lastWidth && string.Equals(text, lastDetail, StringComparison.Ordinal) &&
                host == lastHost && (i != HostsPage || height == lastHostHeight)) return;
            lastWidth = width;
            lastDetail = text;
            int priorHeight = lastHostHeight;
            lastHostHeight = height;
            var lines = text.Split('\n').SelectMany(line => TextFormatter.WordWrapText(line, width)).ToArray();
            var priorLine = detail.SelectedItem;
            int priorTop = detail.Viewport.Y;
            bool preservePreview = ticket is not null && ticket == lastPreviewTicket && detail.HasFocus;
            bool preserveHost = host is not null && host == lastHost;
            lastPreviewTicket = ticket;
            lastHost = host;
            updating = true;
            try
            {
                detail.SetSource<string>(new(lines));
                if (i == HostsPage && lines.Length > 0)
                {
                    int line = preserveHost ? Math.Clamp(priorLine ?? 0, 0, lines.Length - 1) : 0;
                    int maxTop = Math.Max(0, lines.Length - height);
                    int top = preserveHost ? Math.Clamp(priorTop, 0, maxTop) : 0;
                    if (preserveHost && priorLine is { } previous && previous >= priorTop && previous - priorTop < priorHeight)
                        top = Math.Clamp(top, Math.Max(0, line - height + 1), Math.Min(line, maxTop));
                    detail.SelectedItem = line;
                    detail.ScrollVertical(top - detail.Viewport.Y);
                }
                else if (ticket is not null && lines.Length > 0)
                {
                    if (preservePreview) detail.SelectedItem = Math.Clamp(priorLine ?? 0, 0, lines.Length - 1);
                    else detail.MoveEnd(false);
                }
            }
            finally { updating = false; }
        }
        void RememberPosition() =>
            positions[page] = (Selected()?.Id, Row(), table.RowOffset, table.ColumnOffset);

        TopTable CurrentTable() => page switch
        {
            0 => frame.Engines,
            1 => frame.Queues,
            2 => frame.Events,
            HostsPage => frame.Hosts,
            _ => frame.Threads,
        };

        void RenderTable()
        {
            var source = CurrentTable();
            var position = positions[page];
            updating = true;
            table.Table = source;
            if (source.Rows > 0)
            {
                int next = page == 2 && position.Row == 0 ? 0 : source.Locate(position.Id, position.Row);
                table.SetSelection(0, next, false);
                table.RowOffset = Math.Clamp(position.Top + next - position.Row, 0, source.Rows - 1);
                table.ColumnOffset = position.Column;
            }
            table.Update();
            updating = false;
            ShowDetail();
        }
        void SelectPage(int next)
        {
            RememberPosition();
            page = next;
            for (int i = 0; i < labels.Length; i++)
                labels[i].Text = i == page ? "[" + titles[i] + "]" : titles[i];
            RenderTable();
            table.SetFocus();
        }
        for (int i = 0; i < titles.Length; i++)
        {
            int target = i;
            var label = new Label { X = i * 11, Width = 11, Height = 1 };
            label.MouseEvent += (_, mouse) =>
            {
                if (!mouse.IsSingleClicked) return;
                SelectPage(target);
                mouse.Handled = true;
            };
            labels[i] = label;
            window.Add(label);
        }
        bool Draw()
        {
            frame = read();
            if (stopped?.Invoke() == true) app.RequestStop();
            if (ReferenceEquals(frame, drawn)) return true;
            drawn = frame;
            window.Title = frame.Caption;
            var source = CurrentTable();
            if (!ReferenceEquals(table.Table, source))
            {
                RememberPosition();
                RenderTable();
            }
            else ShowDetail();
            return true;
        }
        detail.ViewportChanged += (_, _) => ShowDetail();
        table.ValueChanged += (_, _) => ShowDetail();
        int returnPage = 0;
        app.Keyboard.KeyDown += (_, key) =>
        {
            int i = page;
            if (key == Key.Q || key == Key.C.WithCtrl) app.RequestStop();
            else if (key == Key.CursorLeft || key == Key.CursorRight)
                SelectPage((i + (key == Key.CursorRight ? 1 : titles.Length - 1)) % titles.Length);
            else if (key == Key.CursorUp || key == Key.CursorDown)
            {
                bool down = key == Key.CursorDown;
                if (detail.HasFocus)
                {
                    if (down) detail.MoveDown(false);
                    else detail.MoveUp(false);
                }
                else if (table.Table is { Rows: > 0 } source)
                {
                    table.SetSelection(0, Math.Clamp(Row() + (down ? 1 : -1), 0, source.Rows - 1), false);
                    table.EnsureCursorIsVisible();
                }
            }
            else if (key == Key.Tab || key == Key.Tab.WithShift)
            {
                if (detail.HasFocus) table.SetFocus();
                else detail.SetFocus();
            }
            else if (key == Key.Enter && !detail.HasFocus && Selected() is { } row)
            {
                if (row.Queue is not null || row.Ticket is not null)
                {
                    if (!frame.Filtered || row.Queue is not null) returnPage = i;
                    open(row);
                    Draw();
                    SelectPage(2);
                }
                else detail.SetFocus();
            }
            else if (key == Key.Esc)
            {
                if (detail.HasFocus) table.SetFocus();
                else if (i == 2 && frame.Filtered)
                {
                    back();
                    Draw();
                    if (!frame.Filtered) SelectPage(returnPage);
                }
            }
            else return;
            key.Handled = true;
        };
        Draw();
        SelectPage(follow ? 2 : 0);
        app.AddTimeout(TimeSpan.FromMilliseconds(200), Draw);
        app.Run(window);
    }
}
