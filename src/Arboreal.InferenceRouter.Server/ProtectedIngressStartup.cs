using System.Collections.Immutable;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Arboreal.InferenceRouter.Lifecycle;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.AspNetCore.Server.Kestrel.Https;

namespace Arboreal.InferenceRouter.Server;

internal sealed record ProtectedIngressWriterBootstrap(int Version, HostReservationScope WriterFence,
    ProtectedIngressListener Direct, ProtectedIngressListener Forwarded, Guid ForwarderIdentity, string ForwarderLeafSha256,
    int DeadlineMs, int ClockSkewMs, string PolicySnapshot, string PolicyHeadDirectory, ProtectedCallerEnrollment[] Callers,
    PrivateDestinationEnrollment[] Destinations, ImmutableArray<RemoteManagerEndpoint> Managers,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] ProtectedWriterRecovery? Recovery = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] ProtectedWriterTuningGrant? Tuning = null)
{
    internal ProtectedWriterIngress Ingress() => new(WriterFence, Direct, Forwarded, ForwarderIdentity, ForwarderLeafSha256,
        DeadlineMs, ClockSkewMs, Managers, Recovery, Tuning);

    internal bool IsValid() => Version == 1 && Ingress().IsValid() &&
        ProtectedIngressStartup.IsCanonicalPath(PolicySnapshot) && ProtectedIngressStartup.IsCanonicalPath(PolicyHeadDirectory) &&
        Path.GetDirectoryName(PolicySnapshot) != PolicyHeadDirectory &&
        Destinations is { Length: > 0 and <= 32 } && Destinations.All(destination => destination is not null);
}

internal sealed record ProtectedWriterIngress(HostReservationScope WriterFence, ProtectedIngressListener Direct,
    ProtectedIngressListener Forwarded, Guid ForwarderIdentity, string ForwarderLeafSha256, int DeadlineMs, int ClockSkewMs,
    ImmutableArray<RemoteManagerEndpoint> Managers,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] ProtectedWriterRecovery? Recovery = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] ProtectedWriterTuningGrant? Tuning = null)
{
    internal bool IsValid() => WriterFence is { } fence && OperationHeadProtocol.IsScopeValid(fence) &&
        Direct is { } direct && direct.IsValid() && Forwarded is { } forwarded && forwarded.IsValid() && direct.Port != forwarded.Port &&
        ForwarderIdentity != Guid.Empty && ForwarderIdentity != WriterFence.Identity &&
        OperationHeadProtocol.IsCanonicalDigest(ForwarderLeafSha256) && ProtectedIngressStartup.ValidDeadline(DeadlineMs) &&
        ClockSkewMs is >= 0 and <= 1000 && ClockSkewMs < DeadlineMs &&
        !Managers.IsDefault && (Managers.IsEmpty || new RemoteRouterBootstrap(1, WriterFence, Managers).IsValid()) &&
        (Recovery is null || Recovery.IsValid(fence, ForwarderIdentity) && Managers.All(manager => manager.AdoptionSignerSha256 is not null)) &&
        (Tuning is null || Recovery is not null && Tuning.IsValid() &&
            Managers.Count(manager => manager.Recipes.Any(Tuning.Target.Matches)) == 1);

    private bool VerifyRecovered(WriterJournalSnapshot recovered) => recovered.Managers.All(mark =>
        Managers.Any(manager => manager.Authority == mark.Authority)) &&
        (recovered.Tuning is not { Released: false } reservation || Tuning is { } tune &&
            tune.Target.Matches(reservation.Acquire.Target) && tune.OwnerSha256 == reservation.Acquire.OwnerSha256 &&
            tune.Target.CapabilitySha256 == reservation.Acquire.CapabilitySha256 &&
            Managers.Any(manager => manager.Authority == reservation.Acquire.Authority &&
                manager.Recipes.Contains(reservation.Acquire.Target)));

    internal WriterRequestJournal OpenJournal(ProtectedWriterRecovery recovery, RouterConfig config,
        CommercialSpendStore? spend = null) => WriterRequestJournal.Open(recovery.Scope,
        WriterFence.Identity, OperationHeadServingBrokerAnchor.ForWriter(recovery.Scope,
            new UnixDomainSocketEndPoint(recovery.HeadSocket), recovery.HeadLeafSha256), recovery.Epoch, recovery.IngressIdentity,
        TimeProvider.System, config.MaxEventSubscribers, VerifyRecovered, spend?.Domain ?? Guid.Empty,
        spend is null ? null : spend.ResolveWriterUse);
}

