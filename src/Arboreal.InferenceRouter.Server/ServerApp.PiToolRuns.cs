using System.Net;

namespace Arboreal.InferenceRouter.Server;

public static partial class ServerApp
{
    private const string PiToolRunPath = "/v1/air/tool-run";
    private const string PiToolRunHeader = "X-Inference-Tool-Run";
    private const string PiToolRunEndHeader = "X-Inference-Tool-Run-End";
    private const string PiToolRunProtocol = "X-Air-Tool-Run-Protocol";
    private const string PiToolRunVersion = "tool-run-v1";

    private static bool IsLocalOrdinaryPiToolRun(HttpContext ctx, RouterCore router) =>
        !router.RequiresOwnedPolicy && ReadOwnedRequest(ctx) is null &&
        ctx.Connection.RemoteIpAddress is { } peer && IPAddress.IsLoopback(peer);

    private static Guid? ReadPiToolRunHeader(HttpContext ctx)
    {
        if (!ctx.Request.Headers.TryGetValue(PiToolRunHeader, out var values)) return null;
        return values.Count == 1 && values[0] is { Length: 32 } value && Guid.TryParseExact(value, "N", out var id)
            ? id : Guid.Empty;
    }

    private static async Task HandlePiToolRun(HttpContext ctx, RouterCore router)
    {
        ctx.Response.Headers.CacheControl = "no-store";
        if (!IsLocalOrdinaryPiToolRun(ctx, router))
        {
            await WriteErrorAsync(ctx, 403, "tool_run_unavailable", "tool run control requires a local ordinary connection").ConfigureAwait(false);
            return;
        }

        string? thread;
        try { thread = InferenceThreadFromHeader(ctx); }
        catch (RouterRequestException error)
        {
            await WriteErrorAsync(ctx, 400, error.Code, error.Message).ConfigureAwait(false);
            return;
        }
        if (thread is not { Length: <= 256 })
        {
            await WriteErrorAsync(ctx, 400, "invalid_request", "tool run control requires a thread name of 256 characters or fewer").ConfigureAwait(false);
            return;
        }

        if (HttpMethods.IsDelete(ctx.Request.Method))
        {
            if (ReadPiToolRunHeader(ctx) is not { } capability || capability == Guid.Empty)
            {
                await WriteErrorAsync(ctx, 400, "invalid_request", "tool run end requires a capability").ConfigureAwait(false);
                return;
            }
            var reason = ctx.Request.Headers[PiToolRunEndHeader].Count == 1 ? ctx.Request.Headers[PiToolRunEndHeader][0] switch
            {
                "user_cancelled" => RouterCore.PiToolRunEndReason.UserCancelled,
                "settled" => RouterCore.PiToolRunEndReason.Settled,
                "superseded" => RouterCore.PiToolRunEndReason.Superseded,
                _ => (RouterCore.PiToolRunEndReason?)null,
            } : null;
            if (reason is null)
            {
                await WriteErrorAsync(ctx, 400, "invalid_request", "tool run end requires one supported end reason").ConfigureAwait(false);
                return;
            }
            router.EndPiToolRun(thread, capability, reason.Value);
        }
        else
        {
            if (router.OpenPiToolRun(thread) is not { } capability)
            {
                await WriteErrorAsync(ctx, 503, "tool_run_unavailable", "tool run registration is unavailable").ConfigureAwait(false);
                return;
            }
            ctx.Response.Headers[PiToolRunHeader] = capability.ToString("N");
        }
        ctx.Response.StatusCode = 204;
    }
}
