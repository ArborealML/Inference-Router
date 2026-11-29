using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Server.Kestrel.Https;
using Arboreal.InferenceRouter.Lifecycle;
using HttpProtocols = Microsoft.AspNetCore.Server.Kestrel.Core.HttpProtocols;

namespace Arboreal.InferenceRouter.Server;

internal sealed record ManagerServingSettings(ManagerAuthorityBinding Authority, string BindAddress, int Port, string RouterLeafSha256,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? AdoptionSignerSha256 = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] ManagerDelegationAuthority? Delegation = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] ManagerTuningEnrollment? Tuning = null)
{
    internal bool IsValid() => Authority is { } authority && authority.IsValid() &&
        IPAddress.TryParse(BindAddress, out _) && Port is > 0 and <= 65535 &&
        OperationHeadProtocol.IsCanonicalDigest(RouterLeafSha256) &&
        (AdoptionSignerSha256 is null || OperationHeadProtocol.IsCanonicalDigest(AdoptionSignerSha256)) &&
        (Delegation is null || AdoptionSignerSha256 is not null && Delegation.IsValid()) &&
        (Tuning is null || AdoptionSignerSha256 is not null && Tuning.IsValid());
}

internal sealed record ManagerTuningEnrollment(string Engine, string Model, string Profile, string RecipeSha256,
    string CapabilitySha256, string Dialect = "maya-openai-native-v1")
{
    internal bool IsValid() => HeadReadScope.IsName(Engine) && HeadReadScope.IsName(Model) &&
        HeadReadScope.IsName(Profile) && OperationHeadProtocol.IsCanonicalDigest(RecipeSha256) &&
        OperationHeadProtocol.IsCanonicalDigest(CapabilitySha256) && Dialect == "maya-openai-native-v1";

    internal bool Matches(VerifiedDispatchTarget target) => target.Engine == Engine && target.Model == Model &&
        target.Tier == Profile && target.PlanDigest == RecipeSha256;
}

internal interface IManagerTuningService
{
    Task<ManagerTuningReply> TuneAsync(ManagerTuningRequest request, ReadOnlyMemory<byte> body, CancellationToken cancellationToken);
}

internal interface IManagerOperationService
{
    ValueTask<ManagerRouteInventory?> ReadInventoryAsync(CancellationToken token);
    ManagerOfferReply ReadDisposition(ManagerOffer offer);
    ManagerOfferReply Signal(ManagerSignal signal, bool authenticatedProof = false);
    ManagerOfferReply AcceptActivation(ManagerOffer offer);
    Task<ManagerOfferReply> DispatchAsync(ManagerOffer offer, ReadOnlyMemory<byte> body,
        Func<HttpResponseMessage, CancellationToken, Task> copyResponse, Func<CancellationToken, Task> endResponse,
        CancellationToken transportToken);
}

// A restarted leaf may still answer exact disposition reads while its exclusive
// physical boundary is unproved. It advertises no ready generation or offer lane.
internal sealed class RecoveringManager(ManagerAuthorityBinding authority, ServingBrokerLedger ledger,
    ManagerTuningEnrollment? tuning = null) : IManagerOperationService, IManagerTuningService
{
    public ValueTask<ManagerRouteInventory?> ReadInventoryAsync(CancellationToken token) => ValueTask.FromResult<ManagerRouteInventory?>(
        ledger.ReadManagerInventory(authority, route: null) is { } current
            ? new(authority, current.Floor, current.Highest, null, null, 0, 0, 0, 0, AcceptingOperations: false) : null);

    public ManagerOfferReply ReadDisposition(ManagerOffer offer) => ledger.ReconcileManager(offer);
    // A read-only recovery leaf can report an existing or previously compacted
    // disposition, but it cannot commit a new adoption.
    public ManagerOfferReply Signal(ManagerSignal signal, bool authenticatedProof = false) => signal.AdoptedProof is null
        ? ReadDisposition(signal.Offer)
        : ledger.SignalManager(signal, DateTimeOffset.UtcNow, authenticatedProof, mayPersistAdoption: false);
    public ManagerOfferReply AcceptActivation(ManagerOffer offer) => ReadDisposition(offer);
    public Task<ManagerOfferReply> DispatchAsync(ManagerOffer offer, ReadOnlyMemory<byte> body,
        Func<HttpResponseMessage, CancellationToken, Task> copyResponse, Func<CancellationToken, Task> endResponse,
        CancellationToken transportToken) => Task.FromResult(offer.BindsDispatchBody(body.Span)
            ? ReadDisposition(offer) : new(ManagerReplyKind.Refused));

    public Task<ManagerTuningReply> TuneAsync(ManagerTuningRequest request, ReadOnlyMemory<byte> body,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!request.IsValid() || request.Acquire.Authority != authority || tuning?.Matches(request.Acquire.Target) != true ||
            request.Acquire.CapabilitySha256 != tuning.CapabilitySha256)
            return Task.FromResult(new ManagerTuningReply(TuningBrokerOutcome.Refused));
        return Task.FromResult(new ManagerTuningReply(request.Action == ManagerTuningAction.Read
            ? ledger.ReadTuning(request.Acquire).Outcome : TuningBrokerOutcome.Unknown,
            Original: request is { Action: ManagerTuningAction.Read, Original: { } original }
                ? ledger.ReadTuningOriginal(request.Acquire, original) : null));
    }

}

