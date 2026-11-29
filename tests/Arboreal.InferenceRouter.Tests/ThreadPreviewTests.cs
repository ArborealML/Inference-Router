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
        var first = ": provider comment\r\ndata: {\"choices\":[{\"index\":0,\"delta\":\r\ndata: {\"reasoning_content\":\"plan"u8.ToArray();
        var second = "ning\"}}]}\r\n\r\n"u8.ToArray();
        var name = "data: {\"choices\":[{\"index\":0,\"delta\":{\"tool_calls\":[{\"index\":0,\"id\":\"call-a\",\"function\":{\"name\":\"lookup\"}}]}}]}\n\n"u8.ToArray();
        var arguments = "data: {\"choices\":[{\"index\":0,\"delta\":{\"tool_calls\":[{\"index\":0,\"function\":{\"arguments\":\"{\\\"path\\\":\\\"notes\\\"}\"}}]}}]}\n\n"u8.ToArray();
        var answer = "data: {\"choices\":[{\"delta\":{\"content\":\"hello\\nworld\"}}]}\n\n"u8.ToArray();
        try
        {
            await pipe.Writer.WriteAsync(first, bound.Token);
            await pipe.Writer.WriteAsync(second, bound.Token);
            var (id, response) = await pending;
            using var stream = response;
            monitor.WatchPreviews(true, id);
            await ObserveDetailAsync("User\ncurrent\n\nReasoning\nplanning\n\nAssistant\n—");
            await pipe.Writer.WriteAsync(name, bound.Token);
            await ObserveDetailAsync("Tool calls\nlookup  call-a\n—\n\nAssistant\n—");
            await pipe.Writer.WriteAsync(arguments, bound.Token);
            await ObserveDetailAsync("Tool calls\nlookup  call-a\n{\"path\":\"notes\"}\n\nAssistant\n—");
            await pipe.Writer.WriteAsync(answer, bound.Token);
            await ObserveDetailAsync("Assistant\nhello\nworld");
            Assert.Equal("Executing", top.Read().Threads[0, 2]);
            using var receipt = await client.GetAsync("/admin/thread-previews?ticket=" + id, bound.Token);
            Assert.True(receipt.Headers.CacheControl?.NoStore);
            using var doc = JsonDocument.Parse(await receipt.Content.ReadAsByteArrayAsync(bound.Token));
            var detail = doc.RootElement.GetProperty("Detail");
            Assert.Equal("current", detail.GetProperty("User").GetString());
            Assert.Equal("hello\nworld", detail.GetProperty("Reply").GetString());
            var choice = Assert.Single(detail.GetProperty("Choices").EnumerateArray());
            Assert.Equal("planning", choice.GetProperty("Reasoning").GetString());
            var tool = Assert.Single(choice.GetProperty("ToolCalls").EnumerateArray());
            Assert.Equal("lookup", tool.GetProperty("Name").GetString());
            Assert.Equal("{\"path\":\"notes\"}", tool.GetProperty("Arguments").GetString());
            await pipe.Writer.WriteAsync(Done, bound.Token);
            await pipe.Writer.CompleteAsync();
            Assert.Equal(first.Concat(second).Concat(name).Concat(arguments).Concat(answer).Concat(Done),
                WithoutComments(await stream.Content.ReadAsByteArrayAsync(bound.Token)));
            while (!Equals("Completed", top.Read().Threads[0, 2])) await Task.Delay(10, bound.Token);
        }
        finally
        {
            await pipe.Writer.CompleteAsync();
            await watching.CancelAsync();
            try { await work; } catch (OperationCanceledException) when (watching.IsCancellationRequested) { }
        }

        async Task ObserveDetailAsync(string expected)
        {
            while (top.Read().Threads.At(0)?.Detail.Contains(expected, StringComparison.Ordinal) != true)
                await Task.Delay(10, bound.Token);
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
        Event(previews, a, """{"choices":[{"delta":{"reasoning":"old reasoning","function_call":{"name":"old"}}}]}""");
        a.StoreTerminalState(TicketState.Failed);
        previews.UpdateState(a);
        previews.Observe(other, "data: {\"choices\":[{\"delta\":{\"content\":\"elsewhere\"}}]}\n\n"u8);
        previews.Observe(b, "data: {bad\n\ndata: {\"choices\":[{\"delta\":{\"content\":\"mine\"}}]}\n\n"u8);
        b.StoreTerminalState(TicketState.Cancelled);
        previews.UpdateState(b);
        Event(previews, b, """{"choices":[{"delta":{"reasoning":"post-cancel"}}]}""");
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

    [Fact]
    public void ReorderedChoicesAndToolAliasesKeepFragmentsSeparate()
    {
        var previews = new ThreadPreviews();
        var ticket = Ticket("structured", "thread");
        previews.Start(ticket, "current");
        Event(previews, ticket, """
            {"choices":[{"index":1,"delta":{"content":"other","tool_calls":[{"index":0,"function":{"name":"other","arguments":"1"}}]}},
            {"delta":{"content":"main","reasoning":"duplicate","reasoning_content":"plan ","tool_calls":[
            {"function":{"name":"look","arguments":"{\"path\":\"a\\"},"id":"lookup","index":0},
            {"id":"write","function":{"name":"write","arguments":"{"}}]},"index":0}]}
            """.ReplaceLineEndings(""));
        Event(previews, ticket, """
            {"choices":[{"index":0,"delta":{"reasoning":"next","tool_calls":[
            {"index":1,"id":"write","function":{"arguments":"}"}},
            {"id":"lookup","function":{"name":"up","arguments":"b\"}"}},
            {"index":0,"id":"write","function":{"name":"wrong","arguments":"corrupt"}},
            {"function":{"name":"anonymous","arguments":"corrupt"}}],
            "function_call":{"name":"legacy","arguments":"{\"value\":"}}},
            {"index":1,"delta":{"content":" reply","tool_calls":[{"index":0,"function":{"arguments":"2"}}]}}]}
            """.ReplaceLineEndings(""));
        Event(previews, ticket, """{"choices":[{"index":0,"delta":{"content":" reply","function_call":{"arguments":"true}"}}}]}""");
        var detail = Assert.IsType<ThreadPreviewDetail>(previews.Snapshot(ticket.Id).Detail);
        Assert.Equal("current", detail.User);
        Assert.Equal("main reply", detail.Reply);
        Assert.True(detail.Omitted);
        var primary = Assert.Single(detail.Choices, choice => choice.Index == 0);
        Assert.Equal("plan next", primary.Reasoning);
        Assert.Equal(detail.Reply, primary.Content);
        Assert.Collection(primary.ToolCalls,
            call => Assert.Equal(new(0, "lookup", "lookup", "{\"path\":\"a\\b\"}"), call),
            call => Assert.Equal(new(1, "write", "write", "{}"), call),
            call => Assert.Equal(new(null, null, "legacy", "{\"value\":true}") { Legacy = true }, call));
        var alternate = Assert.Single(detail.Choices, choice => choice.Index == 1);
        Assert.Equal("other reply", alternate.Content);
        Assert.Equal("12", Assert.Single(alternate.ToolCalls).Arguments);
    }

    [Fact]
    public void LaterToolIdentityEvidenceJoinsOnlyComplementaryHistories()
    {
        var previews = new ThreadPreviews();
        var ticket = Ticket("structured", "thread");
        previews.Start(ticket, "current");
        Event(previews, ticket, """
            {"choices":[{"index":0,"delta":{"tool_calls":[{"index":0,"function":{"name":"loo"}},{"id":"linked","function":{"arguments":"{"}},
            {"index":1,"function":{"arguments":"indexed"}},{"id":"ambiguous","function":{"arguments":"identified"}}]}}]}
            """.ReplaceLineEndings(""));
        Event(previews, ticket, """
            {"choices":[{"index":0,"delta":{"tool_calls":[
            {"id":"linked","index":0,"function":{"name":"kup","arguments":"\"path\":"}},
            {"id":"ambiguous","index":1,"function":{"arguments":"unproved"}}]}}]}
            """.ReplaceLineEndings(""));
        Event(previews, ticket, """{"choices":[{"index":0,"delta":{"tool_calls":[{"id":"linked","function":{"arguments":"\"file\"}"}}]}}]}""");

        var detail = Assert.IsType<ThreadPreviewDetail>(previews.Snapshot(ticket.Id).Detail);
        Assert.True(detail.Omitted);
        Assert.Collection(Assert.Single(detail.Choices).ToolCalls,
            call => Assert.Equal(new(0, "linked", "lookup", "{\"path\":\"file\"}"), call),
            call => Assert.Equal(new(1, null, "", "indexed"), call),
            call => Assert.Equal(new(null, "ambiguous", "", "identified"), call));
    }

    [Fact]
    public void EmptyToolPlaceholdersKeepAliasesWithoutBlockingNewContent()
    {
        var previews = new ThreadPreviews();
        var ticket = Ticket("structured", "thread");
        previews.Start(ticket, "current");
        for (int index = 0; index < 6; index++)
            Event(previews, ticket, FormattableString.Invariant($$$"""
                {"choices":[{"index":0,"delta":{"tool_calls":[{"id":"call-{{{index}}}","index":{{{index}}}}]}}]}
                """));
        Event(previews, ticket, "{\"choices\":[{\"delta\":{\"content\":\"" + new string('x', 16384) + "\"}}]}");
        var unclaimed = Assert.IsType<ThreadPreviewDetail>(previews.Snapshot(ticket.Id).Detail);
        Assert.Empty(unclaimed.Choices);
        Assert.Equal(16384, unclaimed.Reply.Length);

        Event(previews, ticket, """
            {"choices":[{"index":0,"delta":{"tool_calls":[{"id":"call-0","function":{"arguments":"{}"}},
            {"index":7,"function":{"name":"new","arguments":"[]"}}]}}]}
            """.ReplaceLineEndings(""));
        var detail = Assert.IsType<ThreadPreviewDetail>(previews.Snapshot(ticket.Id).Detail);
        Assert.True(detail.Omitted);
        Assert.Collection(Assert.Single(detail.Choices).ToolCalls,
            call => Assert.Equal(new(0, "call-0", "", "{}"), call),
            call => Assert.Equal(new(7, null, "new", "[]"), call));
    }

    [Fact]
    public void InvalidAndOversizedEventsCannotMutateRetainedTextAndDoneSealsIt()
    {
        var previews = new ThreadPreviews();
        var ticket = Ticket("structured", "thread");
        previews.Start(ticket, "current");
        Event(previews, ticket, """{"choices":[{"delta":{"content":"uncommitted","reasoning":"uncommitted"}}],"bad":}""");
        Event(previews, ticket, """{"choices":[{"delta":{"reasoning":"\uD800"}}]}""");
        Event(previews, ticket, """{"choices":[{"delta":{"content":"unindexed"}},{"index":1,"delta":{"reasoning":"other"}}]}""");
        Event(previews, ticket, "{\"choices\":[{\"delta\":{\"content\":\"" +
            new string('x', ThreadPreviews.MaxObservationBytes) + "\"}}]}");
        Event(previews, ticket, """{"choices":[{"index":0,"delta":{"content":"kept","reasoning_content":"forêt"}}]}""");
        Event(previews, ticket, "[DONE]");
        Event(previews, ticket, """{"choices":[{"index":0,"delta":{"content":"late","reasoning":"late"}}]}""");
        var detail = Assert.IsType<ThreadPreviewDetail>(previews.Snapshot(ticket.Id).Detail);
        Assert.True(detail.Omitted);
        Assert.Equal("kept", detail.Reply);
        Assert.Equal("forêt", Assert.Single(detail.Choices, choice => choice.Index == 0).Reasoning);
        Assert.Equal("other", Assert.Single(detail.Choices, choice => choice.Index == 1).Reasoning);
    }

    [Fact]
    public void StructuredProviderTextAndMetadataStayBounded()
    {
        var previews = new ThreadPreviews();
        var ticket = Ticket("structured", "thread");
        previews.Start(ticket, "current");
        string reply = "🏔" + new string('r', 16383);
        Event(previews, ticket, "{\"choices\":[{\"delta\":{\"content\":\"" + reply + "\"}}]}");
        Event(previews, ticket, "{\"choices\":[{\"index\":0,\"delta\":{\"reasoning\":\"🏔" + new string('s', 2047) + "\"}}]}");
        for (int index = 0; index < 40; index++)
        {
            Event(previews, ticket, FormattableString.Invariant($$$"""
                {"choices":[{"index":0,"delta":{"tool_calls":[{"index":{{{index}}},"function":{"name":"tool","arguments":"🏔{{{new string('q', 511)}}}"}}]}}]}
                """));
        }
        for (int index = 1; index < 12; index++)
            Event(previews, ticket, FormattableString.Invariant($$$"""{"choices":[{"index":{{{index}}},"delta":{"content":"also"}}]}"""));
        var detail = Assert.IsType<ThreadPreviewDetail>(previews.Snapshot(ticket.Id).Detail);
        Assert.True(detail.Omitted);
        Assert.Equal("…" + new string('r', 8192), detail.Reply);
        Assert.Equal(4, detail.Choices.Length);
        var primary = Assert.Single(detail.Choices, choice => choice.Index == 0);
        Assert.True(primary.Truncated);
        Assert.Equal("…" + new string('s', 2047), primary.Reasoning);
        Assert.Equal(6, primary.ToolCalls.Length);
        Assert.All(primary.ToolCalls, call =>
        {
            Assert.True(call.Truncated);
            Assert.Equal("…" + new string('q', 511), call.Arguments);
        });
    }

    private static void Event(ThreadPreviews previews, RouterTicket ticket, string json) =>
        previews.Observe(ticket, Encoding.UTF8.GetBytes("data: " + json + "\n\n"));
}
