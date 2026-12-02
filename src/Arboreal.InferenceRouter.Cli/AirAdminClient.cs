using System.Diagnostics.CodeAnalysis;

namespace Arboreal.InferenceRouter.Cli;

internal static class AirAdminClient
{
    private const string CredentialVariable = "ARBOREAL_ROUTER_RELOAD_TOKEN";
    internal const string MissingCredential = "Supply the router's admin credential in --token-file or ARBOREAL_ROUTER_RELOAD_TOKEN.";

    internal static bool TryReadAddress(string? server, [NotNullWhen(true)] out Uri? address) =>
        Uri.TryCreate(server ?? Program.DefaultServer, UriKind.Absolute, out address) &&
        address.Scheme is ("http" or "https") && address.UserInfo.Length == 0 &&
        address.Query.Length == 0 && address.Fragment.Length == 0;

    internal static async Task<string?> ReadCredentialAsync(string? tokenFile)
    {
        var token = tokenFile is null ? Environment.GetEnvironmentVariable(CredentialVariable) :
            (await File.ReadAllTextAsync(tokenFile).ConfigureAwait(false)).TrimEnd('\r', '\n');
        return string.IsNullOrWhiteSpace(token) || token.Any(char.IsControl) ? null : token;
    }
}
