using System.Collections.Immutable;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Arboreal.InferenceRouter.Lifecycle;

namespace Arboreal.InferenceRouter.Server;

internal sealed record RemoteRouterBootstrap(int Version, HostReservationScope WriterFence, ImmutableArray<RemoteManagerEndpoint> Managers)
{
    internal bool IsValid() => Version == 1 && WriterFence is { } fence && OperationHeadProtocol.IsScopeValid(fence) &&
        Managers is { IsDefault: false, Length: > 0 and <= 16 } &&
        Managers.All(manager => manager is not null && manager.IsValid()) &&
        Managers.All(manager => manager.Authority.Writer == fence.Identity) &&
        Managers.Select(manager => manager.Authority.Domain).Distinct(StringComparer.OrdinalIgnoreCase).Count() == Managers.Length &&
        Managers.Select(manager => manager.Authority.Manager).Distinct().Count() == Managers.Length &&
        Managers.Select(manager => manager.ManagerLeafSha256).Distinct(StringComparer.Ordinal).Count() == Managers.Length &&
        Managers.Select(manager => manager.Endpoint).Distinct().Count() == Managers.Length;
}

internal sealed record RemoteManagerEndpoint(ManagerAuthorityBinding Authority, Uri Endpoint, string ManagerLeafSha256,
    ImmutableArray<VerifiedDispatchTarget> Recipes,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? AdoptionSignerSha256 = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] ImmutableDictionary<string, ExecutionHostEnrollment>? ExecutionHosts = null)
{
    internal bool IsValid() => Authority is { } authority && authority.IsValid() &&
        Endpoint is { Scheme: "https", AbsolutePath: "/", Query.Length: 0 } && VerifiedDispatchEnvelope.IsHttpEndpoint(Endpoint) &&
        OperationHeadProtocol.IsCanonicalDigest(ManagerLeafSha256) &&
        (AdoptionSignerSha256 is null || OperationHeadProtocol.IsCanonicalDigest(AdoptionSignerSha256)) &&
        Recipes is { IsDefault: false, Length: > 0 and <= 128 } &&
        Recipes.All(recipe => recipe is not null && HeadReadScope.IsName(recipe.Engine) && HeadReadScope.IsName(recipe.Model) &&
            HeadReadScope.IsName(recipe.Tier) && OperationHeadProtocol.IsCanonicalDigest(recipe.PlanDigest) &&
            VerifiedDispatchEnvelope.IsHttpEndpoint(recipe.Endpoint)) &&
        (ExecutionHosts is null || ExecutionHosts.Count <= Recipes.Length && ExecutionHosts.All(entry =>
            entry.Value is not null && entry.Value.IsValid() && Recipes.Any(recipe => recipe.Engine == entry.Key)));
}

[JsonSourceGenerationOptions(UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
    AllowDuplicateProperties = false, RespectNullableAnnotations = true, RespectRequiredConstructorParameters = true)]
[JsonSerializable(typeof(RemoteRouterBootstrap))]
internal sealed partial class RemoteRouterBootstrapJson : JsonSerializerContext;

