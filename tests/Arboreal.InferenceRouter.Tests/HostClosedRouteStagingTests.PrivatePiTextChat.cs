using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Arboreal.InferenceRouter.Lifecycle;
using Arboreal.InferenceRouter.Server;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.WebUtilities;

namespace Arboreal.InferenceRouter.Tests;

public sealed partial class HostClosedRouteStagingTests
{
    [Fact(Timeout = 30_000)]
    public async Task ProtectedPiTextChatUsesOnePrivateWritePerAcceptedRequest()
    {
        if (!OperatingSystem.IsLinux()) return;
        using var time = new CancellationTokenSource(TimeSpan.FromSeconds(23));
        var ct = time.Token;
        const string model = "fixture-pi-text";
        const string path = "/v1/chat/completions";
        const int window = 8192;
        var captured = new ConcurrentQueue<string>();
        var privateUnavailable = false;
        await using var qualified = new IngressFixtureBackend(model, async (ctx, body) =>
        {
            captured.Enqueue(body.GetRawText());
            if (Volatile.Read(ref privateUnavailable))
            {
                ctx.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
                return;
            }
            ctx.Response.ContentType = "text/event-stream";
            await ctx.Response.WriteAsync((captured.Count == 1
                ? """data: {"choices":[{"index":0,"delta":{"role":"assistant","tool_calls":[{"index":0,"id":"call_fixture","type":"function","function":{"name":"read","arguments":"{\"path\":\"note.txt\"}"}}]},"finish_reason":"tool_calls"}]}"""
                : """data: {"choices":[{"index":0,"delta":{"content":"fixture answer"},"finish_reason":"stop"}]}""") +
                "\n\ndata: [DONE]\n\n", ctx.RequestAborted);
        });
        await using var plain = new IngressFixtureBackend(model);
        await qualified.StartAsync(ct);
        await plain.StartAsync(ct);

        var profile = new ServingBackendProfile(model, "fixture-tier", window, 1);
        var config = RouterConfigLoader.Load("auto_switch = false\n" + IngressRouterToml([
            ("qualified", qualified.Endpoint, model, profile), ("plain", plain.Endpoint, model, profile),
        ]));
        using var store = await OwnedPolicyStore.OpenWithGroupAuthorityAsync(StockPath("pi-policy"), new IngressPolicyHead(),
            new OwnedPrivatePolicyTests.GroupAuthority(), initialize: true, ct);
        var inference = await PrepareCallerAsync(store, "pi-owner", ["qualified"], "pi-root", ct);
        inference = inference with { Enrollment = inference.Enrollment with { Permissions = OwnedInferencePermission.Inference } };
        var plainCaller = await PrepareCallerAsync(store, "plain-owner", ["plain"], "plain-root", ct);
        var reader = SeparateProof(OwnedInferencePermission.Read);
        var change = SeparateProof(OwnedInferencePermission.EscalateSensitivity);
        var verifier = new ProtectedCallerVerifier([inference.Enrollment, plainCaller.Enrollment, reader.Enrollment, change.Enrollment],
            OwnedInferencePermission.Inference | OwnedInferencePermission.Read | OwnedInferencePermission.Cancel |
                OwnedInferencePermission.EscalateSensitivity);
        var composition = new OwnedPrivateServerComposition(store, [
            IngressDestination("qualified", qualified.Endpoint) with
            {
                Capabilities = PrivateDestinationCapability.Chat | PrivateDestinationCapability.PiTextChat,
            },
            IngressDestination("plain", plain.Endpoint),
        ], verifier.VerifyAsync);
        var claims = 0;
        composition.Policy.AfterHandoffClaimForTests = _ =>
        {
            Interlocked.Increment(ref claims);
            return Task.CompletedTask;
        };
        VerifiedHumanSensitivityApproval? receivedIntent = null;
        composition.SubmitLoweringIntent = (group, op, revision, isNew, _) =>
        {
            Assert.True(isNew);
            receivedIntent = new(store.Identity, group.Owner, group.Group, op, revision, Sensitive: false);
            return ValueTask.FromResult(true);
        };

        using var writerKey = new StockPeerKey("pi-text-writer");
        using var forwarderKey = new StockPeerKey("pi-text-forwarder");
        var writerFence = new HostReservationScope("fixture-pi-writer", Guid.NewGuid(), Enrollment: null);
        var forwarderFence = new HostReservationScope("fixture-pi-forwarder", Guid.NewGuid(), Enrollment: null);
        var ports = IngressPorts(3);
        var listeners = new ProtectedWriterIngress(writerFence, new("127.0.0.1", ports[0]), new("127.0.0.1", ports[1]),
            forwarderFence.Identity, forwarderKey.Pin, 8000, 100, []);
        var ingress = new ProtectedIngressWriter(listeners, writerKey.Certificate, config.MaxRequestBodyBytes);
        await using var writer = ServerApp.Build([], null, config, TimeProvider.System, ownedComposition: composition,
            protectedIngress: ingress);
        await using var forwarder = ServerApp.BuildIngressForwarder(new(1, forwarderFence, new("127.0.0.1", ports[2]), writerFence.Identity,
            new UriBuilder("https", "127.0.0.1", ports[1]).Uri, writerKey.Pin, 8000, 8, config.MaxRequestBodyBytes),
            forwarderKey.Certificate);
        await writer.StartAsync(ct);
        await forwarder.StartAsync(ct);
        using var direct = IngressClient(writerKey.Pin, ports[0]);
        using var forwarded = IngressClient(forwarderKey.Pin, ports[2]);

        var group = Assert.IsType<OwnedPolicyGroup>(await store.ResolveAsync(new("pi-owner", OwnedInferencePermission.Read,
            existingGroup: inference.Group), inference.Group, mayCreate: false, ct));
        using (var raise = await IngressSendAsync(direct, HttpMethod.Post, "/admin/policy/sensitivity", change, ct,
            Mutation("raise", group.Revision, sensitive: true))) Assert.Equal(HttpStatusCode.OK, raise.StatusCode);
        var raised = await ReadPolicyAsync();
        Assert.True(raised.Sensitive);
        using (var submit = await IngressSendAsync(forwarded, HttpMethod.Post, "/admin/policy/sensitivity/intent", change, ct,
            Mutation("lower", raised.Revision, sensitive: false))) Assert.Equal(HttpStatusCode.Accepted, submit.StatusCode);
        Assert.Equal(raised, await ReadPolicyAsync());
        var current = Assert.IsType<OwnedPolicyGroup>(await store.ResolveAsync(new("pi-owner", OwnedInferencePermission.Read,
            existingGroup: inference.Group), inference.Group, mayCreate: false, ct));
        var lowered = await store.LowerAsync(current, Assert.IsType<VerifiedHumanSensitivityApproval>(receivedIntent), ct);
        Assert.Equal((lowered.Revision, false), await ReadPolicyAsync());
        Assert.Equal(0, claims);

        var initial = PrivatePiChatSamples.HyperMain(PrivatePiChatSamples.Initial(model), "medium")
            .Replace("\"required\":[\"path\"]", "\"required\":[]", StringComparison.Ordinal);
        var continuation = PrivatePiChatSamples.HyperMain(PrivatePiChatSamples.Continuation(model), "xhigh")
            .Replace("\"max_tokens\":2048", "\"max_tokens\":1", StringComparison.Ordinal);
        continuation = PrivatePiChatSamples.WithContextWarning(continuation, PrivatePiChatSamples.ContextWarning);
        var summary = PrivatePiChatSamples.Summary(model)
            .Replace("\"reasoning_effort\":\"high\"", "\"reasoning_effort\":\"xhigh\"", StringComparison.Ordinal)
            .Replace("\"stream\":true", "\"stream\":true,\"tools\":[]", StringComparison.Ordinal);
        foreach (var payload in new[] { initial, PrivatePiChatSamples.ContinuousUsageOnly(model) })
        {
            using var unqualified = await IngressSendAsync(forwarded, HttpMethod.Post, path, plainCaller, ct,
                Encoding.UTF8.GetBytes(payload));
            await RefusedAsync(unqualified, "policy_route_denied", HttpStatusCode.Forbidden);
        }
        foreach (var unsupported in PrivatePiChatSamples.Rejected(model).Concat(new[]
        {
            initial.Replace("\"continuous_usage_stats\":true", "\"continuous_usage_stats\":\"true\"", StringComparison.Ordinal),
            initial.Replace("\"include_usage\":true", "\"include_usage\":false", StringComparison.Ordinal),
            initial.Replace("\"reasoning_effort\":\"medium\"", "\"reasoning_effort\":\"ultra\"", StringComparison.Ordinal),
            PrivatePiChatSamples.WithContextWarning(summary, new string('x', 257)),
            continuation.Replace("\"" + PrivatePiChatSamples.ContextWarning + "\"", "true", StringComparison.Ordinal),
        }))
        {
            using var rejected = await IngressSendAsync(forwarded, HttpMethod.Post, path, inference, ct,
                Encoding.UTF8.GetBytes(unsupported));
            await RefusedAsync(rejected, "policy_capability_unavailable", HttpStatusCode.Forbidden);
        }
        var duplicate = initial.Replace("\"max_tokens\":2048", "\"max_tokens\":2048,\"max_tokens\":2048", StringComparison.Ordinal);
        using (var rejected = await IngressSendAsync(direct, HttpMethod.Post, path, inference, ct, Encoding.UTF8.GetBytes(duplicate)))
            await RefusedAsync(rejected, "invalid_request", HttpStatusCode.BadRequest);
        var oversized = initial.Replace("Fixture coding assistant.", new string('x', 140_000), StringComparison.Ordinal);
        using (var rejected = await IngressSendAsync(forwarded, HttpMethod.Post, path, inference, ct, Encoding.UTF8.GetBytes(oversized)))
            await RefusedAsync(rejected, "request_body_too_large", HttpStatusCode.RequestEntityTooLarge);
        using (var rejected = await SendWithContextAsync(forwarded, initial, ProtectedIngressProtocol.NumericContext))
            await RefusedAsync(rejected, "context_fit_unavailable", HttpStatusCode.ServiceUnavailable);
        Assert.Equal(0, claims);
        Assert.Equal(0, qualified.Posts + plain.Posts);

        await AcceptAsync(direct, initial, "fixture-thread", "tool_calls");
        await AcceptAsync(forwarded, continuation, "fixture-thread", "fixture answer");
        await AcceptAsync(forwarded, summary, "fixture-summary", "fixture answer");
        Assert.Equal(3, claims);
        Assert.Equal(3, qualified.Posts);
        Assert.Equal(0, plain.Posts);
        Assert.Equal(3, captured.Count);
        Assert.All(new[] { initial, continuation, summary }.Zip(captured), static pair =>
        {
            using var expected = JsonDocument.Parse(pair.First);
            using var actual = JsonDocument.Parse(pair.Second);
            Assert.True(JsonElement.DeepEquals(expected.RootElement, actual.RootElement));
        });

        Volatile.Write(ref privateUnavailable, true);
        using (var outage = await SendWithContextAsync(forwarded, summary, "X-Inference-Required-Context", "fixture-summary"))
            Assert.Contains("\"error\"", await outage.Content.ReadAsStringAsync(ct), StringComparison.Ordinal);
        Assert.Equal(4, claims);
        Assert.Equal(4, qualified.Posts);
        Assert.Equal(0, plain.Posts);

        IngressCaller SeparateProof(OwnedInferencePermission permissions)
        {
            var proof = WebEncoders.Base64UrlEncode(RandomNumberGenerator.GetBytes(32));
            return new(proof, inference.Group, inference.Enrollment with
            {
                ProofSha256 = Convert.ToHexString(SHA256.HashData(Encoding.ASCII.GetBytes(proof))),
                Permissions = permissions,
            });
        }

        async Task<(long Revision, bool Sensitive)> ReadPolicyAsync()
        {
            using var result = await IngressSendAsync(forwarded, HttpMethod.Get, "/admin/status", reader, ct);
            Assert.Equal(HttpStatusCode.OK, result.StatusCode);
            using var document = JsonDocument.Parse(await result.Content.ReadAsByteArrayAsync(ct));
            var effective = document.RootElement.GetProperty("Policy").GetProperty("Effective");
            Assert.Equal(store.Identity, effective.GetProperty("PolicyStore").GetGuid());
            Assert.Equal("confirmed", effective.GetProperty("AdmissionState").GetString());
            return (effective.GetProperty("Revision").GetInt64(), effective.GetProperty("Sensitive").GetBoolean());
        }

        async Task<HttpResponseMessage> SendWithContextAsync(HttpClient client, string payload, string contextHeader, string? thread = null)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, path);
            request.Headers.Authorization = new("Bearer", inference.Proof);
            request.Headers.Add(ProtectedIngressProtocol.Group, inference.Group);
            request.Headers.Add(contextHeader, "8192");
            if (thread is not null) request.Headers.Add("X-Inference-Thread", thread);
            request.Content = new StringContent(payload, Encoding.UTF8, "application/json");
            return await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        }

        async Task AcceptAsync(HttpClient client, string payload, string thread, string marker)
        {
            using var response = await SendWithContextAsync(client, payload, "X-Inference-Required-Context", thread);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var ticket = Assert.Single(response.Headers.GetValues(ProtectedIngressProtocol.Ticket));
            Assert.False(response.Headers.Contains(ProtectedIngressProtocol.Accepted));
            Assert.Equal(inference.Group, Assert.Single(response.Headers.GetValues(ProtectedIngressProtocol.Group)));
            var stream = await response.Content.ReadAsStringAsync(ct);
            Assert.Contains(marker, stream, StringComparison.Ordinal);
            Assert.Contains("data: [DONE]", stream, StringComparison.Ordinal);
            using var receipt = await IngressSendAsync(direct, HttpMethod.Get, "/admin/tickets/" + ticket, reader, ct);
            Assert.Equal(HttpStatusCode.OK, receipt.StatusCode);
            using var document = JsonDocument.Parse(await receipt.Content.ReadAsByteArrayAsync(ct));
            Assert.Equal("private", document.RootElement.GetProperty("DestinationTrust").GetString());
            Assert.Equal(thread, document.RootElement.GetProperty("ThreadId").GetString());
        }

        async Task RefusedAsync(HttpResponseMessage response, string code, HttpStatusCode status)
        {
            Assert.Equal(status, response.StatusCode);
            Assert.False(response.Headers.Contains(ProtectedIngressProtocol.Ticket));
            using var document = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(ct));
            Assert.Equal(code, document.RootElement.GetProperty("error").GetProperty("code").GetString());
        }

        static byte[] Mutation(string name, long revision, bool sensitive) => Encoding.UTF8.GetBytes(FormattableString.Invariant(
            $$"""{"operation":"{{name}}","expectedRevision":{{revision}},"sensitive":{{(sensitive ? "true" : "false")}}}"""));
    }
}

