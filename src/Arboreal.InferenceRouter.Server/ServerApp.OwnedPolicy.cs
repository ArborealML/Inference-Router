using System.Text.Json;
using Microsoft.AspNetCore.Http;

namespace Arboreal.InferenceRouter.Server;

/// <summary>Supplies a verified authority independently of the router's HTTP configuration.</summary>
public sealed class OwnedPrivateServerComposition
{
    public OwnedPrivateServerComposition(OwnedPolicyStore store, IEnumerable<PrivateDestinationEnrollment> destinations,
        Func<HttpContext, CancellationToken, ValueTask<VerifiedInferenceScope?>> verify)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(destinations);
        ArgumentNullException.ThrowIfNull(verify);
        Policy = new OwnedPrivatePolicy(store, destinations);
        Verify = verify;
    }

    internal OwnedPrivatePolicy Policy { get; }
    internal Func<HttpContext, CancellationToken, ValueTask<VerifiedInferenceScope?>> Verify { get; }
    internal Func<OwnedPolicyGroup, string, long, bool, CancellationToken, ValueTask<bool>>? SubmitLoweringIntent { get; set; }
    internal Func<OwnedPolicyGroup, string, long, string, CancellationToken, ValueTask<bool>>? SubmitUserLowering { get; init; }
    internal Func<VerifiedInferenceScope, OwnedPolicyGroup, CancellationToken, ValueTask<bool>>? ConfirmRoot { get; init; }
}

internal sealed record OwnedLoweringIntent(string Operation, Guid PolicyStore, string Group, long ExpectedRevision, bool Sensitive);
internal sealed record OwnedRootBinding(Guid PolicyStore, string Group, long Revision, bool Sensitive, string AdmissionState);

public static partial class ServerApp
{
    private const string PolicyGroupHeader = "X-Inference-Policy-Group";
    private const string SensitivityPath = "/admin/policy/sensitivity";
    private const string UserLoweringPath = "/admin/policy/sensitivity/lower";
    private const string LoweringIntentPath = "/admin/policy/sensitivity/intent";
    private const string RootBindingPath = "/admin/policy/root";
    private static readonly object OwnedRequestKey = new();

    /// <summary>Builds a server bound to the deployment's verified identity and private destination authority.
    /// The deployment retains ownership of the policy store until the application has stopped.</summary>
    public static WebApplication BuildOwnedPrivate(string[] args, OwnedPrivateServerComposition composition,
        string? configPath = null, RouterConfig? configOverride = null)
    {
        ArgumentNullException.ThrowIfNull(composition);
        return Build(args, configPath, configOverride, TimeProvider.System, ownedComposition: composition);
    }

    private sealed record OwnedHttpRequest(VerifiedInferenceScope Scope, string? RequestedGroup, OwnedPolicyGroup? Group);

    private static OwnedHttpRequest? ReadOwnedRequest(HttpContext ctx) =>
        ctx.Items.TryGetValue(OwnedRequestKey, out var item) ? item as OwnedHttpRequest : null;

    private static Task OwnedScopeError(HttpContext ctx) => WriteErrorAsync(ctx, 403, "verified_scope_required",
        "a verified owned inference scope is required");

    private static async Task AuthorizeOwnedRequestAsync(HttpContext ctx, RequestDelegate next,
        OwnedPrivateServerComposition composition)
    {
        var path = new PathString(ctx.Request.Path.Value?.TrimEnd('/'));
        if (path.Equals("/healthz", StringComparison.OrdinalIgnoreCase))
        {
            await next(ctx).ConfigureAwait(false);
            return;
        }

        var operation = RequestedOperation(ctx.Request, path);
        var router = ctx.RequestServices.GetRequiredService<RouterCore>();
        ctx.Response.Headers.CacheControl = "no-store";
        try
        {
            var scope = await composition.Verify(ctx, ctx.RequestAborted).ConfigureAwait(false);
            if (scope is null || !scope.Permits(operation) ||
                operation == OwnedInferencePermission.EscalateSensitivity && scope.ExistingGroup is null &&
                !scope.Permits(OwnedInferencePermission.CreateRoot))
                throw RouterCore.ScopeRequired();
            if (operation != OwnedInferencePermission.Administer)
            {
                var groupId = ReadPolicyGroupHeader(ctx);
                var bindingRoot = operation == OwnedInferencePermission.CreateRoot;
                if (bindingRoot
                    ? groupId is not null || ctx.Request.QueryString.HasValue || ctx.Request.ContentLength is > 0 ||
                        ctx.Request.Headers.ContainsKey("Transfer-Encoding")
                    : scope.Permits(OwnedInferencePermission.CreateRoot) && groupId is null)
                    throw RouterCore.ScopeRequired();
                OwnedPolicyGroup? group = null;
                if (operation != OwnedInferencePermission.Inference || scope.ExistingGroup is not null || groupId is not null)
                    group = await router.ResolveOwnedPolicyAsync(scope, groupId, operation, bindingRoot, ctx.RequestAborted).ConfigureAwait(false);
                else if (scope.NewRootIntent is null)
                    throw new RouterRequestException("policy_group_unavailable", "the authorized policy group could not be resolved");
                ctx.Items[OwnedRequestKey] = new OwnedHttpRequest(scope, groupId, group);
            }
        }
        catch (RouterRequestException error)
        {
            await WriteErrorAsync(ctx, MapStatus(error.Code), error.Code, error.Message).ConfigureAwait(false);
            return;
        }
        catch (Exception error) when (!ctx.RequestAborted.IsCancellationRequested && OwnedPrivatePolicy.IsRecoverableAuthorityFailure(error))
        {
            await WriteErrorAsync(ctx, 403, "verified_scope_required", "a verified owned inference scope is required").ConfigureAwait(false);
            return;
        }
        await next(ctx).ConfigureAwait(false);
    }

