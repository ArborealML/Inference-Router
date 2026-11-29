using System.Collections.Concurrent;
using System.Net;
using System.Text;
using Arboreal.InferenceRouter.Server;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace Arboreal.InferenceRouter.Tests;

public sealed partial class DirectChatTransportTests
{
    private const string PolicyHeader = "Isoquant-ZDR";
    private const string RequiredHeaderTable = """{ "Isoquant-ZDR" = "required" }""";

    [Theory(Timeout = 20_000)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OperatorInferenceHeadersAreForcedOnlyOnTheIntendedGeneration(bool commercial)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        var ct = deadline.Token;
        var sink = new Capture(Standard);
        await using var redirect = await sink.StartAsync(ct);
        var requests = new ConcurrentQueue<(string Path, string?[] Values)>();
        var generation = 0;
        var capture = new Capture(Standard)
        {
            Write = async ctx =>
            {
                requests.Enqueue((ctx.Request.Path.Value!, ctx.Request.Headers[PolicyHeader].ToArray()));
                if (ctx.Request.Method == HttpMethods.Get)
                {
                    if (ctx.Request.Path == "/models")
                        await ctx.Response.WriteAsync("""{"data":[{"id":"public"}]}""", ctx.RequestAborted);
                    return;
                }

                switch (Interlocked.Increment(ref generation))
                {
                    case 1:
                        await ctx.Response.WriteAsync(Standard, ctx.RequestAborted);
                        break;
                    case 2:
                        ctx.Response.ContentType = "text/event-stream";
                        var stream = Started + Meta + Done;
                        await ctx.Response.WriteAsync(commercial ? stream : stream.Replace("\"actual\"", "\"public\"", StringComparison.Ordinal),
                            ctx.RequestAborted);
                        break;
                    default:
                        ctx.Response.StatusCode = StatusCodes.Status307TemporaryRedirect;
                        ctx.Response.Headers.Location = redirect.Urls.Single() + Chat;
                        break;
                }
            },
        };
        var otherRequests = new ConcurrentQueue<string?[]>();
        var otherBackend = new Capture(Standard)
        {
            Write = async ctx =>
            {
                otherRequests.Enqueue(ctx.Request.Headers[PolicyHeader].ToArray());
                if (ctx.Request.Method == HttpMethods.Post)
                    await ctx.Response.WriteAsync(Standard, ctx.RequestAborted);
                else if (ctx.Request.Path == "/models")
                    await ctx.Response.WriteAsync("""{"data":[{"id":"other"}]}""", ctx.RequestAborted);
            },
        };
        await using var upstream = await capture.StartAsync(ct);
        await using var other = await otherBackend.StartAsync(ct);
        var origin = new Uri(upstream.Urls.Single());
        var otherOrigin = new Uri(other.Urls.Single());
        var text = commercial ? CommercialHeaders(Declaration(origin), RequiredHeaderTable) +
            Declaration(otherOrigin, name: "other", model: "other", root: false) :
            HostedHeaders(origin, RequiredHeaderTable) + HostedHeaders(otherOrigin, null, "other");
        var config = RouterConfigLoader.Load(text);
        await using var routerApp = commercial ? await RouterAsync(config, PermitAll(), ct) :
            ServerApp.Build(["--urls=http://127.0.0.1:0", "--Logging:LogLevel:Default=Warning"], configOverride: config);
        if (!commercial)
        {
            await routerApp.StartAsync(ct);
            var router = routerApp.Services.GetRequiredService<RouterCore>();
            foreach (var engine in router.Engines.Values) Assert.True(await engine.ProbeHealthOnceAsync(ct));
        }
        using var transport = DirectHandler();
        using var client = ClientAt(routerApp, transport);
        using var admin = await client.GetAsync("/admin/catalog", ct);
        Assert.Equal(HttpStatusCode.OK, admin.StatusCode);

        using var buffered = await CallAsync(Chat, Request("public"), conflict: false);
        Assert.Equal(HttpStatusCode.OK, buffered.StatusCode);
        using var streamed = await CallAsync(Chat, Request("public", stream: true), conflict: true);
        Assert.Equal(HttpStatusCode.OK, streamed.StatusCode);
        Assert.Contains("data: [DONE]", await streamed.Content.ReadAsStringAsync(ct), StringComparison.Ordinal);
        using var unrelated = await CallAsync(Chat, Request("other"), conflict: true);
        Assert.Equal(HttpStatusCode.OK, unrelated.StatusCode);

        var redirectPath = commercial ? Chat : "/v1/completions";
        using var refused = await CallAsync(redirectPath, commercial ? Request("public") :
            """{"model":"public","prompt":"legacy completion"}""", conflict: true);
        Assert.Equal(HttpStatusCode.BadGateway, refused.StatusCode);
        Assert.Empty(sink.Requests);
        Assert.Equal(3, generation);
        Assert.Equal([Chat, Chat, redirectPath], requests.Where(row => row.Path.EndsWith("/completions", StringComparison.Ordinal))
            .Select(static row => row.Path));
        Assert.All(requests.Where(row => row.Path.EndsWith("/completions", StringComparison.Ordinal)),
            row => Assert.Equal("required", Assert.Single(row.Values)));
        Assert.All(requests.Where(row => !row.Path.EndsWith("/completions", StringComparison.Ordinal)),
            row => Assert.Empty(row.Values));
        Assert.Single(otherBackend.Requests, row => row.Path == Chat);
        Assert.All(otherRequests, values => Assert.Empty(values));
        Assert.All(capture.Requests.Where(row => row.Path.EndsWith("/completions", StringComparison.Ordinal)), row =>
        {
            Assert.Equal(commercial ? "Bearer fixture-only" : "Bearer ordinary-fixture", row.Authorization);
            Assert.Equal("application/json", row.ContentType);
        });

        async Task<HttpResponseMessage> CallAsync(string path, string body, bool conflict)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, path)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json"),
            };
            if (conflict)
            {
                Assert.True(request.Headers.TryAddWithoutValidation("ISOQUANT-ZDR", "optional"));
                Assert.True(request.Headers.TryAddWithoutValidation("isoquant-zdr", "caller-value"));
            }
            return await client.SendAsync(request, ct);
        }
    }

    [Theory]
    [InlineData("""{ "a" = "x", "A" = "y" }""", """{"a":"x","A":"y"}""")]
    [InlineData("""{ "a" = "x", "a" = "y" }""", """{"a":"x","a":"y"}""")]
    [InlineData("""{ "bad name" = "x" }""", """{"bad name":"x"}""")]
    [InlineData("""{ "Authorization" = "x" }""", """{"Authorization":"x"}""")]
    [InlineData("""{ "X-API-Key" = "x" }""", """{"X-API-Key":"x"}""")]
    [InlineData("""{ "Cookie" = "x" }""", """{"Cookie":"x"}""")]
    [InlineData("""{ "Host" = "x" }""", """{"Host":"x"}""")]
    [InlineData("""{ "Connection" = "x" }""", """{"Connection":"x"}""")]
    [InlineData("""{ "Content-Type" = "x" }""", """{"Content-Type":"x"}""")]
    [InlineData("""{ "Last-Modified" = "x" }""", """{"Last-Modified":"x"}""")]
    [InlineData("""{ "X-Air-Tune-Lease" = "x" }""", """{"X-Air-Tune-Lease":"x"}""")]
    [InlineData("""{ "X-Inference-Thread" = "x" }""", """{"X-Inference-Thread":"x"}""")]
    [InlineData("""{ "X-Policy" = "Bearer fixture-secret" }""", """{"X-Policy":"Bearer fixture-secret"}""")]
    [InlineData("""{ "X-Policy" = "a\r\nb" }""", """{"X-Policy":"a\r\nb"}""")]
    [InlineData("""{ "X-Policy" = "a\tb" }""", """{"X-Policy":"a\tb"}""")]
    [InlineData("""{ "X-Policy" = 2 }""", """{"X-Policy":2}""")]
    public void OperatorInferenceHeadersRejectAmbiguousOrReservedDeclarations(string toml, string json)
    {
        var origin = new Uri("http://127.0.0.1:1");
        Assert.Throws<RouterConfigException>(() => RouterConfigLoader.Load(HostedHeaders(origin, toml)));
        Assert.Throws<RouterConfigException>(() => RouterConfigLoader.Load(CommercialHeaders(Declaration(origin), toml)));
        Assert.Throws<RouterConfigException>(() => RouterConfigLoader.Load(JsonHostedHeaders(json), isJson: true));
        Assert.Throws<RouterConfigException>(() => RouterConfigLoader.Load(JsonCommercialHeaders(origin, json), isJson: true));
    }

    [Fact]
    public void CommercialHeaderDeclarationsAreCheckedBeforeCaseInsensitiveTomlBinding()
    {
        var text = CommercialHeaders(Declaration(new Uri("http://127.0.0.1:1")), RequiredHeaderTable);
        var alternate = text.Replace("[commercial_provider.", "[COMMERCIAL_PROVIDER.", StringComparison.Ordinal);
        var expected = RouterConfigLoader.Load(text).CommercialProviders["fixture"].InferenceHeaders.Stamp;
        Assert.NotNull(expected);
        Assert.Equal(expected, RouterConfigLoader.Load(alternate).CommercialProviders["fixture"].InferenceHeaders.Stamp);
        Assert.Throws<RouterConfigException>(() => RouterConfigLoader.Load(
            alternate.Replace("inference_headers =", "INFERENCE_HEADERS =", StringComparison.Ordinal)));
        Assert.Throws<RouterConfigException>(() => RouterConfigLoader.Load(alternate + "\n[commercial_provider.other]\n"));
    }

    [Fact]
    public void OperatorInferenceHeadersAreFrozenAcrossParsingEnrollmentAndReload()
    {
        var origin = new Uri("http://127.0.0.1:1");
        var hosted = HostedHeaders(origin, RequiredHeaderTable);
        var commercial = CommercialHeaders(Declaration(origin), RequiredHeaderTable);
        const string json = """{"isoquant-zdr":"required"}""";
        var stamp = RouterConfigLoader.Load(hosted).Engines["fixture"].InferenceHeaders.Stamp;
        Assert.NotNull(stamp);
        Assert.Equal(stamp, RouterConfigLoader.Load(JsonHostedHeaders(json), isJson: true).Engines["fixture"].InferenceHeaders.Stamp);
        Assert.Equal(stamp, RouterConfigLoader.Load(commercial).CommercialProviders["fixture"].InferenceHeaders.Stamp);
        Assert.Equal(stamp, RouterConfigLoader.Load(JsonCommercialHeaders(origin, json), isJson: true)
            .CommercialProviders["fixture"].InferenceHeaders.Stamp);
        Assert.Throws<RouterConfigException>(() => RouterConfigLoader.Load("owned_private_policy = true\n" + hosted));

        foreach (var text in new[] { hosted, commercial })
        {
            var current = RouterConfigLoader.LoadForReload(text, "fixture.toml");
            var changed = RouterConfigLoader.LoadForReload(text.Replace("\"required\"", "\"other\"", StringComparison.Ordinal), "fixture.toml");
            Assert.Equal(ConfigReloadStatus.RestartRequired, current.Compare(changed, out _, out _));
        }
    }

    private static string HostedHeaders(Uri origin, string? value, string name = "fixture") => FormattableString.Invariant($$"""
        [engine.{{name}}]
        kind = "openai-compatible"
        endpoint = "{{origin.GetLeftPart(UriPartial.Authority)}}/v1"
        lifecycle_owner = "external"
        api_key = "ordinary-fixture"
        """) + "\n" + (value is null ? "" : $"inference_headers = {value}\n");

    private static string CommercialHeaders(string declaration, string value) =>
        declaration.Replace("[commercial_provider.fixture]\n", $"[commercial_provider.fixture]\ninference_headers = {value}\n", StringComparison.Ordinal);

    private static string JsonHostedHeaders(string value) => """
        {"engine":{"fixture":{"kind":"openai-compatible","endpoint":"http://127.0.0.1:1/v1","remote":true,"inference_headers":@HEADERS@}}}
        """.Replace("@HEADERS@", value, StringComparison.Ordinal);

    private static string JsonCommercialHeaders(Uri origin, string value) =>
        JsonDeclaration(origin).Replace("\"backup_parameter\":", $"\"inference_headers\":{value},\"backup_parameter\":", StringComparison.Ordinal);
}