// Stock Pi 1.3 controls and transcript structure with synthetic message text.
internal static class PrivatePiChatSamples
{
    internal const string ContextWarning = "AIR reduced the output limit for this response because the context window is nearly full. Use the context-management tools available in this session to compact if appropriate. If already compacting, finish that work.";
    private const string Start = """
        {"role":"system","content":"Fixture coding assistant."},
        {"role":"user","content":[{"type":"text","text":"Read the synthetic note. https://example.com is plain text."}]}
        """;
    private const string Tool = """
        {"role":"assistant","content":null,"reasoning_content":"Fixture reasoning.","tool_calls":[
          {"id":"call_fixture","type":"function","function":{"name":"read","arguments":"{\"path\":\"note.txt\"}"}}]},
        {"role":"tool","content":"Synthetic read result.","tool_call_id":"call_fixture"}
        """;
    private const string Tools = """
        ,"tools":[
          {"type":"function","function":{"name":"read","description":"Read a synthetic file.","parameters":{"type":"object","required":["path"],"properties":{"path":{"type":"string","description":"Fixture file"},"offset":{"type":"number"},"limit":{"type":"number"}}}}},
          {"type":"function","function":{"name":"bash","description":"Run a fixture command.","parameters":{"type":"object","required":["command"],"properties":{"command":{"type":"string"},"timeout":{"type":"number"}}}}},
          {"type":"function","function":{"name":"edit","description":"Edit fixture text.","parameters":{"type":"object","required":["path","edits"],"properties":{"path":{"type":"string"},"edits":{"type":"array","items":{"type":"object","required":["oldText","newText"],"properties":{"oldText":{"type":"string"},"newText":{"type":"string"}}}}}}}},
          {"type":"function","function":{"name":"write","description":"Write fixture text.","parameters":{"type":"object","required":["path","content"],"properties":{"path":{"type":"string"},"content":{"type":"string"}}}}},
          {"type":"function","function":{"name":"set_thread_sensitivity","description":"Request escalation.","parameters":{"type":"object","required":["sensitivity"],"properties":{"sensitivity":{"type":"string","enum":["sensitive"]},"reason":{"type":"string"}},"additionalProperties":false}}}
        ]
        """;
    private const string Telemetry = ""","return_progress":true,"timings_per_token":true""";