    private static async Task HandleOwnedRootAsync(HttpContext ctx, OwnedPrivateServerComposition composition)
    {
        if (ReadOwnedRequest(ctx) is not { Group: { } group, Scope: { } scope } || !composition.Policy.Store.IsCurrent(group))
        {
            await OwnedScopeError(ctx).ConfigureAwait(false);
            return;
        }
        var store = composition.Policy.Store;
        if (composition.ConfirmRoot is { } confirm)
        {
            try
            {
                if (!await confirm(scope, group, ctx.RequestAborted).ConfigureAwait(false))
                {
                    await WriteErrorAsync(ctx, 409, "policy_transition_pending", "the root association requires current authority confirmation")
                        .ConfigureAwait(false);
                    return;
                }
            }
            catch (Exception error) when (!ctx.RequestAborted.IsCancellationRequested && OwnedPrivatePolicy.IsRecoverableAuthorityFailure(error))
            {
                await WriteErrorAsync(ctx, 503, "policy_authority_unavailable", "the root association could not be confirmed")
                    .ConfigureAwait(false);
                return;
            }
        }
        var status = store.ReadEffectivePolicy(group.Key);
        ctx.Response.Headers[PolicyGroupHeader] = group.Group;
        await AirJson.WriteAsync(ctx.Response, new OwnedRootBinding(store.Identity, group.Group, status?.Revision ?? group.Revision,
            status?.Sensitive ?? group.Sensitive, status?.AdmissionState ?? "confirmed"),
            AirServerJson.AirServerContext.Default.OwnedRootBinding, ctx.RequestAborted).ConfigureAwait(false);
    }

    private static async Task HandleOwnedSensitivityAsync(HttpContext ctx, RouterCore router,
        OwnedPrivateServerComposition? lowering = null)
    {
        if (ReadOwnedRequest(ctx)?.Group is not { } group)
        {
            await OwnedScopeError(ctx).ConfigureAwait(false);
            return;
        }

        var cancellationToken = ctx.RequestAborted;
        var body = await ReadBodyAsync(ctx, router, cancellationToken).ConfigureAwait(false);
        if (body is null) return;
        try
        {
            using var document = JsonDocument.Parse(body, new JsonDocumentOptions { AllowDuplicateProperties = false });
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object || root.EnumerateObject().Any(static property =>
                    property.Name is not ("operation" or "expectedRevision" or "sensitive")) ||
                !root.TryGetProperty("operation", out var operation) || operation.ValueKind != JsonValueKind.String ||
                !OwnedPrivatePolicy.IsIdentifier(operation.GetString()) ||
                !root.TryGetProperty("expectedRevision", out var revision) || revision.ValueKind != JsonValueKind.Number ||
                !revision.TryGetInt64(out var expected) || expected <= 0 ||
                !root.TryGetProperty("sensitive", out var target) || target.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                throw InvalidMutation();
            var id = operation.GetString()!;
            if (lowering is not null)
            {
                if (target.GetBoolean()) throw InvalidMutation();
                await SubmitOwnedLoweringIntentAsync(ctx, lowering, group, id, expected, cancellationToken).ConfigureAwait(false);
                return;
            }
            if (!target.GetBoolean())
                throw new RouterRequestException("policy_capability_unavailable", "lowering sensitivity is unavailable");

            var outcome = await router.EscalateOwnedSensitivityAsync(group, id, expected, cancellationToken)
                .ConfigureAwait(false);
            await AirJson.WriteAsync(ctx.Response, outcome, AirServerJson.AirServerContext.Default.OwnedSensitivityOutcome,
                cancellationToken).ConfigureAwait(false);
        }
        catch (JsonException)
        {
            var error = InvalidMutation();
            await WriteErrorAsync(ctx, 400, error.Code, error.Message).ConfigureAwait(false);
        }
        catch (RouterRequestException error)
        {
            await WriteErrorAsync(ctx, error.Code == "invalid_request" ? 400 : MapStatus(error.Code), error.Code, error.Message)
                .ConfigureAwait(false);
        }

        static RouterRequestException InvalidMutation() =>
            new("invalid_request", "sensitivity requires an operation, a positive expected revision and a boolean target");
    }

