using System.Net;
using System.Text;
using Arboreal.InferenceRouter.Cli;
using Arboreal.InferenceRouter.Monitoring;

namespace Arboreal.InferenceRouter.Tests;

public sealed class AirTopTests
{
    [Fact]
    public async Task QueueFilterAndTicketDrillDownPreserveIdentity()
    {
        using var handler = new Fixture();
        using var http = new HttpClient(handler) { BaseAddress = new Uri("http://monitor.test") };
        using var monitor = new RouterMonitor(http);
        await monitor.RefreshAsync(CancellationToken.None);
        monitor.Observe(new RouterEvent { Seq = 1, Kind = "queued", TicketId = "same", Model = "cold" }, false);
        monitor.Observe(new RouterEvent { Seq = 2, Kind = "queued", TicketId = "other", Model = "hot" }, false);
        var top = new AirTop(monitor);
        var engine = Assert.Single(top.Read().Rows, r => r.Kind == "Engine");
        Assert.Contains("loaded hot", engine.Summary, StringComparison.Ordinal);
        Assert.Contains("target cold", engine.Summary, StringComparison.Ordinal);
        Assert.Contains("Slots unreported", engine.Detail, StringComparison.Ordinal);
        Assert.DoesNotContain('\u001b', engine.Detail);
        var queue = Assert.Single(top.Read().Rows, r => r.Kind == "Queue");
        Assert.Contains("8 queued", queue.Summary, StringComparison.Ordinal);
        top.Open(queue);
        var activity = Assert.Single(top.Read().Rows, r => r.Kind == "Activity");
        top.Open(activity);
        await monitor.RefreshAsync(CancellationToken.None);
        Assert.Contains("same  unknown or expired", top.Read().Rows[0].Summary, StringComparison.Ordinal);
        Assert.Contains("ticket same", Assert.Single(top.Read().Rows, r => r.Kind == "History").Summary, StringComparison.Ordinal);
        top.Open(queue);
        Assert.Null(monitor.Snapshot().TicketId);
        Assert.Contains("reported model cold", Assert.Single(top.Read().Rows, r => r.Kind == "History").Summary, StringComparison.Ordinal);
        Assert.Single(top.Read().Rows, r => r.Kind == "Activity");
        top.Back();
        Assert.Equal(2, top.Read().Rows.Count(r => r.Kind == "Activity"));
    }

    [Fact]
    public void LongQueueNamesUseTheSameReportingKeyAsEvents()
    {
        using var http = new HttpClient();
        using var monitor = new RouterMonitor(http);
        string longName = new('m', 180);
        var ring = new EventRing();
        ring.Append(new RouterEvent { Kind = "queued", Model = longName, TicketId = "ticket" });
        var e = Assert.Single(ring.Replay(0));
        Assert.NotEqual(longName, e.Model);
        monitor.Observe(e, false);
        var top = new AirTop(monitor);
        top.Open(new("queue", "Queue", "model", "detail", Queue: longName));
        Assert.Equal("ticket", Assert.Single(top.Read().Rows, r => r.Kind == "Activity").Ticket);
    }

    [Fact]
    public async Task WaitAlternativesAreAdvisoryBoundedAndSanitizedInTicketAndHistory()
    {
        const string dispatch = """
            {"ObservationId":17,"Reason":"lifecycle_group_draining","Scope":"gpu\u001b","AcceptedDrainScope":"gpu",
            "Alternatives":[{"Engine":"two\u001b","State":"observed_ready","Reason":"route_admission_wait","Scope":"two"},
            {"Engine":"three","State":"not_evaluated"}],"AlternativesTruncated":true}
            """;
        var ticket = $$"""
            {"Id":"waiter","ThreadId":"caller","Model":"shared","QueuedAt":"2026-01-01T00:00:00+00:00",
            "State":"Queued","QueueDispatch":{{dispatch}}}
            """;
        using var handler = new Fixture(ticket);
        using var http = new HttpClient(handler) { BaseAddress = new Uri("http://monitor.test") };
        using var monitor = new RouterMonitor(http);
        monitor.Follow("waiter");
        await monitor.RefreshAsync(CancellationToken.None);
        var item = Assert.IsType<TicketSnapshot>(monitor.Snapshot().Ticket);
        Assert.Equal(17, item.QueueDispatch?.ObservationId);
        var e = System.Text.Json.JsonSerializer.Deserialize(
            $$"""{"Seq":1,"Kind":"request.waiting","TicketId":"waiter","Model":"shared","QueueDispatch":{{dispatch}}}""",
            MonitorJson.Default.RouterEvent);
        monitor.Observe(Assert.IsType<RouterEvent>(e), false);

        var rows = new AirTop(monitor).Read().Rows;
        foreach (var row in rows.Where(static row => row.Kind is "Ticket" or "Activity"))
        {
            Assert.Contains("Queue advisory", row.Detail, StringComparison.Ordinal);
            Assert.Contains("Accepted drain gpu", row.Detail, StringComparison.Ordinal);
            Assert.Contains("observed_ready (probe only)", row.Detail, StringComparison.Ordinal);
            Assert.Contains("not_evaluated", row.Detail, StringComparison.Ordinal);
            Assert.Contains("Other alternatives omitted", row.Detail, StringComparison.Ordinal);
            Assert.DoesNotContain('\u001b', row.Detail);
        }
        Assert.Equal(2, rows.Count(static row => row.Kind is "Ticket" or "Activity"));
    }

