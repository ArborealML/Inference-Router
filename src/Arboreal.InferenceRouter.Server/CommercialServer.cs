using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Arboreal.InferenceRouter.Lifecycle;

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
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] SubscriptionPlan[]? Subscriptions = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] CommercialManagedIngress? Managed = null);

internal sealed record CommercialSensitivityGrant(Guid Id, string Owner, string? Group,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool HumanLowering = false,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? NewRootIntent = null)
{
    internal bool IsValid() => Id != Guid.Empty && OwnedPrivatePolicy.IsIdentifier(Owner) &&
        (NewRootIntent is null
            ? Guid.TryParseExact(Group, "N", out var parsed) && parsed.ToString("N") == Group
            : Group is null && HumanLowering && OwnedPrivatePolicy.IsIdentifier(NewRootIntent));

    internal bool Matches(OwnedPolicyGroup group) => Owner == group.Owner &&
        (Group is null ? NewRootIntent == group.RootIntent : Group == group.Group);
}

internal sealed record CommercialManagedIngress(ProtectedWriterIngress Ingress, string WriterLeafSha256, string RouterLeafSha256,
    CommercialSensitivityGrant[] SensitivityGrants)
{
    internal bool IsValid() => Ingress is { Recovery: not null, Managers.Length: > 0 } ingress && ingress.IsValid() &&
        OperationHeadProtocol.IsCanonicalDigest(WriterLeafSha256) && OperationHeadProtocol.IsCanonicalDigest(RouterLeafSha256) &&
        WriterLeafSha256 != RouterLeafSha256 && WriterLeafSha256 != Ingress.ForwarderLeafSha256 && RouterLeafSha256 != Ingress.ForwarderLeafSha256 &&
        SensitivityGrants is { Length: > 0 and <= 32 } && SensitivityGrants.All(grant => grant is not null && grant.IsValid()) &&
        SensitivityGrants.Select(grant => grant.Id).Distinct().Count() == SensitivityGrants.Length &&
        SensitivityGrants.Where(grant => grant.HumanLowering).GroupBy(grant => (grant.Owner, grant.Group, grant.NewRootIntent))
            .All(group => group.Count() == 1);

    internal CommercialManagedWriterOpen OpenFor(ProtectedWriterRecovery recovery) => new(Ingress.WriterFence.Identity,
        recovery.Epoch, recovery.IngressIdentity, RouterLeafSha256, [.. Ingress.Managers.Select(manager => manager.Authority)]);
}

[JsonSourceGenerationOptions(UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow, AllowDuplicateProperties = false,
    RespectNullableAnnotations = true, RespectRequiredConstructorParameters = true)]
[JsonSerializable(typeof(CommercialServerEnrollment))]
internal sealed partial class CommercialServerJson : JsonSerializerContext;

internal static class CommercialServer
{
    private const OwnedInferencePermission Permissions = OwnedInferencePermission.Inference | OwnedInferencePermission.Read |
        OwnedInferencePermission.Cancel | OwnedInferencePermission.ControlThread | OwnedInferencePermission.EscalateSensitivity |
        OwnedInferencePermission.CommercialInference | OwnedInferencePermission.CommercialOverflow | OwnedInferencePermission.CreateRoot;

