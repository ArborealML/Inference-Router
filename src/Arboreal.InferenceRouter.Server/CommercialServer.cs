using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Arboreal.InferenceRouter.Lifecycle;
using Arboreal.InferenceRouter.Server.Commissioning;

namespace Arboreal.InferenceRouter.Server;

internal sealed record CommercialPrivateEnrollment(string Engine, string Endpoint, string ModelsPath, string ServingProbePath,
    PrivateDestinationCapability Capabilities);

internal sealed record CommercialRouteEnrollment(string Provider, string ChatUri, string[] Addresses,
    string OutputCapField, int MaxProjectedBytes, int InputTokensPerByte, int InputTemplateTokens, int MaxOutputTokens,
    long MaximumCacheMicroUsd, long MaximumFeesMicroUsd, byte[]? TrustAnchor = null);

internal sealed record CommercialServerEnrollment(int Version, Guid Domain, string ConfigurationSha256, CommercialAuthorityPeer Authority,
    string PayingOwner, string PayingGroup, string BillingPeriod, byte[] BindingKey, ProtectedCallerEnrollment[] Callers,
    CommercialPrivateEnrollment[] Private, CommercialRouteEnrollment[] Routes, CommercialBudget[] Budgets,
    Dictionary<string, string> PrivateEquivalences,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] SubscriptionPlan[]? Subscriptions = null);

[JsonSourceGenerationOptions(UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow, AllowDuplicateProperties = false,
    RespectNullableAnnotations = true, RespectRequiredConstructorParameters = true)]
[JsonSerializable(typeof(CommercialServerEnrollment))]
internal sealed partial class CommercialServerJson : JsonSerializerContext;

internal static class CommercialServer
{
    private const int FileLimit = 2 * 1024 * 1024;
    private const OwnedInferencePermission Permissions = OwnedInferencePermission.Inference | OwnedInferencePermission.Read |
        OwnedInferencePermission.Cancel | OwnedInferencePermission.ControlThread | OwnedInferencePermission.EscalateSensitivity |
        OwnedInferencePermission.CommercialInference | OwnedInferencePermission.CommercialOverflow;

    [System.Diagnostics.CodeAnalysis.SuppressMessage("Microsoft.Reliability", "CA2000:Dispose objects before losing scope",
        Justification = "The process owns the combined authority session and closes it in finally after both stores retire.")]
    [System.Diagnostics.CodeAnalysis.SuppressMessage("IDisposableAnalyzers.Correctness", "IDISP001:Dispose created",
        Justification = "Finally calls DisposeAndWaitForWriterAsync on the owned policy store before closing the authority session.")]
    internal static async Task<int> RunAsync(string directory, CancellationToken ct)
    {
        var (enrollment, config, manifest) = Read(directory);
        var listen = ReadListen(config.Listen);
        var enabled = config.CommercialProviders.Where(static entry => entry.Value.Enabled).ToDictionary(StringComparer.Ordinal);
        var (routes, tariffs) = EnrollRoutes(enrollment, enabled);
        var destinations = enrollment.Private.Select(static item => new PrivateDestinationEnrollment(item.Engine,
            new Uri(item.Endpoint, UriKind.Absolute), item.ModelsPath, item.ServingProbePath, item.Capabilities)).ToArray();
        var verifier = new ProtectedCallerVerifier(enrollment.Callers, Permissions);
        var subscriptionAccounts = (enrollment.Subscriptions ?? []).Select(row => row?.Account ?? throw InvalidEnrollment())
            .ToHashSet(StringComparer.Ordinal);
        var authority = await CommercialAuthorityClient.OpenAsync(enrollment.Authority, enrollment.Domain, manifest, enabled, subscriptionAccounts, ct)
            .ConfigureAwait(false);
        OwnedPolicyStore? policy = null;
        try
        {
            policy = await OwnedPolicyStore.OpenWithGroupAuthorityAsync(Path.Combine(directory, "policy"), authority, authority,
                cancellationToken: ct).ConfigureAwait(false);
            policy.BindWriterFence(() => authority.IsCurrent, authority.TryConsumeWriter);
            var owned = new OwnedPrivateServerComposition(policy, destinations, verifier.VerifyAsync);
            owned.Policy.ValidateTopology(config, unqualifiedComposition: false);
            foreach (var caller in verifier.Scopes)
            {
                if (!owned.Policy.ValidRestrictions(caller) ||
                    caller.Permits(OwnedInferencePermission.CommercialInference) &&
                    (caller.Owner != enrollment.PayingOwner || caller.ExistingGroup != enrollment.PayingGroup ||
                     !(caller.Permits(OwnedInferencePermission.Inference) || caller.Permits(OwnedInferencePermission.Read))) ||
                    await policy.ResolveAsync(caller, caller.ExistingGroup, false, ct).ConfigureAwait(false) is not { } group ||
                    !owned.Policy.ValidRestrictions(group)) throw InvalidEnrollment();
            }
            var paying = new VerifiedInferenceScope(enrollment.PayingOwner, OwnedInferencePermission.Inference, existingGroup: enrollment.PayingGroup);
            var paidGroup = await policy.ResolveAsync(paying, enrollment.PayingGroup, false, ct).ConfigureAwait(false) ?? throw InvalidEnrollment();
            var spendEnrollment = new CommercialSpendEnrollment(policy, paidGroup, enrollment.BillingPeriod, enrollment.BindingKey, tariffs,
                enrollment.Budgets, config.CommercialProviders.Values, enrolledHttps: true, subscriptions: enrollment.Subscriptions);
            await using var spend = await CommercialSpendStore.OpenAsync(directory, enrollment.Domain, spendEnrollment, authority,
                authority.ProvisionSpend, ct).ConfigureAwait(false);
            var dispatch = new EnrolledDirectChat(spend, authority, routes, enrollment.PrivateEquivalences);
            await using var app = ServerApp.Build([], null, config, TimeProvider.System, ownedComposition: owned, directChat: dispatch,
                protectedListen: listen);
            var router = app.Services.GetRequiredService<RouterCore>();
            authority.OnChanged(current =>
            {
                router.CommercialAuthorityChanged();
                if (!current) app.Lifetime.StopApplication();
            });
            using var stopReceipts = CancellationTokenSource.CreateLinkedTokenSource(ct, app.Lifetime.ApplicationStopping);
            var receipts = Task.WhenAll(ReceiveReconciliationAsync(authority, router, stopReceipts.Token),
                ReceiveSubscriptionsAsync(authority, router, stopReceipts.Token));
            try
            {
                if (!authority.IsCurrent) throw InvalidEnrollment();
                await app.StartAsync(ct).ConfigureAwait(false);
                await app.WaitForShutdownAsync(ct).ConfigureAwait(false);
            }
            finally
            {
                authority.OnChanged(null);
                await stopReceipts.CancelAsync().ConfigureAwait(false);
                await receipts.ConfigureAwait(false);
            }
            return 0;
        }
        finally
        {
            try
            {
                if (policy is not null) await policy.DisposeAndWaitForWriterAsync().ConfigureAwait(false);
            }
            finally { await authority.CloseAsync().ConfigureAwait(false); }
        }
    }

