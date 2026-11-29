using System.Collections.Frozen;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Serialization;
using Arboreal.InferenceRouter.Lifecycle;

namespace Arboreal.InferenceRouter.Server;

internal sealed record ProtectedCallerEnrollment(string ProofSha256, string Owner, string? Group,
    OwnedInferencePermission Permissions, string[]? Allow, string[]? Deny,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? NewRootIntent = null);

// The proof is an opaque credential, never an assertion of the caller's owner or permissions.
internal sealed class ProtectedCallerVerifier
{
    private const string Bearer = "Bearer ";
    private const OwnedInferencePermission PrivatePermissions = OwnedInferencePermission.Inference |
        OwnedInferencePermission.Read | OwnedInferencePermission.Cancel;
    private readonly FrozenDictionary<string, VerifiedInferenceScope> _scopes;

    internal ProtectedCallerVerifier(IReadOnlyList<ProtectedCallerEnrollment> callers,
        OwnedInferencePermission permitted = PrivatePermissions)
    {
        if (callers.Count is < 1 or > 128) throw new RouterConfigException("Protected ingress requires enrolled callers.");
        var scopes = new Dictionary<string, VerifiedInferenceScope>(StringComparer.Ordinal);
        foreach (var caller in callers)
        {
            if (caller is null || !OperationHeadProtocol.IsCanonicalDigest(caller.ProofSha256) ||
                !ValidBinding(caller) || caller.Permissions == OwnedInferencePermission.None ||
                (caller.Permissions & ~permitted) != OwnedInferencePermission.None ||
                caller.Allow is { Length: > 32 } || caller.Deny is { Length: > 32 } ||
                !scopes.TryAdd(caller.ProofSha256, new(caller.Owner, caller.Permissions,
                    newRootIntent: caller.NewRootIntent, existingGroup: caller.Group, allow: caller.Allow, deny: caller.Deny)))
                throw new RouterConfigException("Protected ingress has an invalid caller enrollment.");
        }
        _scopes = scopes.ToFrozenDictionary(StringComparer.Ordinal);
    }

    internal IReadOnlyCollection<VerifiedInferenceScope> Scopes => _scopes.Values;

    private static bool ValidBinding(ProtectedCallerEnrollment caller)
    {
        if (caller.NewRootIntent is { } intent)
            return caller.Group is null && OwnedPrivatePolicy.IsIdentifier(intent) &&
                caller.Permissions.HasFlag(OwnedInferencePermission.CreateRoot | OwnedInferencePermission.Read) &&
                (caller.Permissions & (OwnedInferencePermission.CommercialInference | OwnedInferencePermission.Tune)) == OwnedInferencePermission.None;
        return !caller.Permissions.HasFlag(OwnedInferencePermission.CreateRoot) &&
            Guid.TryParseExact(caller.Group, "N", out var id) && caller.Group == id.ToString("N");
    }

    internal ValueTask<VerifiedInferenceScope?> VerifyAsync(HttpContext context, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (ReadProof(context.Request) is not { } authorization) return ValueTask.FromResult<VerifiedInferenceScope?>(null);
        return ValueTask.FromResult(_scopes.GetValueOrDefault(ProofDigest(authorization)));
    }

    internal static string ProofDigest(string authorization)
    {
        Span<byte> proof = stackalloc byte[43];
        Encoding.ASCII.GetBytes(authorization.AsSpan(Bearer.Length), proof);
        return Convert.ToHexString(SHA256.HashData(proof));
    }

    internal static string? ReadProof(HttpRequest request) => request.Headers.Authorization is [var value] &&
        IsAuthorization(value) ? value : null;

    internal static bool IsAuthorization(string? value) => value is { Length: 50 } &&
        value.StartsWith(Bearer, StringComparison.Ordinal) && IsOpaque(value.AsSpan(Bearer.Length));

    private static bool IsOpaque(ReadOnlySpan<char> proof)
    {
        foreach (var ch in proof)
            if (!char.IsAsciiLetterOrDigit(ch) && ch is not ('-' or '_')) return false;
        return true;
    }
}