internal static class ManagerTransportServer
{
    internal const string Prefix = "/manager/v1";
    internal const string ResponseMarker = "X-Air-Manager-Response";
    internal const string ProtectedInventoryOption = "?protected=1";
    internal const string HostDeadlineInventoryHeader = "X-Air-Manager-Host-Deadline";
    private static readonly TimeSpan MetadataTimeout = TimeSpan.FromSeconds(10);
    private const int DispatchLimit = 16;
    private const int CopyBytes = 16 * 1024;

    internal static WebApplication Build(ManagerServingSettings settings, X509Certificate2 certificate, IManagerOperationService leaf,
        ManagerProofAuthentication? proofSigner = null, TimeProvider? clock = null, ManagerWriterGate? writerGate = null)
    {
        if (settings.AdoptionSignerSha256 != proofSigner?.KeySha256 || (settings.Delegation is null) != (writerGate is null))
            throw new InvalidOperationException("The commissioned adoption proof signer does not match enrollment.");
        var time = clock ?? TimeProvider.System;
        var builder = WebApplication.CreateSlimBuilder([]);
        builder.WebHost.ConfigureKestrel(server =>
        {
            server.Limits.MaxRequestBodySize = RemoteManagerProtocol.MaximumBody + RemoteManagerProtocol.MaximumMetadata + sizeof(int);
            server.Limits.MaxConcurrentConnections = 128;
            server.Listen(IPAddress.Parse(settings.BindAddress), settings.Port, listener =>
            {
                listener.Protocols = HttpProtocols.Http1;
                listener.UseHttps(tls =>
                {
                    tls.ServerCertificate = certificate;
                    tls.ClientCertificateMode = ClientCertificateMode.RequireCertificate;
                    tls.ClientCertificateValidation = (client, _, _) => string.Equals(
                        client.GetCertHashString(HashAlgorithmName.SHA256), settings.RouterLeafSha256, StringComparison.Ordinal);
                });
            });
        });
        var app = builder.Build();
        var liveDispatch = 0;
        app.MapGet(Prefix + "/inventory", async (HttpContext ctx) =>
        {
            using var budget = StartBudget(ctx);
            if (await leaf.ReadInventoryAsync(budget.Token).ConfigureAwait(false) is not { } inventory)
            {
                ctx.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
                return;
            }
            var capable = inventory with
            {
                AvailableAdoptionSignerSha256 = ctx.Request.QueryString.Value == ProtectedInventoryOption &&
                    inventory.AcceptingOperations && CurrentSigner() ? proofSigner?.KeySha256 : null,
                CurrentWriter = ctx.Request.QueryString.Value == ProtectedInventoryOption ? writerGate?.Current : null,
                ManagedOperationTimeoutMs = ctx.Request.Headers.TryGetValue(HostDeadlineInventoryHeader, out var version) &&
                    version.Count == 1 && version[0] == "1" ? inventory.ManagedOperationTimeoutMs : null,
            };
            await BoundedJsonFrame.WriteAsync(ctx.Response.Body, capable, RemoteManagerJson.Default.ManagerRouteInventory,
                RemoteManagerProtocol.MaximumMetadata, budget.Token).ConfigureAwait(false);
        });
        if (writerGate is not null)
            app.MapPost(Prefix + "/delegation", async (HttpContext ctx) =>
            {
                using var budget = StartBudget(ctx);
                CheckLength(ctx, RemoteManagerProtocol.MaximumMetadata + sizeof(int));
                var signed = await BoundedJsonFrame.ReadAsync(ctx.Request.Body, RemoteManagerJson.Default.SignedManagerWriterGrant,
                    RemoteManagerProtocol.MaximumMetadata, budget.Token).ConfigureAwait(false);
                await EnsureEndAsync(ctx, budget.Token).ConfigureAwait(false);
                if (writerGate.Install(signed) is not { } installed)
                {
                    ctx.Response.StatusCode = StatusCodes.Status409Conflict;
                    return;
                }
                if (leaf is CommissionedManagerLeaf active) active.WithdrawObsoleteOffers(installed.Incarnation);
                await BoundedJsonFrame.WriteAsync(ctx.Response.Body, installed, RemoteManagerJson.Default.ManagerWriterGrant,
                    RemoteManagerProtocol.MaximumMetadata, budget.Token).ConfigureAwait(false);
            });
        app.MapPost(Prefix + "/activate", async (HttpContext ctx) =>
        {
            using var budget = StartBudget(ctx);
            var offer = await ReadOnlyOfferAsync(ctx, budget.Token).ConfigureAwait(false);
            await ReplyWithSealAsync(ctx, EffectRefusal(offer) is { } refusal ? new(refusal) : leaf.AcceptActivation(offer),
                budget.Token).ConfigureAwait(false);
        });
        app.MapPost(Prefix + "/reconcile", async (HttpContext ctx) =>
        {
            using var budget = StartBudget(ctx);
            var offer = await ReadOnlyOfferAsync(ctx, budget.Token).ConfigureAwait(false);
            await ReplyWithSealAsync(ctx, leaf.ReadDisposition(offer), budget.Token).ConfigureAwait(false);
        });
        app.MapPost(Prefix + "/signal", async (HttpContext ctx) =>
        {
            using var budget = StartBudget(ctx);
            CheckLength(ctx, RemoteManagerProtocol.MaximumMetadata + sizeof(int));
            var signal = await BoundedJsonFrame.ReadAsync(ctx.Request.Body, RemoteManagerJson.Default.ManagerSignal,
                RemoteManagerProtocol.MaximumMetadata, budget.Token).ConfigureAwait(false);
            await EnsureEndAsync(ctx, budget.Token).ConfigureAwait(false);
            var sealedProof = signal.AdoptedProof is { Seal: not null };
            var authenticated = sealedProof && proofSigner?.Verifies(signal.AdoptedProof!) == true;
            var result = sealedProof && !authenticated ? new(ManagerReplyKind.Refused)
                : signal.Offer.RetainProofUntilAdopted && proofSigner is null ? leaf.ReadDisposition(signal.Offer)
                : leaf.Signal(signal, authenticated);
            await ReplyWithSealAsync(ctx, result, budget.Token).ConfigureAwait(false);
        });
        app.MapPost(Prefix + "/dispatch", (RequestDelegate)DispatchAsync);
        if (settings.Tuning is not null && leaf is IManagerTuningService)
            app.MapPost(Prefix + "/tuning", (RequestDelegate)TuneAsync);
        return app;

        async Task TuneAsync(HttpContext ctx)
        {
            if (Interlocked.Increment(ref liveDispatch) > DispatchLimit)
            {
                Interlocked.Decrement(ref liveDispatch);
                ctx.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
                return;
            }
            try
            {
                using var budget = StartBudget(ctx);
                CheckLength(ctx, RemoteManagerProtocol.MaximumBody + RemoteManagerProtocol.MaximumMetadata + sizeof(int));
                var command = await BoundedJsonFrame.ReadAsync(ctx.Request.Body, TuningTransportJson.Default.ManagerTuningRequest,
                    RemoteManagerProtocol.MaximumMetadata, budget.Token).ConfigureAwait(false);
                if (!command.IsValid()) throw new BadHttpRequestException("Invalid tuning metadata.");
                if (writerGate is null ? command.CurrentWriter is not null : command.CurrentWriter is null ||
                    writerGate.Current != command.CurrentWriter)
                {
                    ctx.Response.StatusCode = StatusCodes.Status409Conflict;
                    return;
                }
                var payload = new byte[command.BodyLength];
                await ctx.Request.Body.ReadExactlyAsync(payload, budget.Token).ConfigureAwait(false);
                await EnsureEndAsync(ctx, budget.Token).ConfigureAwait(false);
                var result = await ((IManagerTuningService)leaf).TuneAsync(command, payload, budget.Token).ConfigureAwait(false);
                await BoundedJsonFrame.WriteAsync(ctx.Response.Body, result, TuningTransportJson.Default.ManagerTuningReply,
                    RemoteManagerProtocol.MaximumMetadata, budget.Token).ConfigureAwait(false);
            }
            finally { Interlocked.Decrement(ref liveDispatch); }
        }

        async Task DispatchAsync(HttpContext ctx)
        {
            if (Interlocked.Increment(ref liveDispatch) > DispatchLimit)
            {
                Interlocked.Decrement(ref liveDispatch);
                // The handler never reaches the acceptance CAS in this case.
                await ReplyAsync(ctx, new(ManagerReplyKind.Refused), ctx.RequestAborted).ConfigureAwait(false);
                return;
            }
            var responseEnded = false;
            try
            {
                using var budget = StartBudget(ctx);
                CheckLength(ctx, RemoteManagerProtocol.MaximumBody + RemoteManagerProtocol.MaximumMetadata + sizeof(int));
                var offer = await ReadOfferAsync(ctx, budget.Token).ConfigureAwait(false);
                if (!offer.IsValid()) throw new BadHttpRequestException("Invalid manager dispatch metadata.");
                if ((offer.Tuning is not null && settings.Tuning?.Matches(offer.Recipe) != true
                    ? ManagerReplyKind.Refused : EffectRefusal(offer)) is { } refusal)
                {
                    await ReplyAsync(ctx, new(refusal), budget.Token).ConfigureAwait(false);
                    return;
                }
                var body = new byte[offer.BodyLength];
                await ctx.Request.Body.ReadExactlyAsync(body, budget.Token).ConfigureAwait(false);
                await EnsureEndAsync(ctx, budget.Token).ConfigureAwait(false);
                var result = await leaf.DispatchAsync(offer, body, CopyAsync, EndAsync, ctx.RequestAborted).ConfigureAwait(false);
                if (!ctx.Response.HasStarted) await ReplyWithSealAsync(ctx, result, ctx.RequestAborted).ConfigureAwait(false);
                else if (!responseEnded) ctx.Abort();
            }
            finally { Interlocked.Decrement(ref liveDispatch); }

            async Task CopyAsync(HttpResponseMessage response, CancellationToken token)
            {
                ctx.Response.StatusCode = (int)response.StatusCode;
                ctx.Response.Headers[ResponseMarker] = "upstream";
                ctx.Response.ContentType = response.Content.Headers.ContentType?.ToString();
                using var upstream = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
                await ctx.Response.StartAsync(token).ConfigureAwait(false);
                // Every read follows a completed downstream write. There is no application
                // response queue between the two sockets.
                await upstream.CopyToAsync(ctx.Response.Body, CopyBytes, token).ConfigureAwait(false);
            }

            async Task EndAsync(CancellationToken token)
            {
                await ctx.Response.CompleteAsync().WaitAsync(token).ConfigureAwait(false);
                responseEnded = true;
            }
        }

        ValueTask ReplyWithSealAsync(HttpContext context, ManagerOfferReply reply, CancellationToken token) =>
            ReplyAsync(context, proofSigner is not null && reply is { Outcome: ManagerReplyKind.Known, Disposition: { } proof }
                ? reply with { Disposition = proofSigner.Seal(proof) } : reply, token);

        bool CurrentSigner() => proofSigner?.AllowsNewEffect(time.GetUtcNow()) == true;
        ManagerReplyKind? EffectRefusal(ManagerOffer offer) =>
            (writerGate is not null ? !writerGate.Allows(offer) : offer.Authorization is not null) ? ManagerReplyKind.Fenced :
            offer.RetainProofUntilAdopted && !CurrentSigner() ? ManagerReplyKind.Refused : null;
    }

