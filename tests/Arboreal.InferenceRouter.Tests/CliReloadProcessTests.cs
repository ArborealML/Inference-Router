using System.Collections.Concurrent;
using System.Text;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.Logging;
using static Arboreal.InferenceRouter.Tests.CliCompletionProcessTests;

namespace Arboreal.InferenceRouter.Tests;

public sealed class CliReloadProcessTests
{
    private const string Credential = "fixture-reload-secret";
    private const string Tag = "\"opaque,Generation-1\"";
    private const string Generation = """{"Generation":1}""";
    private const string InvalidResponse = "The router returned an invalid reload response.";

    [Fact(Timeout = 30_000)]
    public async Task ReloadSendsOneBodylessMutationWithTheExactObservedTag()
    {
        using var bound = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = bound.Token;
        var requests = new ConcurrentQueue<(
            string Method, string Path, string Authorization, string?[] Tags, bool CanHaveBody, long? ContentLength)>();
        await using var app = await StartAsync(async context =>
        {
            var request = context.Request;
            requests.Enqueue((request.Method, request.Path.ToString(), request.Headers.Authorization.ToString(),
                request.Headers.IfMatch.ToArray(), context.Features.GetRequiredFeature<IHttpRequestBodyDetectionFeature>().CanHaveBody,
                request.ContentLength));
            if (HttpMethods.IsGet(request.Method)) context.Response.Headers.ETag = Tag;
            await context.Response.WriteAsync("{\"Generation\":1,\"message\":\"" + Credential + "\"}", ct);
        }, ct);

        var result = await RunAsync(app, ct, "--json");
        Assert.Equal(0, result.ExitCode);
        Assert.Equal(Generation + Environment.NewLine, Encoding.UTF8.GetString(result.Stdout));
        Assert.Empty(result.Stderr);
        Assert.Collection(requests,
            request =>
            {
                Assert.Equal("GET", request.Method);
                Assert.Equal("/admin/config/reload", request.Path);
                Assert.Equal("Bearer " + Credential, request.Authorization);
                Assert.Empty(request.Tags);
                Assert.False(request.CanHaveBody);
            },
            request =>
            {
                Assert.Equal("POST", request.Method);
                Assert.Equal("/admin/config/reload", request.Path);
                Assert.Equal("Bearer " + Credential, request.Authorization);
                Assert.Equal(Tag, Assert.Single(request.Tags));
                Assert.False(request.CanHaveBody);
                Assert.True(request.ContentLength is null or 0);
            });
    }

    [Theory(Timeout = 30_000)]
    [InlineData(null, false, Generation)]
    [InlineData("W/\"weak\"", false, Generation)]
    [InlineData("*", false, Generation)]
    [InlineData("unquoted", false, Generation)]
    [InlineData("\"one\", \"two\"", false, Generation)]
    [InlineData(Tag, true, Generation)]
    [InlineData(Tag, false, """{"Generation":1,"Generation":1}""")]
    [InlineData(Tag, false, """{"generation":1}""")]
    [InlineData(Tag, false, """{"Generation":0}""")]
    public async Task InvalidGenerationObservationNeverSendsAnApply(string? etag, bool duplicate, string body)
    {
        using var bound = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = bound.Token;
        var requests = new ConcurrentQueue<string>();
        await using var app = await StartAsync(async context =>
        {
            requests.Enqueue(context.Request.Method);
            if (etag is not null)
            {
                context.Response.Headers.ETag = etag;
                if (duplicate) context.Response.Headers.Append("ETag", etag);
            }
            await context.Response.WriteAsync(body, ct);
        }, ct);

        AssertFailure(await RunAsync(app, ct), InvalidResponse);
        Assert.Equal(["GET"], requests.ToArray());
    }

