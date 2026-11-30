using System.Text.Json;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Net.Http.Headers;

namespace Arboreal.InferenceRouter.Server;

public static partial class ServerApp
{
    private sealed partial class FileReloadEndpoint
    {
        internal async Task ConcurrencyAsync(HttpContext context, RouterCore router)
        {
            context.Response.Headers.CacheControl = "no-store";
            if (!Authorized(context))
            {
                await UnauthorizedAsync(context).ConfigureAwait(false);
                return;
            }

            var request = context.Request;
            if (!TryReadSelector(request.Query, "host", out var host) ||
                !TryReadSelector(request.Query, "engine", out var engine))
            {
                await ConcurrencyRequestErrorAsync(context, "Use one nonempty host and engine selector each.").ConfigureAwait(false);
                return;
            }
            if (HttpMethods.IsGet(request.Method))
            {
                await WriteConcurrencyAsync(context, router.ReadConcurrency(host, engine)).ConfigureAwait(false);
                return;
            }

            if (host is null || engine is null || !request.Headers.TryGetValue(HeaderNames.IfMatch, out var tags) ||
                tags.Count != 1 || !EntityTagHeaderValue.TryParse(tags[0], out var tag) || tag.IsWeak || tag.Equals(EntityTagHeaderValue.Any))
            {
                await ConcurrencyRequestErrorAsync(context, "Send the current concurrency ETag and exact host and engine.")
                    .ConfigureAwait(false);
                return;
            }

            var caller = context.RequestAborted;
            int? desired = null;
            if (HttpMethods.IsPut(request.Method))
            {
                var bytes = await ReadBodyAsync(context, router, caller).ConfigureAwait(false);
                if (bytes is null) return;
                if (!TryReadConcurrencyTarget(bytes, out var target))
                {
                    await ConcurrencyRequestErrorAsync(context, "Send one positive integer target.").ConfigureAwait(false);
                    return;
                }
                desired = target;
            }
            else if (request.ContentLength is > 0 || context.Features.Get<IHttpRequestBodyDetectionFeature>()?.CanHaveBody == true)
            {
                await ConcurrencyRequestErrorAsync(context, "Leave the body empty when clearing the target.").ConfigureAwait(false);
                return;
            }

            await WriteConcurrencyAsync(context, router.ChangeConcurrency(host, engine, tag.Tag.ToString(), desired, caller))
                .ConfigureAwait(false);
        }

        private static bool TryReadSelector(IQueryCollection query, string key, out string? value)
        {
            value = null;
            if (!query.TryGetValue(key, out var values)) return true;
            if (values.Count != 1 || string.IsNullOrWhiteSpace(values[0])) return false;
            value = values[0];
            return true;
        }

        private static bool TryReadConcurrencyTarget(ReadOnlyMemory<byte> bytes, out int target)
        {
            target = 0;
            try
            {
                using var json = JsonDocument.Parse(bytes);
                if (json.RootElement.ValueKind != JsonValueKind.Object) return false;
                foreach (var property in json.RootElement.EnumerateObject())
                {
                    if (target != 0 || !property.NameEquals("target") || property.Value.ValueKind != JsonValueKind.Number ||
                        !property.Value.TryGetInt32(out target) || target <= 0) return false;
                }
                return target > 0;
            }
            catch (JsonException) { return false; }
        }

        private static Task ConcurrencyRequestErrorAsync(HttpContext context, string message) =>
            WriteErrorAsync(context, 400, "invalid_concurrency_request", message);

        private static Task WriteConcurrencyAsync(HttpContext context, RouterCore.ConcurrencyResult result)
        {
            if (result.Snapshot is { } snapshot)
            {
                context.Response.Headers.ETag = result.Tag;
                return AirJson.WriteAsync(context.Response, snapshot, AirServerJson.AirServerContext.Default.AdmissionConcurrencySnapshot,
                    context.RequestAborted);
            }
            var (http, code, message) = result.Status switch
            {
                RouterCore.ConcurrencyStatus.Ambiguous => (409, "concurrency_ambiguous", "Select one resident using --host or --engine."),
                RouterCore.ConcurrencyStatus.Unavailable => (409, "concurrency_unavailable", "No verified managed resident matches the selection."),
                RouterCore.ConcurrencyStatus.IdleUnverified => (409, "concurrency_idle_unverified", "The saved target is awaiting verified residency and retirement proof."),
                RouterCore.ConcurrencyStatus.Stale => (412, "concurrency_stale", "The selected resident changed. Read its current state and retry."),
                RouterCore.ConcurrencyStatus.Closing => (503, "concurrency_unavailable", "The router is shutting down."),
                _ => (503, "concurrency_storage_failed", "The router could not save the admission target."),
            };
            return WriteErrorAsync(context, http, code, message);
        }
    }
}