    [System.Diagnostics.CodeAnalysis.SuppressMessage("Microsoft.Reliability", "CA2000:Dispose objects before losing scope",
        Justification = "The process owns the combined authority session and closes it in finally after both stores retire.")]
    [System.Diagnostics.CodeAnalysis.SuppressMessage("IDisposableAnalyzers.Correctness", "IDISP001:Dispose created",
        Justification = "Finally calls DisposeAndWaitForWriterAsync on the owned policy store before closing the authority session.")]
    internal static async Task<int> RunAsync(string directory, CancellationToken ct)
    {
        var (enrollment, config, manifest, writerIdentity, routerIdentity) = Read(directory);
        using var ownIdentity = writerIdentity;
        using var managerIdentity = routerIdentity;
        using var reservation = enrollment.Managed is { } managed ? HostReservation.OpenEnrolled(managed.Ingress.WriterFence) : null;
        var listen = enrollment.Managed is null ? ReadListen(config.Listen) : null;
        var enabled = config.CommercialProviders.Where(static entry => entry.Value.Enabled).ToDictionary(StringComparer.Ordinal);
        var (routes, tariffs) = EnrollRoutes(enrollment, enabled);
        var destinations = enrollment.Private.Select(static item => new PrivateDestinationEnrollment(item.Engine,
            new Uri(item.Endpoint, UriKind.Absolute), item.ModelsPath, item.ServingProbePath, item.Capabilities)).ToArray();
        var tuning = enrollment.Managed?.Ingress.Tuning;
        var verifier = new ProtectedCallerVerifier(enrollment.Callers, tuning is null ? Permissions : Permissions | OwnedInferencePermission.Tune);
        if (tuning is not null && !tuning.MatchesCallers(verifier.Scopes)) throw InvalidEnrollment();
        var subscriptionAccounts = (enrollment.Subscriptions ?? []).Select(row => row?.Account ?? throw InvalidEnrollment())
            .ToHashSet(StringComparer.Ordinal);
        var managedWriter = enrollment.Managed?.Ingress.Recovery is { } recovery ? enrollment.Managed.OpenFor(recovery) : null;
        var authority = await CommercialAuthorityClient.OpenAsync(enrollment.Authority, enrollment.Domain, manifest, enabled, subscriptionAccounts, ct, managedWriter)
            .ConfigureAwait(false);
        OwnedPolicyStore? policy = null;
        try
        {
            policy = await OwnedPolicyStore.OpenWithGroupAuthorityAsync(Path.Combine(directory, "policy"), authority, authority,
                cancellationToken: ct).ConfigureAwait(false);
            policy.BindWriterFence(() => authority.IsCurrent, authority.TryConsumeWriter);
            var owned = new OwnedPrivateServerComposition(policy, destinations, verifier.VerifyAsync);
            if (enrollment.Managed?.SensitivityGrants is { } sensitivityGrants && sensitivityGrants.Any(grant => grant.HumanLowering))
                owned.SubmitLoweringIntent = async (group, operation, revision, isNew, token) =>
                    await SubmitLoweringIntentAsync(authority, policy, sensitivityGrants, group, operation, revision, isNew, token)
                        .ConfigureAwait(false);
            if (enrollment.Managed is null) owned.Policy.ValidateTopology(config, unqualifiedComposition: false);
            foreach (var caller in verifier.Scopes)
            {
                if (!owned.Policy.ValidRestrictions(caller) ||
                    caller.Permits(OwnedInferencePermission.CommercialInference) &&
                    (caller.Owner != enrollment.PayingOwner || caller.ExistingGroup != enrollment.PayingGroup ||
                     !(caller.Permits(OwnedInferencePermission.Inference) || caller.Permits(OwnedInferencePermission.Read))) ||
                    caller.NewRootIntent is null &&
                    (await policy.ResolveAsync(caller, caller.ExistingGroup, false, ct).ConfigureAwait(false) is not { } group ||
                     !owned.Policy.ValidRestrictions(group))) throw InvalidEnrollment();
            }
            var paying = new VerifiedInferenceScope(enrollment.PayingOwner, OwnedInferencePermission.Inference, existingGroup: enrollment.PayingGroup);
            var paidGroup = await policy.ResolveAsync(paying, enrollment.PayingGroup, false, ct).ConfigureAwait(false) ?? throw InvalidEnrollment();
            var spendEnrollment = new CommercialSpendEnrollment(policy, paidGroup, enrollment.BillingPeriod, enrollment.BindingKey, tariffs,
                enrollment.Budgets, config.CommercialProviders.Values, enrolledHttps: true, subscriptions: enrollment.Subscriptions);
            await using var spend = await CommercialSpendStore.OpenAsync(directory, enrollment.Domain, spendEnrollment, authority,
                authority.ProvisionSpend, ct).ConfigureAwait(false);
            var dispatch = new EnrolledDirectChat(spend, authority, routes, enrollment.PrivateEquivalences);
            if (enrollment.Managed is { } combined && combined.Ingress.Recovery is { } next && ownIdentity is not null && managerIdentity is not null)
            {
                foreach (var grant in combined.SensitivityGrants)
                {
                    if (grant.NewRootIntent is { } rootIntent)
                    {
                        if (!verifier.Scopes.Any(scope => scope.Owner == grant.Owner && scope.NewRootIntent == rootIntent &&
                                scope.Permits(OwnedInferencePermission.CreateRoot | OwnedInferencePermission.EscalateSensitivity)))
                            throw InvalidEnrollment();
                        continue;
                    }
                    var scope = new VerifiedInferenceScope(grant.Owner, OwnedInferencePermission.EscalateSensitivity, existingGroup: grant.Group);
                    if (await policy.ResolveAsync(scope, grant.Group, false, ct).ConfigureAwait(false) is not { } group ||
                        !owned.Policy.ValidRestrictions(group)) throw InvalidEnrollment();
                }
                var ingress = new ProtectedIngressWriter(combined.Ingress, ownIdentity, config.MaxRequestBodyBytes,
                    () => combined.Ingress.OpenJournal(next, config, spend), combinedCommercial: true);
                return await RemoteRouterProgram.ServeAsync([], config, combined.Ingress.Managers, managerIdentity, ct, owned, ingress,
                    dispatch, (app, router, shutdown) => RunApplicationAsync(app, router, authority, policy, combined.SensitivityGrants, shutdown),
                    authority, tuning: combined.Ingress.Tuning).ConfigureAwait(false);
            }
            await using var app = ServerApp.Build([], null, config, TimeProvider.System, ownedComposition: owned, directChat: dispatch,
                protectedListen: listen);
            var router = app.Services.GetRequiredService<RouterCore>();
            return await RunApplicationAsync(app, router, authority, policy, [], ct).ConfigureAwait(false);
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

    private static async Task<int> RunApplicationAsync(WebApplication app, RouterCore router, CommercialAuthorityClient authority,
        OwnedPolicyStore policy, CommercialSensitivityGrant[] grants, CancellationToken ct)
    {
        authority.OnChanged(current =>
        {
            router.CommercialAuthorityChanged();
            if (!current) app.Lifetime.StopApplication();
        });
        using var stopWorkers = CancellationTokenSource.CreateLinkedTokenSource(ct, app.Lifetime.ApplicationStopping);
        var receipts = ReceiveReconciliationAsync(authority, router, stopWorkers.Token);
        var subscriptions = ReceiveSubscriptionsAsync(authority, router, stopWorkers.Token);
        var sensitivity = grants.Length == 0 ? Task.CompletedTask : ApplySensitivityAsync(authority, policy, router, grants, stopWorkers.Token);
        try
        {
            if (!authority.IsCurrent) throw InvalidEnrollment();
            await app.StartAsync(ct).ConfigureAwait(false);
            await app.WaitForShutdownAsync(ct).ConfigureAwait(false);
            return 0;
        }
        finally
        {
            authority.OnChanged(null);
            await stopWorkers.CancelAsync().ConfigureAwait(false);
            await Task.WhenAll(receipts, subscriptions, sensitivity).ConfigureAwait(false);
        }
    }

    private static async Task ApplySensitivityAsync(CommercialAuthorityClient authority, OwnedPolicyStore policy, RouterCore router,
        CommercialSensitivityGrant[] grants, CancellationToken ct)
    {
        try
        {
            await foreach (var command in authority.ReadSensitivityAsync(ct).ConfigureAwait(false))
            {
                if (command.PolicyStore != policy.Identity ||
                    Array.Find(grants, candidate => candidate.Id == command.Grant && candidate.Owner == command.Owner &&
                        candidate.HumanLowering != command.Sensitive) is not { } grant) continue;
                try
                {
                    var scope = new VerifiedInferenceScope(command.Owner, OwnedInferencePermission.EscalateSensitivity, existingGroup: command.Group);
                    if (await policy.ResolveAsync(scope, command.Group, false, ct).ConfigureAwait(false) is not { } group ||
                        !grant.Matches(group)) continue;
                    var applied = command.Sensitive
                        ? await router.EscalateOwnedSensitivityAsync(group, command.Operation, command.ExpectedRevision, ct).ConfigureAwait(false)
                        : await router.LowerOwnedSensitivityAsync(group, new(command.PolicyStore, command.Owner, command.Group,
                            command.Operation, command.ExpectedRevision, command.Sensitive), ct).ConfigureAwait(false);
                    _ = await authority.AcknowledgeSensitivityAsync(new(command, applied.Revision, applied.PossibleExposures), ct).ConfigureAwait(false);
                }
                catch (Exception error) when (OwnedPrivatePolicy.IsRecoverableAuthorityFailure(error))
                {
                    // The authority retains and can repeat the exact unapplied command or lost acknowledgment.
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
    }

    private static async ValueTask<bool> SubmitLoweringIntentAsync(CommercialAuthorityClient authority, OwnedPolicyStore policy,
        CommercialSensitivityGrant[] grants, OwnedPolicyGroup group, string operation, long revision, bool isNew, CancellationToken ct)
    {
        var grant = Array.Find(grants, item => item.HumanLowering && item.Matches(group));
        return grant is not null && (!isNew || await authority.RequestSensitivityLoweringAsync(new(policy.Identity, grant.Id, group.Owner,
            group.Group, operation, revision, Sensitive: false), ct).ConfigureAwait(false));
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

    private static (CommercialServerEnrollment Enrollment, RouterConfig Config, string Manifest, X509Certificate2? Writer,
        X509Certificate2? Router) Read(string directoryPath) => ProtectedServingFiles.Read(directoryPath, read =>
    {
        var bytes = read("commercial.json");
        var enrollment = JsonSerializer.Deserialize(bytes, CommercialServerJson.Default.CommercialServerEnrollment);
        if (enrollment is not { Version: 1, Domain: var domain, Authority: { } authority } || domain == Guid.Empty ||
            !ExactPath(authority.SocketPath) || !OperationHeadProtocol.IsCanonicalDigest(authority.LeafSha256) ||
            authority.TimeoutMs is < 500 or > 30_000 || !OwnedPrivatePolicy.IsIdentifier(enrollment.PayingOwner) ||
            !Guid.TryParseExact(enrollment.PayingGroup, "N", out var group) || group.ToString("N") != enrollment.PayingGroup ||
            enrollment.Private is not { Length: >= 1 and <= 32 } || enrollment.Routes is not { Length: >= 1 and <= 32 } ||
            enrollment.BindingKey.Length != 32 || enrollment.PrivateEquivalences.Count > 128 ||
            enrollment.PrivateEquivalences.Values.Any(static equivalent => !OwnedPrivatePolicy.IsIdentifier(equivalent)) ||
            enrollment.Managed is { } managed && !managed.IsValid())
            throw InvalidEnrollment();
        var toml = read("router.toml");
        if (Convert.ToHexString(SHA256.HashData(toml)) != enrollment.ConfigurationSha256) throw InvalidEnrollment();
        var config = RouterConfigLoader.Load(new UTF8Encoding(false, true).GetString(toml));
        if (!config.OwnedPrivatePolicy || config.Engines.Values.Any(static engine => engine.ApiKey is not null || engine.ApiKeyFile is not null))
            throw InvalidEnrollment();
        var manifest = Convert.ToHexString(SHA256.HashData(bytes));
        if (enrollment.Managed is not { } combined) return (enrollment, config, manifest, null, null);
        X509Certificate2? writer = null;
        X509Certificate2? router = null;
        try
        {
            writer = ProtectedIngressStartup.ReadCertificate(read, "writer");
            router = ProtectedIngressStartup.ReadCertificate(read, "router");
            if (writer.GetCertHashString(HashAlgorithmName.SHA256) != combined.WriterLeafSha256 ||
                router.GetCertHashString(HashAlgorithmName.SHA256) != combined.RouterLeafSha256) throw InvalidEnrollment();
            return (enrollment, config, manifest, (X509Certificate2?)writer, (X509Certificate2?)router);
        }
        catch
        {
            writer?.Dispose();
            router?.Dispose();
            throw;
        }
    });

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
