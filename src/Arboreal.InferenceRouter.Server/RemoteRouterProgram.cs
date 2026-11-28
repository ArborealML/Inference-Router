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
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? AdoptionSignerSha256 = null)
{
    internal bool IsValid() => Authority is { } authority && authority.IsValid() &&
        Endpoint is { Scheme: "https", AbsolutePath: "/", Query.Length: 0 } && VerifiedDispatchEnvelope.IsHttpEndpoint(Endpoint) &&
        OperationHeadProtocol.IsCanonicalDigest(ManagerLeafSha256) &&
        (AdoptionSignerSha256 is null || OperationHeadProtocol.IsCanonicalDigest(AdoptionSignerSha256)) &&
        Recipes is { IsDefault: false, Length: > 0 and <= 128 } &&
        Recipes.All(recipe => recipe is not null && HeadReadScope.IsName(recipe.Engine) && HeadReadScope.IsName(recipe.Model) &&
            HeadReadScope.IsName(recipe.Tier) && OperationHeadProtocol.IsCanonicalDigest(recipe.PlanDigest) &&
            VerifiedDispatchEnvelope.IsHttpEndpoint(recipe.Endpoint));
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
        Func<WebApplication, RouterCore, CancellationToken, Task<int>>? run = null, CommercialAuthorityClient? authority = null)
    {
        var clients = new List<AuthenticatedRemoteHostClient>(managers.Length);
        try
        {
            var enrollments = new List<RemoteHostEnrollment>(managers.Length);
            foreach (var manager in managers)
            {
                var client = new AuthenticatedRemoteHostClient(manager.Endpoint, manager.ManagerLeafSha256, manager.Authority,
                    certificate, manager.AdoptionSignerSha256, authority, authority is null ? null : owned?.Policy);
                clients.Add(client);
                enrollments.Add(new(manager.Authority, manager.Recipes, client));
            }
            var host = new InProcessHostManager([], remotes: enrollments);
            var app = ServerApp.Build(args, configPath: null, config, TimeProvider.System, ownedComposition: owned,
                hostManager: host, protectedIngress: ingress, directChat: commercial, startDispatcher: false);
            Task[] reconciliation = [];
            try
            {
                var router = app.Services.GetRequiredService<RouterCore>();
                if (ingress?.Journal is { } journal)
                {
                    foreach (var client in clients) client.AttachWriterJournal(journal);
                    reconciliation = clients.Select(client => client.ReconcileWriterAsync(router.WakeWriterDispatch)).ToArray();
                }
                router.Start();
                if (run is not null) return await run(app, router, ct).ConfigureAwait(false);
                await app.StartAsync(ct).ConfigureAwait(false);
                await app.WaitForShutdownAsync(ct).ConfigureAwait(false);
                return 0;
            }
            finally
            {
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