    private static async Task SubmitOwnedLoweringIntentAsync(HttpContext ctx, OwnedPrivateServerComposition composition,
        OwnedPolicyGroup group, string operation, long expectedRevision, CancellationToken ct)
    {
        var store = composition.Policy.Store;
        var isNew = store.IsNewLoweringIntent(group, operation, expectedRevision);
        bool accepted;
        try
        {
            if (ctx.Request.Path.Equals(UserLoweringPath, StringComparison.OrdinalIgnoreCase))
                accepted = composition.SubmitUserLowering is { } command && ProtectedCallerVerifier.ReadProof(ctx.Request) is { } proof &&
                    (!isNew || await command(group, operation, expectedRevision, proof, ct).ConfigureAwait(false));
            else
                accepted = composition.SubmitLoweringIntent is { } submit &&
                    await submit(group, operation, expectedRevision, isNew, ct).ConfigureAwait(false);
        }
        catch (Exception error) when (!ct.IsCancellationRequested && OwnedPrivatePolicy.IsRecoverableAuthorityFailure(error))
        {
            throw new RouterRequestException("policy_authority_unavailable", "the independent policy authority could not accept the intent");
        }
        if (!accepted)
            throw new RouterRequestException("policy_capability_unavailable", "lowering sensitivity is unavailable");
        ctx.Response.StatusCode = StatusCodes.Status202Accepted;
        await AirJson.WriteAsync(ctx.Response, new OwnedLoweringIntent(operation, store.Identity, group.Group,
            expectedRevision, Sensitive: false), AirServerJson.AirServerContext.Default.OwnedLoweringIntent, ct).ConfigureAwait(false);
    }

    private static string? ReadPolicyGroupHeader(HttpContext ctx)
    {
        if (!ctx.Request.Headers.TryGetValue(PolicyGroupHeader, out var value)) return null;
        if (value.Count == 1 && value[0] is { Length: 32 } text &&
            Guid.TryParseExact(text, "N", out var id) && text == id.ToString("N")) return text;
        throw new RouterRequestException("policy_group_unavailable", "the authorized policy group could not be resolved");
    }

    private static OwnedInferencePermission RequestedOperation(HttpRequest request, PathString path)
    {
        if (path.Equals("/v1/chat/completions", StringComparison.OrdinalIgnoreCase) ||
            path.Equals("/v1/completions", StringComparison.OrdinalIgnoreCase)) return OwnedInferencePermission.Inference;
        if (path.Equals("/v1/models", StringComparison.OrdinalIgnoreCase) ||
            path.Equals("/admin/catalog", StringComparison.OrdinalIgnoreCase) ||
            path.Equals("/admin/status", StringComparison.OrdinalIgnoreCase) ||
            path.Equals("/admin/events", StringComparison.OrdinalIgnoreCase)) return OwnedInferencePermission.Read;
        if (path.Equals("/admin/threads", StringComparison.OrdinalIgnoreCase)) return OwnedInferencePermission.ControlThread;
        if (HttpMethods.IsPost(request.Method) && path.Equals(UserLoweringPath, StringComparison.OrdinalIgnoreCase))
            return OwnedInferencePermission.LowerSensitivity;
        if (HttpMethods.IsPost(request.Method) && (path.Equals(SensitivityPath, StringComparison.OrdinalIgnoreCase) ||
            path.Equals(LoweringIntentPath, StringComparison.OrdinalIgnoreCase)))
            return OwnedInferencePermission.EscalateSensitivity;
        if (HttpMethods.IsPost(request.Method) && path.Equals(RootBindingPath, StringComparison.OrdinalIgnoreCase))
            return OwnedInferencePermission.CreateRoot;
        if (path.StartsWithSegments("/admin/tickets", StringComparison.OrdinalIgnoreCase))
            return HttpMethods.IsDelete(request.Method) ? OwnedInferencePermission.Cancel : OwnedInferencePermission.Read;
        return OwnedInferencePermission.Administer;
    }
}