    private static async Task ReceiveSubscriptionsAsync(CommercialAuthorityClient authority, RouterCore router, CancellationToken ct)
    {
        try
        {
            await foreach (var update in authority.ReadSubscriptionsAsync(ct).ConfigureAwait(false))
            {
                try { await router.ApplyCommercialSubscriptionAsync(update, ct).ConfigureAwait(false); }
                catch (Exception error) when (OwnedPrivatePolicy.IsRecoverableAuthorityFailure(error))
                {
                    // Keep the external ingress and the local fence until a confirmed disposition.
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
    }

    private static async Task ReceiveReconciliationAsync(CommercialAuthorityClient authority, RouterCore router, CancellationToken ct)
    {
        try
        {
            await foreach (var receipt in authority.ReadReconciliationAsync(ct).ConfigureAwait(false))
            {
                try { await router.ReconcileCommercialSpendAsync(receipt, ct).ConfigureAwait(false); }
                catch (Exception error) when (OwnedPrivatePolicy.IsRecoverableAuthorityFailure(error))
                {
                    // The writer gets no receipt acknowledgment. It can redeliver after
                    // recovery, and unknown rate ingress remains fenced meanwhile.
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
    }

    private static (CommercialServerEnrollment Enrollment, RouterConfig Config, string Manifest) Read(string directoryPath)
    {
        if (!OperationHeadLinux.Supported || !ExactPath(directoryPath)) throw InvalidEnrollment();
        using var directory = OperationHeadLinux.OpenDirectory(directoryPath);
        var entry = OperationHeadLinux.DirectoryEntry(directory, OperationHeadLinux.EffectiveUid(), runtime: false);
        using var descriptors = OperationHeadLinux.OpenDescriptors();
        var bytes = ReadFixed("commercial.json");
        var enrollment = JsonSerializer.Deserialize(bytes, CommercialServerJson.Default.CommercialServerEnrollment);
        if (enrollment is not { Version: 1, Domain: var domain, Authority: { } authority } || domain == Guid.Empty ||
            !ExactPath(authority.SocketPath) || !OperationHeadProtocol.IsCanonicalDigest(authority.LeafSha256) ||
            authority.TimeoutMs is < 500 or > 30_000 || !OwnedPrivatePolicy.IsIdentifier(enrollment.PayingOwner) ||
            !Guid.TryParseExact(enrollment.PayingGroup, "N", out var group) || group.ToString("N") != enrollment.PayingGroup ||
            enrollment.Private is not { Length: >= 1 and <= 32 } || enrollment.Routes is not { Length: >= 1 and <= 32 } ||
            enrollment.BindingKey.Length != 32 || enrollment.PrivateEquivalences.Count > 128 ||
            enrollment.PrivateEquivalences.Values.Any(static equivalent => !OwnedPrivatePolicy.IsIdentifier(equivalent)))
            throw InvalidEnrollment();
        var toml = ReadFixed("router.toml");
        if (Convert.ToHexString(SHA256.HashData(toml)) != enrollment.ConfigurationSha256) throw InvalidEnrollment();
        var config = RouterConfigLoader.Load(new UTF8Encoding(false, true).GetString(toml));
        if (!config.OwnedPrivatePolicy || config.Engines.Values.Any(static engine => engine.ApiKey is not null || engine.ApiKeyFile is not null))
            throw InvalidEnrollment();
        return (enrollment, config, Convert.ToHexString(SHA256.HashData(bytes)));

        byte[] ReadFixed(string name)
        {
            using var pinned = OperationHeadLinux.Pin(directory, name);
            var initial = OperationHeadLinux.CheckRegular(pinned, entry);
            using var data = OperationHeadLinux.ReopenRegular(descriptors, pinned, entry, initial);
            using var stream = new FileStream(data, FileAccess.Read);
            var file = new byte[FileLimit + 1];
            var count = stream.ReadAtLeast(file, file.Length, throwOnEndOfStream: false);
            using var current = OperationHeadLinux.Pin(directory, name);
            if (count is 0 or > FileLimit || OperationHeadLinux.CheckRegular(current, entry) != initial ||
                OperationHeadLinux.CheckRegular(data, entry) != initial) throw InvalidEnrollment();
            return file[..count];
        }
    }

    private static (EnrolledCommercialRoute[] Routes, CommercialTariff[] Tariffs) EnrollRoutes(
        CommercialServerEnrollment enrollment, IReadOnlyDictionary<string, DirectChatProvider> providers)
    {
        if (enrollment.Routes.Length != providers.Count) throw InvalidEnrollment();
        var routes = new Dictionary<string, EnrolledCommercialRoute>(StringComparer.Ordinal);
        var tariffs = new List<CommercialTariff>();
        foreach (var item in enrollment.Routes)
        {
            if (item is null || !providers.TryGetValue(item.Provider, out var provider) || provider.ChatUri.Scheme != Uri.UriSchemeHttps ||
                provider.ChatUri.AbsoluteUri != item.ChatUri || item.Addresses is not { Length: >= 1 and <= 16 } ||
                item.TrustAnchor is { Length: 0 or > 16 * 1024 }) throw InvalidEnrollment();
            var addresses = new HashSet<IPAddress>();
            foreach (var address in item.Addresses)
                if (!IPAddress.TryParse(address, out var parsed) || parsed.Equals(IPAddress.Any) || parsed.Equals(IPAddress.IPv6Any) ||
                    !addresses.Add(parsed)) throw InvalidEnrollment();
            using var root = item.TrustAnchor is { } certificate ? X509CertificateLoader.LoadCertificate(certificate) : null;
            if (!routes.TryAdd(item.Provider, new(provider, addresses.ToArray(), item.TrustAnchor))) throw InvalidEnrollment();
            tariffs.Add(new(provider, item.OutputCapField, item.MaxProjectedBytes, item.InputTokensPerByte, item.InputTemplateTokens,
                item.MaxOutputTokens, item.MaximumCacheMicroUsd, item.MaximumFeesMicroUsd));
        }
        return (routes.Values.ToArray(), tariffs.ToArray());
    }

    private static IPEndPoint ReadListen(string text)
    {
        if (!Uri.TryCreate(text, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttp || uri.UserInfo.Length != 0 ||
            uri.AbsolutePath != "/" || uri.Query.Length != 0 || uri.Fragment.Length != 0 || uri.Port == 0 ||
            !IPAddress.TryParse(uri.IdnHost.Trim('[', ']'), out var ip) || !IPAddress.IsLoopback(ip))
            throw InvalidEnrollment();
        return new(ip, uri.Port);
    }

    private static bool ExactPath(string value) => Path.IsPathFullyQualified(value) && !value.Contains('\0', StringComparison.Ordinal) &&
        Path.GetFullPath(value) == value;

    private static RouterConfigException InvalidEnrollment() => new("The protected commercial enrollment is invalid.");
}