    internal static string Initial(string model) => Shape(model, Start, Tools + Telemetry);
    internal static string Continuation(string model) => Shape(model, Start + "," + Tool, Tools + Telemetry);
    internal static string Summary(string model) => Shape(model,
        """
        {"role":"system","content":"You are a context summarization assistant."},
        {"role":"user","content":[{"type":"text","text":"Summarize the synthetic conversation."}]}
        """, "");

    internal static string HyperMain(string payload, string effort) => payload
        .Replace(Telemetry, "", StringComparison.Ordinal)
        .Replace("\"include_usage\":true", "\"include_usage\":true,\"continuous_usage_stats\":true", StringComparison.Ordinal)
        .Replace("\"reasoning_effort\":\"high\"", "\"reasoning_effort\":\"" + effort + "\"", StringComparison.Ordinal);

    internal static string WithContextWarning(string payload, string warning) => payload.Replace("\"preserve_thinking\":true",
        "\"preserve_thinking\":true,\"air_context_warning\":\"" + JsonEncodedText.Encode(warning) + "\"", StringComparison.Ordinal);

    internal static string ContinuousUsageOnly(string model) =>
        $$$"""{"model":"{{{model}}}","messages":[{"role":"user","content":"Fixture text."}],"stream":true,"max_tokens":10,"stream_options":{"include_usage":true,"continuous_usage_stats":true}}""";