internal sealed record ProtectedWriterRecovery(HostReservationScope Scope, string HeadSocket, string HeadLeafSha256,
    long Epoch, Guid IngressIdentity)
{
    internal bool IsValid(HostReservationScope writer, Guid forwarder) => Scope is { } scope &&
        OperationHeadProtocol.IsScopeValid(scope) && scope.Identity != writer.Identity && scope.Slot != writer.Slot &&
        HeadSocket is { Length: > 0 } && ProtectedIngressStartup.IsCanonicalPath(HeadSocket) &&
        Encoding.UTF8.GetByteCount(HeadSocket) <= 107 && OperationHeadProtocol.IsCanonicalDigest(HeadLeafSha256) &&
        Epoch > 0 && IngressIdentity != Guid.Empty && IngressIdentity != writer.Identity && IngressIdentity != forwarder &&
        IngressIdentity == IdentityFor(writer.Identity, Epoch);

    internal static Guid IdentityFor(Guid writer, long epoch) => ManagerWriterIncarnation.IngressFor(writer, epoch);
}

internal sealed record ProtectedIngressForwarderBootstrap(int Version, HostReservationScope ForwarderFence,
    ProtectedIngressListener Ingress, Guid WriterIdentity, Uri Writer, string WriterLeafSha256, int DeadlineMs,
    int MaxRelays, int MaxRequestBodyBytes,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Guid? WriterIngressIdentity = null)
{
    internal bool IsValid() => Version == 1 && ForwarderFence is { } fence && OperationHeadProtocol.IsScopeValid(fence) &&
        Ingress is { } ingress && ingress.IsValid() && WriterIdentity != Guid.Empty && WriterIdentity != fence.Identity &&
        Writer is { Scheme: "https", AbsolutePath: "/", Query.Length: 0 } && VerifiedDispatchEnvelope.IsHttpEndpoint(Writer) &&
        IPAddress.TryParse(Writer.IdnHost, out _) &&
        OperationHeadProtocol.IsCanonicalDigest(WriterLeafSha256) && ProtectedIngressStartup.ValidDeadline(DeadlineMs) &&
        MaxRelays is > 0 and <= 64 && MaxRequestBodyBytes is > 0 and <= 16 * 1024 * 1024 &&
        (WriterIngressIdentity is null || WriterIngressIdentity != Guid.Empty && WriterIngressIdentity != WriterIdentity &&
            WriterIngressIdentity != fence.Identity);
}

[JsonSourceGenerationOptions(UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
    AllowDuplicateProperties = false, RespectNullableAnnotations = true, RespectRequiredConstructorParameters = true)]
[JsonSerializable(typeof(ProtectedIngressWriterBootstrap))]
[JsonSerializable(typeof(ProtectedIngressForwarderBootstrap))]
[JsonSerializable(typeof(OwnedPolicyHead))]
internal sealed partial class ProtectedIngressJson : JsonSerializerContext;

