using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Arboreal.InferenceRouter.Lifecycle;

namespace Arboreal.InferenceRouter.Server;

internal sealed record WorkstationWriterEnrollment(int Version, Guid Domain, string Owner, string OrdinaryConfig,
    string ApprovedConfigurationSha256, CommercialAuthorityPeer Authority, Guid HumanLoweringGrant,
    ProtectedIngressListener Protected, PrivateDestinationEnrollment Destination, string Model)
{
    internal bool IsValid() => Version == 1 && Domain != Guid.Empty && HumanLoweringGrant != Guid.Empty &&
        OwnedPrivatePolicy.IsIdentifier(Owner) && OwnedPrivatePolicy.IsIdentifier(Model) &&
        ProtectedIngressStartup.IsCanonicalPath(OrdinaryConfig) &&
        string.Equals(Path.GetExtension(OrdinaryConfig), ".toml", StringComparison.OrdinalIgnoreCase) &&
        OperationHeadProtocol.IsCanonicalDigest(ApprovedConfigurationSha256) &&
        Authority is { TimeoutMs: >= 500 and <= 10_000 } && ProtectedIngressStartup.IsCanonicalPath(Authority.SocketPath) &&
        OperationHeadProtocol.IsCanonicalDigest(Authority.LeafSha256) &&
        Protected is not null && Protected.IsValid() && IPAddress.IsLoopback(IPAddress.Parse(Protected.Address)) &&
        Destination is not null;
}

internal sealed record WorkstationPolicyServing(IPEndPoint Ordinary, ProtectedIngressListener Protected,
    X509Certificate2 Identity, WorkstationLocalRoute Route, ReloadConfiguration Configuration, int DeadlineMs);

[JsonSourceGenerationOptions(UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow, AllowDuplicateProperties = false,
    RespectNullableAnnotations = true, RespectRequiredConstructorParameters = true)]
[JsonSerializable(typeof(WorkstationWriterEnrollment))]
internal sealed partial class WorkstationWriterJson : JsonSerializerContext;