    private static string Shape(string model, string transcript, string fields) =>
        $$$"""{"model":"{{{model}}}","messages":[{{{transcript}}}],"stream":true,"stream_options":{"include_usage":true},"max_tokens":2048,"chat_template_kwargs":{"enable_thinking":true,"preserve_thinking":true,"reasoning_effort":"high"}{{{fields}}}}""";

    internal static IEnumerable<string> Rejected(string model)
    {
        var first = Initial(model);
        var continued = Continuation(model);
        yield return first.Replace("\"type\":\"text\",\"text\"", "\"type\":\"image_url\",\"image_url\"", StringComparison.Ordinal);
        yield return first.Replace("\"type\":\"object\",\"required\"", "\"type\":\"object\",\"$ref\":\"https://example.com/schema\",\"required\"", StringComparison.Ordinal);
        yield return first.Replace("\"max_tokens\":2048", "\"max_tokens\":2048,\"tool_choice\":\"required\"", StringComparison.Ordinal);
        yield return first.Replace("\"return_progress\":true", "\"return_progress\":\"true\"", StringComparison.Ordinal);
        yield return first.Replace("\"max_tokens\":2048", "\"max_tokens\":2048,\"callback_url\":\"https://example.com/callback\"", StringComparison.Ordinal);
        yield return continued.Replace("\"tool_call_id\":\"call_fixture\"", "\"tool_call_id\":\"different\"", StringComparison.Ordinal);
        yield return continued.Replace("{\\\"path\\\":\\\"note.txt\\\"}", "[]", StringComparison.Ordinal);
        yield return Shape(model, Start + "," + Tool + "," + Tool, Tools + Telemetry);
    }
}