    [Fact]
    public async Task HostsGroupUnassignedRoutesAndSummarizeObservedWork()
    {
        const string local = """
            {"Kind":"machine","Provenance":"enrollment","Id":"local","Name":"Local host","Locality":"local",
             "Engines":["alpha","beta","missing","alpha"],
             "ManagerLinks":[{"State":"unavailable","ObservedAt":"2026-01-01T00:00:00Z"}]}
            """;
        const string provider = """
            {"Kind":"provider","Provenance":"provider-declaration","Id":"cloud","Name":"Cloud provider","Engines":["cloud"]}
            """;
        const string looseA = """
            {"Kind":"unassigned","Provenance":"unassigned","Id":"loose-a","Name":"loose-a","Engines":["loose-a"],
             "ManagerLinks":[{"State":"not-accepting","ObservedAt":"2026-01-01T00:01:00Z"}]}
            """;
        const string looseZ = """
            {"Kind":"unassigned","Provenance":"unassigned","Id":"loose-z","Name":"loose-z","Engines":["loose-z"]}
            """;
        const string gauges = """
            {"Engine":"alpha","Healthy":true,"Inflight":1,"LoadedModels":["one"]},
            {"Engine":"beta","Healthy":false,"Inflight":2,"LoadedModels":["one","offline-model"]},
            {"Engine":"cloud","Healthy":false,"Inflight":4,"LoadedModels":["provider-model"]},
            {"Engine":"loose-a","Healthy":true,"Inflight":3,"LoadedModels":["switching-model"],"SwitchingToward":"next"},
            {"Engine":"loose-z","Healthy":true,"Inflight":5,"LoadedModels":["other"]}
            """;
        using var handler = new Fixture { Status = Status(gauges, looseZ, local, provider, looseA) };
        using var http = new HttpClient(handler) { BaseAddress = new Uri("http://monitor.test") };
        using var monitor = new RouterMonitor(http, includeRequests: true);
        await monitor.RefreshAsync(CancellationToken.None);
        var top = new AirTop(monitor);
        var rows = top.Read().Hosts;
        Assert.Equal(["Host", "Kind", "Availability", "In flight", "Serving"], rows.ColumnNames);
        Assert.Equal(3, rows.Rows);
        Assert.Equal(["Local host", "Local machine", "1/3 engines ready", "3 known", "one (partial)"], Assert.IsType<string[]>(rows.At(0)?.Cells));
        Assert.Contains("Manager link unavailable", rows.At(0)?.Detail, StringComparison.Ordinal);
        Assert.Contains("Reported models one, offline-model", rows.At(0)?.Detail, StringComparison.Ordinal);
        Assert.Equal(["Cloud provider", "Provider", "Unknown", "4", "Configured provider-model"], Assert.IsType<string[]>(rows.At(1)?.Cells));
        Assert.Contains("Physical capacity unknown", rows.At(1)?.Detail, StringComparison.Ordinal);
        var unassigned = Assert.IsType<TopRow>(rows.At(2));
        Assert.Equal(["Unassigned", "—", "1/2 engines ready", "8", "other"], Assert.IsType<string[]>(unassigned.Cells));
        Assert.Contains("Engine loose-a", unassigned.Detail, StringComparison.Ordinal);
        Assert.Contains("Reported models switching-model", unassigned.Detail, StringComparison.Ordinal);
        Assert.Contains("Switch target next\nManager not accepting work", unassigned.Detail, StringComparison.Ordinal);
        Assert.Contains("Engine loose-z", unassigned.Detail, StringComparison.Ordinal);
        Assert.True(unassigned.Detail.IndexOf("Engine loose-a", StringComparison.Ordinal) <
                    unassigned.Detail.IndexOf("Engine loose-z", StringComparison.Ordinal));

        handler.Status = Status(gauges, provider, looseA, looseZ, local);
        await monitor.RefreshAsync(CancellationToken.None);
        var reordered = top.Read().Hosts;
        Assert.Equal(1, reordered.Locate(rows.At(0)?.Id, 0));
        Assert.Equal(2, reordered.Locate(unassigned.Id, 0));
        Assert.Equal(unassigned.Cells, reordered.At(2)?.Cells);
        Assert.All(handler.Paths, static url => Assert.Equal("/admin/status?requests=1", url));
    }