    [Theory(Timeout = 30_000)]
    [InlineData(true, 401, "reload_unauthorized", "rejected the reload credential")]
    [InlineData(true, 404, "", "does not expose the reload endpoint")]
    [InlineData(false, 400, "invalid_reload_request", "rejected the conditional reload request")]
    [InlineData(false, 409, "reload_busy", "router is busy")]
    [InlineData(false, 412, "reload_stale", "generation changed")]
    [InlineData(false, 422, "reload_invalid_config", "could not read or validate its startup configuration")]
    [InlineData(false, 422, "reload_requires_restart", "requires a restart")]
    [InlineData(false, 503, "reload_unavailable", "Reload is unavailable")]
    [InlineData(false, 200, "", InvalidResponse)]
    [InlineData(false, 206, "", InvalidResponse)]
    [InlineData(true, 307, "", InvalidResponse)]
    [InlineData(false, 307, "", InvalidResponse)]
    public async Task FailedReloadKeepsThePeerBodyPrivateAndDoesNotRetry(bool observation, int status, string code, string expected)
    {
        using var bound = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = bound.Token;
        var requests = new ConcurrentQueue<string>();
        await using var app = await StartAsync(async context =>
        {
            requests.Enqueue(context.Request.Method + " " + context.Request.Path);
            if (context.Request.Path.StartsWithSegments("/elsewhere")) return;
            if (!observation && HttpMethods.IsGet(context.Request.Method))
            {
                context.Response.Headers.ETag = Tag;
                await context.Response.WriteAsync(Generation, ct);
                return;
            }
            context.Response.StatusCode = status;
            if (status == 307) context.Response.Headers.Location = "/elsewhere";
            var body = code.Length == 0 ? Credential : "{\"error\":{\"code\":\"" + code + "\",\"message\":\"" + Credential + "\"}}";
            await context.Response.WriteAsync(body, ct);
        }, ct);

        AssertFailure(await RunAsync(app, ct, "--json"), expected);
        Assert.Equal(observation ? ["GET /admin/config/reload"] : ["GET /admin/config/reload", "POST /admin/config/reload"],
            requests.ToArray());
    }

    [Theory(Timeout = 30_000)]
    [InlineData(401, "rejected the reload credential")]
    [InlineData(404, "does not expose the reload endpoint")]
    [InlineData(503, "Reload is unavailable")]
    public async Task OversizedProxyReplyKeepsTheStatusDiagnostic(int status, string expected)
    {
        using var bound = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = bound.Token;
        var requests = new ConcurrentQueue<string>();
        var body = new string('x', 8192) + Credential;
        await using var app = await StartAsync(async context =>
        {
            requests.Enqueue(context.Request.Method);
            context.Response.StatusCode = status;
            context.Response.ContentLength = Encoding.UTF8.GetByteCount(body);
            await context.Response.WriteAsync(body, ct);
        }, ct);

        AssertFailure(await RunAsync(app, ct), expected);
        Assert.Equal(["GET"], requests.ToArray());
    }

    private static void AssertFailure(ProcessResult result, string expected)
    {
        Assert.Equal(1, result.ExitCode);
        Assert.Empty(result.Stdout);
        var error = Encoding.UTF8.GetString(result.Stderr);
        Assert.Contains(expected, error, StringComparison.Ordinal);
        Assert.DoesNotContain(Credential, error, StringComparison.Ordinal);
    }

    private static Task<ProcessResult> RunAsync(WebApplication app, CancellationToken ct, params string[] args) =>
        RunCliAsync("reload", ["--server", app.Urls.Single(), .. args], null, ct, process =>
        {
            process.Environment["ARBOREAL_ROUTER_RELOAD_TOKEN"] = Credential;
            Assert.DoesNotContain(Credential, process.ArgumentList);
        });

    private static async Task<WebApplication> StartAsync(RequestDelegate receive, CancellationToken ct)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        var app = builder.Build();
        app.Run(receive);
        try
        {
            await app.StartAsync(ct);
            return app;
        }
        catch
        {
            await app.DisposeAsync();
            throw;
        }
    }
}