internal static class ProtectedIngressStartup
{
    internal static async Task<int> RunWriterAsync(string path, CancellationToken ct)
    {
        var (bootstrap, config, certificate) = ProtectedServingFiles.Read(path, read =>
        {
            var bootstrap = JsonSerializer.Deserialize(read("bootstrap.json"), ProtectedIngressJson.Default.ProtectedIngressWriterBootstrap);
            if (bootstrap is null || !bootstrap.IsValid()) throw Unavailable();
            var text = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true).GetString(read("router.toml"));
            var router = RouterConfigLoader.Load(text);
            if (!router.OwnedPrivatePolicy) throw Unavailable();
            return (bootstrap, router, ReadCertificate(read, "writer"));
        });
        using (certificate)
        using (HostReservation.OpenEnrolled(bootstrap.WriterFence))
        {
            var ownPin = certificate.GetCertHashString(HashAlgorithmName.SHA256);
            if (bootstrap.ForwarderLeafSha256 == ownPin) throw Unavailable();
            var head = ProtectedServingFiles.Read(bootstrap.PolicyHeadDirectory, read =>
                JsonSerializer.Deserialize(read("head.json"), ProtectedIngressJson.Default.OwnedPolicyHead));
            if (head is null) throw Unavailable();
            using var policy = await OwnedPolicyStore.OpenAsync(bootstrap.PolicySnapshot, new FixedPolicyHead(head), cancellationToken: ct)
                .ConfigureAwait(false);
            const OwnedInferencePermission allowed = OwnedInferencePermission.Inference | OwnedInferencePermission.Read | OwnedInferencePermission.Cancel;
            var verifier = new ProtectedCallerVerifier(bootstrap.Callers, bootstrap.Tuning is null ? allowed : allowed | OwnedInferencePermission.Tune);
            if (bootstrap.Tuning is { } tune && !tune.MatchesCallers(verifier.Scopes))
                throw Unavailable();
            var composition = new OwnedPrivateServerComposition(policy, bootstrap.Destinations, verifier.VerifyAsync);
            foreach (var scope in verifier.Scopes)
            {
                var group = await policy.ResolveAsync(scope, scope.ExistingGroup, mayCreate: false, ct).ConfigureAwait(false);
                if (group is null || !composition.Policy.ValidRestrictions(group) || !composition.Policy.ValidRestrictions(scope))
                    throw Unavailable();
            }

            var settings = bootstrap.Ingress();
            var transport = new ProtectedIngressWriter(settings, certificate, config.MaxRequestBodyBytes,
                bootstrap.Recovery is { } recovery ? () => settings.OpenJournal(recovery, config) : null);
            if (bootstrap.Managers.IsEmpty)
            {
                await using var app = ServerApp.Build([], null, config, TimeProvider.System, ownedComposition: composition,
                    protectedIngress: transport);
                await app.StartAsync(ct).ConfigureAwait(false);
                await app.WaitForShutdownAsync(ct).ConfigureAwait(false);
                return 0;
            }
            using var managerIdentity = ProtectedServingFiles.Read(path, read => ReadCertificate(read, "router"));
            var managerPin = managerIdentity.GetCertHashString(HashAlgorithmName.SHA256);
            if (managerPin == ownPin || managerPin == bootstrap.ForwarderLeafSha256) throw Unavailable();
            return await RemoteRouterProgram.ServeAsync([], config, bootstrap.Managers, managerIdentity, ct, composition, transport, tuning: bootstrap.Tuning)
                .ConfigureAwait(false);
        }
    }

    internal static async Task<int> RunForwarderAsync(string path, CancellationToken ct)
    {
        var (bootstrap, certificate) = ProtectedServingFiles.Read(path, read =>
        {
            var bootstrap = JsonSerializer.Deserialize(read("bootstrap.json"), ProtectedIngressJson.Default.ProtectedIngressForwarderBootstrap);
            if (bootstrap is null || !bootstrap.IsValid()) throw Unavailable();
            return (bootstrap, ReadCertificate(read, "forwarder"));
        });
        using (certificate)
        using (HostReservation.OpenEnrolled(bootstrap.ForwarderFence))
        {
            if (bootstrap.WriterLeafSha256 == certificate.GetCertHashString(HashAlgorithmName.SHA256)) throw Unavailable();
            await using var app = ServerApp.BuildIngressForwarder(bootstrap, certificate);
            await app.StartAsync(ct).ConfigureAwait(false);
            await app.WaitForShutdownAsync(ct).ConfigureAwait(false);
            return 0;
        }
    }

    internal static bool ValidDeadline(int milliseconds) => milliseconds is >= 100 and <= 600_000;

    internal static TimeSpan PreRequestTimeout(int milliseconds) => TimeSpan.FromMilliseconds(Math.Min(milliseconds, 5000));

    internal static bool IsCanonicalPath(string path) => Path.IsPathFullyQualified(path) && !path.Contains('\0', StringComparison.Ordinal) &&
        Path.GetFullPath(path) == path;

    internal static X509Certificate2 ReadCertificate(Func<string, byte[]> read, string role) =>
        X509Certificate2.CreateFromPem(Encoding.UTF8.GetString(read(role + "-certificate.pem")),
            Encoding.UTF8.GetString(read(role + "-key.pem")));

    internal static void Listen(KestrelServerOptions server, ProtectedIngressListener endpoint, X509Certificate2 certificate,
        TimeSpan handshakeTimeout, string? clientPin = null) => server.Listen(IPAddress.Parse(endpoint.Address), endpoint.Port, listener =>
    {
        listener.Protocols = Microsoft.AspNetCore.Server.Kestrel.Core.HttpProtocols.Http1;
        listener.UseHttps(tls =>
        {
            tls.ServerCertificate = certificate;
            tls.HandshakeTimeout = handshakeTimeout;
            if (clientPin is not null)
            {
                tls.ClientCertificateMode = ClientCertificateMode.RequireCertificate;
                tls.ClientCertificateValidation = (client, _, _) => client.GetCertHashString(HashAlgorithmName.SHA256) == clientPin;
            }
        });
    });

    private static InvalidOperationException Unavailable() => new("The protected ingress enrollment is unavailable.");

    private sealed class FixedPolicyHead(OwnedPolicyHead head) : IOwnedPolicyHeadAuthority
    {
        public ValueTask<OwnedPolicyHead?> ReadAsync(CancellationToken cancellationToken) => ValueTask.FromResult<OwnedPolicyHead?>(head);

        public ValueTask<bool> CompareAndCommitAsync(OwnedPolicyHead? previous, OwnedPolicyHead proposed,
            CancellationToken cancellationToken) => ValueTask.FromResult(false);
    }
}
