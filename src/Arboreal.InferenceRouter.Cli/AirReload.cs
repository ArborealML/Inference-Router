using System.Diagnostics.CodeAnalysis;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;

namespace Arboreal.InferenceRouter.Cli;

internal static class AirReload
{
    private const string Usage = "usage: air reload [--server URL] [--token-file FILE] [--json]";
    private const string InvalidResponse = "The router returned an invalid reload response.";
    private const int MaxReplyBytes = 4096;
    private static readonly JsonDocumentOptions s_jsonOptions = new() { AllowDuplicateProperties = false, MaxDepth = 4 };

    internal static async Task<int> RunAsync(string[] args, bool json)
    {
        var options = args.Where(static argument => argument != "--json").ToArray();
        if (options is ["--help" or "-h"])
        {
            Console.WriteLine(Usage);
            return 0;
        }

        string? server = null, tokenFile = null;
        for (var index = 0; index < options.Length; index += 2)
        {
            if (index + 1 == options.Length || string.IsNullOrWhiteSpace(options[index + 1]) ||
                options[index + 1][0] == '-') return Fail(Usage, exitCode: 2);
            switch (options[index])
            {
                case "-s" or "--server" when server is null: server = options[index + 1]; break;
                case "--token-file" when tokenFile is null: tokenFile = options[index + 1]; break;
                default: return Fail(Usage, exitCode: 2);
            }
        }
        if (!AirAdminClient.TryReadAddress(server, out var address))
            return Fail("The reload command requires a valid HTTP or HTTPS router URL.", exitCode: 2);

        try
        {
            var credential = await AirAdminClient.ReadCredentialAsync(tokenFile).ConfigureAwait(false);
            if (credential is null) return Fail(AirAdminClient.MissingCredential, exitCode: 2);

            var endpoint = new Uri(address.AbsoluteUri.TrimEnd('/') + "/admin/config/reload");
            using var handler = new SocketsHttpHandler { AllowAutoRedirect = false, MaxResponseDrainSize = 0 };
            using var client = new HttpClient(handler, disposeHandler: false);
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", credential);
            EntityTagHeaderValue? tag;
            using (var deadline = new CancellationTokenSource(client.Timeout))
            using (var current = await client.GetAsync(endpoint, HttpCompletionOption.ResponseHeadersRead, deadline.Token).ConfigureAwait(false))
            {
                if (current.StatusCode != HttpStatusCode.OK) return await ReportFailureAsync(current, deadline.Token).ConfigureAwait(false);
                if (!TryReadTag(current, out tag) ||
                    !TryReadGeneration(await ReadBodyAsync(current.Content, deadline.Token).ConfigureAwait(false), out _))
                    return Fail(InvalidResponse);
            }

            using var apply = new HttpRequestMessage(HttpMethod.Post, endpoint);
            apply.Headers.IfMatch.Add(tag);
            using var applyDeadline = new CancellationTokenSource(client.Timeout);
            using var result = await client.SendAsync(apply, HttpCompletionOption.ResponseHeadersRead, applyDeadline.Token).ConfigureAwait(false);
            if (result.StatusCode != HttpStatusCode.OK) return await ReportFailureAsync(result, applyDeadline.Token).ConfigureAwait(false);
            if (!TryReadGeneration(await ReadBodyAsync(result.Content, applyDeadline.Token).ConfigureAwait(false), out var generation))
                return Fail(InvalidResponse);

            Console.WriteLine(json
                ? FormattableString.Invariant($"{{\"Generation\":{generation}}}")
                : FormattableString.Invariant($"Configuration generation {generation}."));
            return 0;
        }
        catch (JsonException) { return Fail(InvalidResponse); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or HttpRequestException or
            OperationCanceledException or FormatException or ArgumentException)
        {
            return Fail("Could not read the credential or complete the router reload request.");
        }
    }

    private static bool TryReadTag(HttpResponseMessage response, [NotNullWhen(true)] out EntityTagHeaderValue? tag)
    {
        tag = null;
        if (!response.Headers.NonValidated.TryGetValues("ETag", out var values) || values.Count != 1) return false;
        var raw = values.Single();
        return EntityTagHeaderValue.TryParse(raw, out tag) && !tag.IsWeak && !tag.Equals(EntityTagHeaderValue.Any) &&
            string.Equals(raw, tag.Tag, StringComparison.Ordinal);
    }

    private static bool TryReadGeneration(ReadOnlyMemory<byte> bytes, out long generation)
    {
        generation = 0;
        using var document = JsonDocument.Parse(bytes, s_jsonOptions);
        var root = document.RootElement;
        return root.ValueKind == JsonValueKind.Object && root.TryGetProperty("Generation", out var value) &&
            value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out generation) && generation > 0;
    }

    private static async Task<byte[]> ReadBodyAsync(HttpContent content, CancellationToken cancellationToken)
    {
        await content.LoadIntoBufferAsync(MaxReplyBytes, cancellationToken).ConfigureAwait(false);
        return await content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false);
    }

    private static async Task<int> ReportFailureAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        var status = (int)response.StatusCode;
        var diagnostic = status switch
        {
            401 or 403 => "The router rejected the reload credential.",
            404 or 405 => "The router does not expose the reload endpoint. Check that the service started with reload enabled.",
            503 => "Reload is unavailable. Check that the router is running and ready.",
            _ => null,
        };
        if (diagnostic is not null) return Fail(diagnostic);
        if (status is not (400 or 409 or 412 or 422)) return Fail(InvalidResponse);

        string? code = null;
        try
        {
            using var document = JsonDocument.Parse(await ReadBodyAsync(response.Content, cancellationToken).ConfigureAwait(false), s_jsonOptions);
            var root = document.RootElement;
            if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("error", out var error) &&
                error.ValueKind == JsonValueKind.Object && error.TryGetProperty("code", out var value) &&
                value.ValueKind == JsonValueKind.String) code = value.GetString();
        }
        catch (JsonException) { /* A proxy or disabled listener can return a response without a JSON error. */ }

        return Fail((status, code) switch
        {
            (400, "invalid_reload_request") => "The router rejected the conditional reload request.",
            (409, "reload_busy") => "The router is busy. Try again after active work finishes.",
            (412, "reload_stale") => "The configuration generation changed. Run air reload again to read the current generation.",
            (422, "reload_invalid_config") => "The router could not read or validate its startup configuration.",
            (422, "reload_requires_restart") => "The configuration change requires a restart of the target router.",
            _ => InvalidResponse,
        });
    }

    private static int Fail(string message, int exitCode = 1)
    {
        Console.Error.WriteLine(message);
        return exitCode;
    }
}