internal static class RemoteRouterProgram
{
    internal static async Task<int> RunAsync(string[] args, string directory, CancellationToken ct)
    {
        var (bootstrap, config, routerCertificate) = ProtectedServingFiles.Read(directory, read =>
        {
            var bootstrap = JsonSerializer.Deserialize(read("bootstrap.json"), RemoteRouterBootstrapJson.Default.RemoteRouterBootstrap);
            if (bootstrap is null || !bootstrap.IsValid()) throw Unavailable();
            var text = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true).GetString(read("router.toml"));
            var router = RouterConfigLoader.Load(text);
            if (router.OwnedPrivatePolicy || router.Engines.Values.Any(engine => engine.ResolveLifecycleOwner() != EngineLifecycleOwner.External))
                throw Unavailable();
            var identity = X509Certificate2.CreateFromPem(Encoding.UTF8.GetString(read("router-certificate.pem")),
                Encoding.UTF8.GetString(read("router-key.pem")));
            return (bootstrap, router, identity);
        });
        using var certificate = routerCertificate;
        // Every copy of this router configuration uses the same independently supplied
        // reservation. The configuration directory itself is outside the writer fence.
        using var activeWriter = HostReservation.OpenEnrolled(bootstrap.WriterFence);
        return await ServeAsync(args, config, bootstrap.Managers, certificate, ct).ConfigureAwait(false);
    }

    internal static async Task<int> ServeAsync(string[] args, RouterConfig config, ImmutableArray<RemoteManagerEndpoint> managers,
        X509Certificate2 certificate, CancellationToken ct, OwnedPrivateServerComposition? owned = null,
        ProtectedIngressWriter? ingress = null, EnrolledDirectChat? commercial = null,
        Func<WebApplication, RouterCore, CancellationToken, Task<int>>? run = null, CommercialAuthorityClient? authority = null,
        ProtectedWriterTuningGrant? tuning = null)
    {
        var clients = new List<AuthenticatedRemoteHostClient>(managers.Length);
        try
        {
            var enrollments = new List<RemoteHostEnrollment>(managers.Length);
            (RemoteManagerEndpoint Manager, VerifiedDispatchTarget Target, AuthenticatedRemoteHostClient Client)? tuneBinding = null;
            foreach (var manager in managers)
            {
                var client = new AuthenticatedRemoteHostClient(manager.Endpoint, manager.ManagerLeafSha256, manager.Authority,
                    certificate, manager.AdoptionSignerSha256, authority, authority is null ? null : owned?.Policy);
                clients.Add(client);
                enrollments.Add(new(manager.Authority, manager.Recipes, client, manager.ExecutionHosts));
                if (tuning is not null && manager.Recipes.FirstOrDefault(tuning.Target.Matches) is { } target)
                    tuneBinding = (manager, target, client);
            }
            using var tuner = tuning is not null && tuneBinding is { } enrolled
                ? new ProtectedWriterTuning(tuning, enrolled.Manager.Authority, enrolled.Target, enrolled.Client) : null;
            var host = new InProcessHostManager([], remotes: enrollments);
            var app = ServerApp.Build(args, configPath: null, config, TimeProvider.System, ownedComposition: owned,
                hostManager: host, protectedIngress: ingress, directChat: commercial, startDispatcher: false, tuning: tuner);
            Task[] reconciliation = [];
            using var tuneLifetime = CancellationTokenSource.CreateLinkedTokenSource(ct);
            Task tuneRecovery = Task.CompletedTask;
            try
            {
                var router = app.Services.GetRequiredService<RouterCore>();
                if (ingress?.Journal is { } journal)
                {
                    foreach (var client in clients) client.AttachWriterJournal(journal);
                    if (tuner is not null) ProtectedWriterTuning.Restore(router, journal);
#pragma warning disable IDISP013 // Finally stops both loops and joins them before disposing either owner.
                    reconciliation = clients.Select(client => client.ReconcileWriterAsync(router.WakeWriterDispatch)).ToArray();
                    if (tuner is not null) tuneRecovery = tuner.ReconcileAsync(router, journal, tuneLifetime.Token);
#pragma warning restore IDISP013
                }
                router.Start();
                if (run is not null) return await run(app, router, ct).ConfigureAwait(false);
                await app.StartAsync(ct).ConfigureAwait(false);
                await app.WaitForShutdownAsync(ct).ConfigureAwait(false);
                return 0;
            }
            finally
            {
                await tuneLifetime.CancelAsync().ConfigureAwait(false);
                await tuneRecovery.ConfigureAwait(false);
                foreach (var client in clients) client.Stop();
                await Task.WhenAll(reconciliation).ConfigureAwait(false);
                await app.DisposeAsync().ConfigureAwait(false);
            }
        }
        finally
        {
            foreach (var client in clients) client.Dispose();
        }
    }

    private static InvalidOperationException Unavailable() => new("The standalone router could not bind its approved remote managers.");
}