    [Fact]
    public async Task HostsDistinguishSwitchingAndMissingGaugesAndKeepStaleValuesUntilDenied()
    {
        const string statuses = """
            {"Engine":"switching","Healthy":false,"Inflight":0,"LoadedModels":[],"SwitchingToward":"next"},
            {"Engine":"cold","Healthy":false,"Inflight":0,"LoadedModels":[]}
            """;
        const string host = """
            {"Kind":"machine","Provenance":"configured-hint","Id":"switching","Name":"Switching host","Engines":["switching"]},
            {"Kind":"machine","Provenance":"configured-hint","Id":"cold","Name":"Cold host","Engines":["cold"]},
            {"Kind":"machine","Provenance":"configured-hint","Id":"unknown","Name":"Unknown host","Engines":["missing"]}
            """;
        using var handler = new Fixture { Status = Status(statuses, host) };
        using var http = new HttpClient(handler) { BaseAddress = new Uri("http://monitor.test") };
        using var monitor = new RouterMonitor(http);
        await monitor.RefreshAsync(CancellationToken.None);
        var top = new AirTop(monitor);
        var frame = top.Read();
        Assert.Equal("Switching", frame.Hosts[0, 2]);
        Assert.Equal("None observed", frame.Hosts[0, 4]);
        Assert.Equal("No ready engine", frame.Hosts[1, 2]);
        Assert.Equal("0", frame.Hosts[1, 3]);
        Assert.Equal("Unknown", frame.Hosts[2, 2]);
        Assert.Equal("Unknown", frame.Hosts[2, 3]);

        handler.StatusCode = HttpStatusCode.ServiceUnavailable;
        await monitor.RefreshAsync(CancellationToken.None);
        var stale = top.Read().Hosts;
        Assert.Equal("Stale", stale[0, 2]);
        Assert.Equal("0", stale[0, 3]);
        Assert.Contains("Stale status received", stale.At(0)?.Detail, StringComparison.Ordinal);
        Assert.Equal(frame.Hosts.At(0)?.Id, stale.At(0)?.Id);

        handler.StatusCode = HttpStatusCode.Forbidden;
        await monitor.RefreshAsync(CancellationToken.None);
        Assert.Equal(0, top.Read().Hosts.Rows);
        Assert.Equal("Host inventory unavailable.", top.Read().HostsMessage);
    }

    private static string Status(string gauges, params string[] hosts) =>
        $$"""{"Engines":[{{gauges}}],"QueueDepths":{},"Hosts":[{{string.Join(',', hosts)}}]}""";

    private sealed class Fixture(string? ticket = null) : HttpMessageHandler
    {
        internal string? Status { get; set; }
        internal HttpStatusCode StatusCode { get; set; } = HttpStatusCode.OK;
        internal List<string> Paths { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Paths.Add(request.RequestUri!.PathAndQuery);
            var path = request.RequestUri.AbsolutePath;
            if (path == "/admin/tickets/waiter" && ticket is not null) return Reply(ticket);
            if (path != "/admin/status")
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
            if (StatusCode != HttpStatusCode.OK)
                return Task.FromResult(new HttpResponseMessage(StatusCode));
            const string payload = """
                {"Engines":[{"Engine":"gpu\u001b","Healthy":true,"Inflight":1,"LoadedModels":["hot"],"SwitchingToward":"cold"}],"QueueDepths":{"cold":8}}
                """;
            return Reply(Status ?? payload);
        }

        private static Task<HttpResponseMessage> Reply(string payload) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(payload, Encoding.UTF8, "application/json"),
        });
    }
}