internal static class WorkstationPolicyWriter
{
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Microsoft.Reliability", "CA2000:Dispose objects before losing scope",
        Justification = "The policy store holds a writer lease until the mixed application and detached retirements have stopped.")]
    [System.Diagnostics.CodeAnalysis.SuppressMessage("IDisposableAnalyzers.Correctness", "IDISP001:Dispose created",
        Justification = "The mixed writer deterministically drains and disposes the store before it closes the external lease.")]
    internal static async Task<int> RunAsync(string directory, bool initialize, CancellationToken ct)
    {
        var (enrollment, manifest, configuration, ordinary, writerIdentity, ingressIdentity) = Read(directory);
        using var writer = writerIdentity;
        using var ingress = ingressIdentity;
        var authority = await CommercialAuthorityClient.OpenAsync(enrollment.Authority, enrollment.Domain, manifest,
            new Dictionary<string, DirectChatProvider>(StringComparer.Ordinal), new HashSet<string>(StringComparer.Ordinal),
            ct, workstationIdentity: writer).ConfigureAwait(false);
        OwnedPolicyStore? store = null;
        try
        {
            store = await OwnedPolicyStore.OpenWithGroupAuthorityAsync(Path.Combine(directory, "policy"), authority, authority,
                initialize, ct).ConfigureAwait(false);
            store.BindWriterFence(() => authority.IsCurrent, authority.TryConsumeWriter);
            if (initialize) return 0;
            var shared = new WorkstationPolicyServing(ordinary, enrollment.Protected, ingress, new(enrollment.Destination.Engine, enrollment.Model),
                configuration, DeadlineMs: 300_000);
            var composition = BuildComposition(enrollment, store, authority);
            await using var app = ServerApp.Build([], enrollment.OrdinaryConfig, null, TimeProvider.System,
                ownedComposition: composition, workstation: shared);
            var router = app.Services.GetRequiredService<RouterCore>();
            authority.OnChanged(_ => router.CommercialAuthorityChanged());
            using var controls = CancellationTokenSource.CreateLinkedTokenSource(ct, app.Lifetime.ApplicationStopping);
            var control = ApplyLoweringAsync(enrollment, store, router, authority, controls.Token);
            try
            {
                await app.StartAsync(ct).ConfigureAwait(false);
                await app.WaitForShutdownAsync(ct).ConfigureAwait(false);
                return 0;
            }
            finally
            {
                authority.OnChanged(null);
                await controls.CancelAsync().ConfigureAwait(false);
                await control.ConfigureAwait(false);
            }
        }
        finally
        {
            try
            {
                if (store is not null) await store.DisposeAndWaitForWriterAsync().ConfigureAwait(false);
            }
            finally { await authority.CloseAsync().ConfigureAwait(false); }
        }
    }

    internal static OwnedPrivateServerComposition BuildComposition(WorkstationWriterEnrollment enrollment, OwnedPolicyStore store,
        CommercialAuthorityClient authority) => new(store, [enrollment.Destination], Verifier(enrollment, authority))
    {
        ConfirmRoot = async (scope, group, ct) =>
        {
            if (!Guid.TryParseExact(scope.NewRootIntent, "N", out var session)) return false;
            await store.InitializeConfirmedGroupAsync(group, ct).ConfigureAwait(false);
            var evidence = await store.ReadConfirmedRootEvidenceAsync(ct).ConfigureAwait(false);
            return await authority.ConfirmWorkstationCallerAsync(session, store.Identity, group.Owner, group.Group, evidence, ct)
                .ConfigureAwait(false);
        },
        SubmitUserLowering = async (group, operation, revision, proof, ct) => group.Owner == enrollment.Owner &&
            authority.IsCurrent && await authority.RequestSensitivityLoweringAsync(
                new(store.Identity, enrollment.HumanLoweringGrant, group.Owner, group.Group, operation, revision, Sensitive: false), ct, proof)
                .ConfigureAwait(false),
        SubmitLoweringIntent = async (group, operation, revision, isNew, ct) => group.Owner == enrollment.Owner &&
            authority.IsCurrent && (!isNew || await authority.RequestSensitivityLoweringAsync(
                new(store.Identity, enrollment.HumanLoweringGrant, group.Owner, group.Group, operation, revision, Sensitive: false), ct)
                .ConfigureAwait(false)),
    };

    private static Func<HttpContext, CancellationToken, ValueTask<VerifiedInferenceScope?>> Verifier(WorkstationWriterEnrollment enrollment,
        CommercialAuthorityClient authority) => async (context, ct) =>
    {
        if (ProtectedCallerVerifier.ReadProof(context.Request) is not { } proof) return null;
        var digest = ProtectedCallerVerifier.ProofDigest(proof);
        var scope = await authority.VerifyWorkstationCallerAsync(digest, ct).ConfigureAwait(false);
        return scope is not null && scope.Owner == enrollment.Owner && scope.Allow is [var engine] &&
            engine == enrollment.Destination.Engine ? scope : null;
    };

    internal static async Task ApplyLoweringAsync(WorkstationWriterEnrollment enrollment, OwnedPolicyStore store, RouterCore router,
        CommercialAuthorityClient authority, CancellationToken ct, Action<CommercialSensitivityCommand>? beforeApplyForTests = null)
    {
        try
        {
            await foreach (var command in authority.ReadWorkstationSensitivityAsync(store.Identity, enrollment.Owner,
                enrollment.HumanLoweringGrant, ct).ConfigureAwait(false))
            {
                ct.ThrowIfCancellationRequested();
                if (!authority.IsCurrent) continue;
                using var attempt = CancellationTokenSource.CreateLinkedTokenSource(ct);
                attempt.CancelAfter(TimeSpan.FromMilliseconds(4 * enrollment.Authority.TimeoutMs));
                try
                {
                    var scope = new VerifiedInferenceScope(command.Owner, OwnedInferencePermission.EscalateSensitivity,
                        existingGroup: command.Group, allow: [enrollment.Destination.Engine]);
                    var group = await router.ResolveOwnedPolicyAsync(scope, command.Group, OwnedInferencePermission.EscalateSensitivity,
                        false, attempt.Token).ConfigureAwait(false);
                    beforeApplyForTests?.Invoke(command);
                    var result = await router.LowerOwnedSensitivityAsync(group, new(command.PolicyStore, command.Owner, command.Group,
                        command.Operation, command.ExpectedRevision, command.Sensitive, command.Grant), attempt.Token).ConfigureAwait(false);
                    _ = await authority.AcknowledgeSensitivityAsync(new(command, result.Revision, result.PossibleExposures), attempt.Token)
                        .ConfigureAwait(false);
                }
                catch (Exception error) when (OwnedPrivatePolicy.IsRecoverableAuthorityFailure(error))
                {
                    // The independently protected authority retains the exact approval for replay.
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        finally
        {
            if (!ct.IsCancellationRequested) authority.FenceWorkstationPolicy();
        }
    }

    private static (WorkstationWriterEnrollment Enrollment, string Manifest, ReloadConfiguration Configuration,
        IPEndPoint Ordinary, X509Certificate2 Writer, X509Certificate2 Ingress) Read(string directory) =>
        ProtectedServingFiles.Read(directory, read =>
        {
            var manifest = read("workstation-writer.json");
            var enrollment = JsonSerializer.Deserialize(manifest, WorkstationWriterJson.Default.WorkstationWriterEnrollment);
            if (enrollment is null || !enrollment.IsValid()) throw Invalid();
            var approved = read("router.toml");
            if (Convert.ToHexString(SHA256.HashData(approved)) != enrollment.ApprovedConfigurationSha256) throw Invalid();
            var approvedConfig = RouterConfigLoader.LoadForReload(new UTF8Encoding(false, true).GetString(approved), enrollment.OrdinaryConfig);
            var ordinaryConfig = RouterConfigLoader.LoadForReload(File.ReadAllText(enrollment.OrdinaryConfig), enrollment.OrdinaryConfig);
            if (!approvedConfig.RetainsEngine(ordinaryConfig, enrollment.Destination.Engine)) throw Invalid();
            OwnedPrivatePolicy.ValidateWorkstationRoute(ordinaryConfig.Config,
                new(enrollment.Destination.Engine, enrollment.Model), enrollment.Destination);
            if (!Uri.TryCreate(ordinaryConfig.Config.Listen, UriKind.Absolute, out var listen) || listen.Scheme != Uri.UriSchemeHttp ||
                listen.AbsolutePath != "/" || listen.UserInfo.Length != 0 || listen.Query.Length != 0 || listen.Fragment.Length != 0 ||
                listen.Port <= 0 || listen.Port == enrollment.Protected.Port ||
                !IPAddress.TryParse(listen.IdnHost.Trim('[', ']'), out var address) || !IPAddress.IsLoopback(address)) throw Invalid();
            var writer = ProtectedIngressStartup.ReadCertificate(read, "writer");
            X509Certificate2? ingress = null;
            try
            {
                ingress = ProtectedIngressStartup.ReadCertificate(read, "ingress");
                var writerPin = writer.GetCertHashString(HashAlgorithmName.SHA256);
                var ingressPin = ingress.GetCertHashString(HashAlgorithmName.SHA256);
                if (writerPin == ingressPin || writerPin == enrollment.Authority.LeafSha256 || ingressPin == enrollment.Authority.LeafSha256)
                    throw Invalid();
                return (enrollment, Convert.ToHexString(SHA256.HashData(manifest)), ordinaryConfig, new IPEndPoint(address, listen.Port),
                    writer, ingress);
            }
            catch
            {
                writer.Dispose();
                ingress?.Dispose();
                throw;
            }
        });

    private static RouterConfigException Invalid() => new("The shared workstation policy writer enrollment is invalid.");
}
