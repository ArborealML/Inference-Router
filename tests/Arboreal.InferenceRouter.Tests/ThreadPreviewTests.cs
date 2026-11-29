using System.IO.Pipelines;
using System.Text;
using System.Text.Json;
using Arboreal.InferenceRouter.Cli;
using Arboreal.InferenceRouter.Monitoring;
using Microsoft.Extensions.DependencyInjection;

namespace Arboreal.InferenceRouter.Tests;

public partial class StreamRelayTests
{
    [Fact]
    public async Task ThreadPreviewReplacesAtAdmissionAndTracksQueuedCancellation()
    {
        var pipe = new Pipe();
        using var fake = new StreamEngine(pipe.Reader.AsStream());
        var (app, _, port) = await WireHarness.StartAsync(fake: fake);
        await using var server = app;
        using var bound = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var client = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{port}") };
        var router = app.Services.GetRequiredService<RouterCore>();
        try
        {
            await pipe.Writer.WriteAsync("data: {}\n\n"u8.ToArray(), bound.Token);
            var (_, response) = await WireHarness.StartStreamAsync(client, "same", Chat, bound.Token);
            using var original = response;
            var longPrompt = Chat.Replace("ping", new string('x', 2500), StringComparison.Ordinal);
            var queued = await router.EnqueueAsync("same", new InferenceRequest
            {
                Model = "test-model", Stream = true, Body = Encoding.UTF8.GetBytes(longPrompt), Options = new(),
            }, bound.Token);
            var previews = Assert.IsType<ThreadPreviews>(router.Previews);
            var preview = previews.Snapshot(null);
            Assert.Equal("Queued", Assert.Single(preview.Threads).State);
            Assert.Equal(queued.Id, preview.Detail?.TicketId);
            Assert.Equal(new string('x', 2047) + "…", preview.Detail?.User);
            Assert.True(router.TryCancel(queued.Id));
            await pipe.Writer.WriteAsync(Done, bound.Token);
            await pipe.Writer.CompleteAsync();
            await original.Content.ReadAsByteArrayAsync(bound.Token);
            Assert.Equal("Cancelled", Assert.Single(previews.Snapshot(null).Threads).State);
        }
        finally { await pipe.Writer.CompleteAsync(); }
    }

    [Fact(Timeout = 20_000)]
    public async Task OrdinaryMonitorExposesBoundedRequestLabelsOnlyInOptInStatusAndTheTicket()
    {
        var pipe = new Pipe();
        using var fake = new StreamEngine(pipe.Reader.AsStream());
        var (app, _, port) = await WireHarness.StartAsync(fake: fake);
        await using var server = app;
        using var bound = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var ct = bound.Token;
        using var client = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{port}") };
        using var request = new HttpRequestMessage(HttpMethod.Post, "/v1/chat/completions");
        request.Content = new StringContent(ThreadPreviewTests.ChatBody, Encoding.UTF8, "application/json");
        request.Headers.Add("X-Inference-Thread", "label-thread");
        request.Headers.Add("X-Inference-Thread-Title", "title%20value");
        request.Headers.Add("X-Inference-Tmux-Session", "bad%1Bvalue");
        request.Headers.Add("X-Inference-Preferred-Profile", "advisory");
        try
        {
            await pipe.Writer.WriteAsync("data: {}\n\n"u8.ToArray(), ct);
            using var stream = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
            var id = Assert.Single(stream.Headers.GetValues("X-Inference-Ticket"));
            using var reader = new StreamReader(await stream.Content.ReadAsStreamAsync(ct));
            string line;
            do { line = Assert.IsType<string>(await reader.ReadLineAsync(ct)); }
            while (line.Length == 0 || line.StartsWith(':'));
            Assert.Equal("data: {}", line);
            Assert.Equal("", await reader.ReadLineAsync(ct));
            using var ordinary = JsonDocument.Parse(await client.GetStringAsync("/admin/status", ct));
            Assert.False(Assert.Single(ordinary.RootElement.GetProperty("Engines").EnumerateArray()).TryGetProperty("Requests", out _));
            using var detailed = JsonDocument.Parse(await client.GetStringAsync("/admin/status?requests=1", ct));
            var engine = Assert.Single(detailed.RootElement.GetProperty("Engines").EnumerateArray());
            var active = Assert.Single(engine.GetProperty("Requests").EnumerateArray());
            Assert.Equal(id, active.GetProperty("Id").GetString());
            Assert.Equal("Executing", active.GetProperty("State").GetString());
            Assert.Equal("title value", active.GetProperty("ThreadTitle").GetString());
            Assert.False(active.TryGetProperty("TmuxSession", out _));
            Assert.Equal("advisory", active.GetProperty("PreferredProfile").GetString());
            Assert.False(active.TryGetProperty("ExactProfile", out _));
            Assert.True(active.GetProperty("RequiredContext").GetInt64() > 0);
            using var direct = JsonDocument.Parse(await client.GetStringAsync("/admin/tickets/" + id, ct));
            Assert.Equal("title value", direct.RootElement.GetProperty("ThreadTitle").GetString());
            Assert.Equal("advisory", direct.RootElement.GetProperty("PreferredProfile").GetString());
            using var preview = JsonDocument.Parse(await client.GetStringAsync("/admin/thread-previews?ticket=" + id, ct));
            Assert.Equal("title value", Assert.Single(preview.RootElement.GetProperty("Threads").EnumerateArray()).GetProperty("Title").GetString());
            await pipe.Writer.WriteAsync(Done, ct);
            await pipe.Writer.CompleteAsync();
            Assert.Equal(Done, WithoutComments(Encoding.UTF8.GetBytes(await reader.ReadToEndAsync(ct))));
        }
        finally { await pipe.Writer.CompleteAsync(); }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(Credit)]
    public async Task ThreadPreviewIsReadableMidstreamAndPreservesClientBytes(int credit)
    {
        var pipe = new Pipe();
        using var fake = new StreamEngine(pipe.Reader.AsStream());
        var (app, _, port) = await WireHarness.StartAsync(fake: fake, streamBufferLimit: credit);
        await using var server = app;
        using var bound = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var client = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{port}") };
        using var monitor = new RouterMonitor(client);
        using var watching = CancellationTokenSource.CreateLinkedTokenSource(bound.Token);
        var work = monitor.RunAsync(watching.Token);
        var top = new AirTop(monitor);
        var pending = WireHarness.StartStreamAsync(client, "live", ThreadPreviewTests.ChatBody, bound.Token);
        var first = "data: {\"choices\":[{\"delta\":\r\ndata: {\"content\":\"hel"u8.ToArray();
        var second = "lo\"}}]}\r\n\r\ndata: {\"choices\":[{\"delta\":{\"content\":\"\\nworld\"}}]}\n\n"u8.ToArray();
        try
        {
            await pipe.Writer.WriteAsync(first, bound.Token);
            await pipe.Writer.WriteAsync(second, bound.Token);
            var (id, response) = await pending;
            using var stream = response;
            monitor.WatchPreviews(true, id);
            while (top.Read().Threads.At(0)?.Detail != "User\ncurrent\n\nAssistant\nhello\nworld")
                await Task.Delay(10, bound.Token);
            Assert.Equal("Executing", top.Read().Threads[0, 2]);
            await pipe.Writer.WriteAsync(Done, bound.Token);
            await pipe.Writer.CompleteAsync();
            Assert.Equal(first.Concat(second).Concat(Done), WithoutComments(await stream.Content.ReadAsByteArrayAsync(bound.Token)));
            while (!Equals("Completed", top.Read().Threads[0, 2])) await Task.Delay(10, bound.Token);
        }
        finally
        {
            await pipe.Writer.CompleteAsync();
            await watching.CancelAsync();
            try { await work; } catch (OperationCanceledException) when (watching.IsCancellationRequested) { }
        }
    }
}