    private static CancellationTokenSource StartBudget(HttpContext ctx)
    {
        var budget = CancellationTokenSource.CreateLinkedTokenSource(ctx.RequestAborted);
        budget.CancelAfter(MetadataTimeout);
        return budget;
    }

    private static void CheckLength(HttpContext ctx, int maximum)
    {
        if (ctx.Request.ContentLength is not { } length || length <= sizeof(int) || length > maximum)
            throw new BadHttpRequestException("Invalid manager request length.");
    }

    private static Task<ManagerOffer> ReadOfferAsync(HttpContext ctx, CancellationToken token) =>
        BoundedJsonFrame.ReadAsync(ctx.Request.Body, RemoteManagerJson.Default.ManagerOffer,
            RemoteManagerProtocol.MaximumMetadata, token).AsTask();

    private static async Task<ManagerOffer> ReadOnlyOfferAsync(HttpContext ctx, CancellationToken token)
    {
        CheckLength(ctx, RemoteManagerProtocol.MaximumMetadata + sizeof(int));
        var offer = await ReadOfferAsync(ctx, token).ConfigureAwait(false);
        await EnsureEndAsync(ctx, token).ConfigureAwait(false);
        return offer;
    }

    private static async Task EnsureEndAsync(HttpContext ctx, CancellationToken token)
    {
        if (await ctx.Request.Body.ReadAsync(new byte[1], token).ConfigureAwait(false) != 0)
            throw new BadHttpRequestException("Unexpected manager request data.");
    }

    private static ValueTask ReplyAsync(HttpContext ctx, ManagerOfferReply reply, CancellationToken token)
    {
        ctx.Response.Headers[ResponseMarker] = "disposition";
        return BoundedJsonFrame.WriteAsync(ctx.Response.Body, reply, RemoteManagerJson.Default.ManagerOfferReply,
            RemoteManagerProtocol.MaximumMetadata, token);
    }
}
