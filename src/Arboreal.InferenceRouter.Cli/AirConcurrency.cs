using System.Globalization;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace Arboreal.InferenceRouter.Cli;

internal static class AirConcurrency
{
    internal static async Task<int> RunAsync(string[] args, bool json)
    {
        var remaining = args.Where(static argument => argument != "--json").ToArray();
        if (remaining is ["--help" or "-h"]) return Usage(error: false);

        var method = HttpMethod.Get;
        var start = 0;
        var target = 0;
        if (remaining is ["set", var value, ..] &&
            int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out target) && target > 0)
        {
            method = HttpMethod.Put;
            start = 2;
        }
        else if (remaining is ["clear", ..])
        {
            method = HttpMethod.Delete;
            start = 1;
        }
        else if (remaining is ["get", ..])
            start = 1;

        string? server = null, host = null, engine = null, tokenFile = null;
        for (var i = start; i < remaining.Length; i += 2)
        {
            if (i + 1 == remaining.Length || string.IsNullOrWhiteSpace(remaining[i + 1]) ||
                remaining[i + 1][0] == '-') return Usage(error: true);
            var option = remaining[i + 1];
            switch (remaining[i])
            {
                case "-s" or "--server" when server is null: server = option; break;
                case "--host" when host is null: host = option; break;
                case "-e" or "--engine" when engine is null: engine = option; break;
                case "--token-file" when tokenFile is null: tokenFile = option; break;
                default: return Usage(error: true);
            }
        }
        server ??= Program.DefaultServer;
        if (!Uri.TryCreate(server, UriKind.Absolute, out var address) || address.Scheme is not ("http" or "https") ||
            address.UserInfo.Length != 0 || address.Query.Length != 0 || address.Fragment.Length != 0)
        {
            Console.Error.WriteLine("The concurrency command requires a valid HTTP or HTTPS router URL.");
            return 2;
        }

        try
        {
            var token = tokenFile is null ? Environment.GetEnvironmentVariable("ARBOREAL_ROUTER_RELOAD_TOKEN") :
                (await File.ReadAllTextAsync(tokenFile).ConfigureAwait(false)).TrimEnd('\r', '\n');
            if (string.IsNullOrWhiteSpace(token) || token.Any(static character => char.IsControl(character)))
            {
                Console.Error.WriteLine("Supply the router's admin credential in --token-file or ARBOREAL_ROUTER_RELOAD_TOKEN.");
                return 2;
            }

            using var handler = new HttpClientHandler { AllowAutoRedirect = false };
            using var client = new HttpClient(handler, disposeHandler: false);
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
            using var response = await client.GetAsync(ScopeUri(address, host, engine)).ConfigureAwait(false);
            var body = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
            if (method == HttpMethod.Get || !response.IsSuccessStatusCode)
                return Print(response, body, json);

            using var scope = JsonDocument.Parse(body);
            var root = scope.RootElement;
            if (response.Headers.ETag is not { IsWeak: false } tag || root.ValueKind != JsonValueKind.Object ||
                !TryReadScopeName(root, "Host", out host) || !TryReadScopeName(root, "Engine", out engine))
            {
                Console.Error.WriteLine("The router returned no verified concurrency scope.");
                return 1;
            }
            using var mutation = new HttpRequestMessage(method, ScopeUri(address, host, engine));
            mutation.Headers.IfMatch.Add(tag);
            if (method == HttpMethod.Put)
                mutation.Content = new StringContent(string.Create(CultureInfo.InvariantCulture, $"{{\"target\":{target}}}"),
                    Encoding.UTF8, "application/json");
            using var updated = await client.SendAsync(mutation).ConfigureAwait(false);
            return Print(updated, await updated.Content.ReadAsStringAsync().ConfigureAwait(false), json);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or HttpRequestException or
            OperationCanceledException or JsonException or FormatException)
        {
            Console.Error.WriteLine("Could not read the credential or complete the router concurrency request.");
            return 1;
        }
    }

    private static bool TryReadScopeName(JsonElement root, string key, out string? value)
    {
        value = root.TryGetProperty(key, out var member) && member.ValueKind == JsonValueKind.String ? member.GetString() : null;
        return !string.IsNullOrWhiteSpace(value);
    }

    private static Uri ScopeUri(Uri server, string? host, string? engine)
    {
        var query = host is null ? string.Empty : "host=" + Uri.EscapeDataString(host);
        if (engine is not null)
            query += (query.Length == 0 ? "" : "&") + "engine=" + Uri.EscapeDataString(engine);
        return new(server.AbsoluteUri.TrimEnd('/') + "/admin/concurrency" + (query.Length == 0 ? "" : "?" + query));
    }

    private static int Print(HttpResponseMessage response, string body, bool json)
    {
        CliOutput.Print(body, ResponseView.Concurrency, json, (int)response.StatusCode);
        return response.IsSuccessStatusCode ? 0 : 1;
    }

    private static int Usage(bool error)
    {
        var output = error ? Console.Error : Console.Out;
        output.WriteLine("usage: air concurrency [get|set N|clear] [--host ID] [--engine NAME] [--server URL] [--token-file FILE] [--json]");
        return error ? 2 : 0;
    }
}