public sealed class ThreadPreviewTests
{
    internal const string ChatBody = """{"model":"test-model","stream":true,"messages":[{"role":"user","content":"old"},{"role":"user","content":[{"type":"text","text":"current"}]},{"role":"tool","content":"tool result"}]}""";
    private static RouterTicket Ticket(string id, string thread) =>
        new(id, thread, "model", DateTimeOffset.UtcNow) { State = TicketState.Executing };

    [Fact]
    public void LateChunksAndCancellationBelongToTheirOriginalRequest()
    {
        var previews = new ThreadPreviews();
        var a = Ticket("a", "thread");
        var other = Ticket("other", "second");
        var b = Ticket("b", "thread");
        previews.Start(a, "current");
        previews.Start(other, "current");
        previews.Start(b, "current");
        previews.Observe(a, "data: {\"choices\":[{\"delta\":{\"content\":\"late\"}}]}\n\n"u8);
        a.StoreTerminalState(TicketState.Failed);
        previews.UpdateState(a);
        previews.Observe(other, "data: {\"choices\":[{\"delta\":{\"content\":\"elsewhere\"}}]}\n\n"u8);
        previews.Observe(b, "data: {bad\n\ndata: {\"choices\":[{\"delta\":{\"content\":\"mine\"}}]}\n\n"u8);
        b.StoreTerminalState(TicketState.Cancelled);
        previews.UpdateState(b);
        var snapshot = previews.Snapshot(null);
        Assert.Equal("Cancelled", snapshot.Threads[0].State);
        Assert.Equal(new ThreadPreviewDetail("b", "current", "mine"), snapshot.Detail);
        Assert.Equal("elsewhere", previews.Snapshot(other.Id).Detail?.Reply);
        Assert.Null(previews.Snapshot(a.Id).Detail);
    }

    [Fact]
    public void TailAndThreadCountAreBounded()
    {
        var previews = new ThreadPreviews();
        var ticket = Ticket("last", "thread");
        for (int i = 0; i < ThreadPreviews.Capacity; i++)
            previews.Start(Ticket($"t{i}", $"s{i}"), "current");
        previews.Start(ticket, "current");
        string text = "🏔" + new string('x', 16383);
        previews.Observe(ticket, Encoding.UTF8.GetBytes("data: {\"choices\":[{\"delta\":{\"content\":\"" + text + "\"}}]}\n\n"));
        var snapshot = previews.Snapshot(null);
        Assert.Equal(ThreadPreviews.Capacity, snapshot.Threads.Length);
        Assert.Null(previews.Snapshot("t0").Detail);
        Assert.Equal("…" + new string('x', 16383), snapshot.Detail?.Reply);
    }
}
