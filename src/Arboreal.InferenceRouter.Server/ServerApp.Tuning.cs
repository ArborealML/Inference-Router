using System.Text;
using Arboreal.InferenceRouter.Lifecycle;

namespace Arboreal.InferenceRouter.Server;

internal sealed record ProtectedWriterTuningGrant(string Owner, string Group, ManagerTuningEnrollment Target)
{
    private const OwnedInferencePermission Rights = OwnedInferencePermission.Inference | OwnedInferencePermission.Tune;

    internal bool IsValid() => OwnedPrivatePolicy.IsIdentifier(Owner) && Group is { Length: 32 } &&
        Guid.TryParseExact(Group, "N", out var id) && Group == id.ToString("N") && Target is { } target && target.IsValid();

    internal bool Allows(VerifiedInferenceScope scope) => scope.Owner == Owner && scope.ExistingGroup == Group && scope.Permits(Rights);

    internal bool MatchesCallers(IReadOnlyCollection<VerifiedInferenceScope> scopes) =>
        scopes.Any(Allows) && !scopes.Any(scope => scope.Permits(OwnedInferencePermission.Tune) && !Allows(scope));

    internal string OwnerSha256 => TuningBrokerProtocol.Digest(Encoding.UTF8.GetBytes(Owner + "/" + Group));
}

internal sealed class ProtectedWriterTuning(ProtectedWriterTuningGrant grant, ManagerAuthorityBinding authority,
    VerifiedDispatchTarget target, AuthenticatedRemoteHostClient manager) : IDisposable
{
    private readonly SemaphoreSlim _changes = new(1);
    private Guid _abandoned;

    internal bool Admits(VerifiedInferenceScope scope, WriterTuningRequest request) =>
        grant.Allows(scope) && request.Engine == target.Engine && request.Model == target.Model &&
        request.Profile == target.Tier && request.RecipeSha256 == target.PlanDigest;

    internal static void Restore(RouterCore router, WriterRequestJournal journal)
    {
        if (journal.Read().Tuning is { Released: false } retained && !router.RestoreTuningFence(retained.Acquire))
            throw new InvalidOperationException("The retained tuning exclusion could not be restored.");
    }

    public void Dispose() => _changes.Dispose();

    internal async Task ReconcileAsync(RouterCore router, WriterRequestJournal journal, CancellationToken token)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(500));
        try
        {
            do
            {
                await _changes.WaitAsync(token).ConfigureAwait(false);
                try
                {
                    var state = journal.Read();
                    if (state.Tuning is { Released: false } reservation && (reservation.Epoch != state.Epoch ||
                        reservation.Draining || _abandoned == reservation.Acquire.Id || reservation.Acquire.Expires <= DateTimeOffset.UtcNow))
                        await ReleaseAsync(router, journal, reservation.Acquire, Guid.NewGuid(), token).ConfigureAwait(false);
                }
                finally { _changes.Release(); }
            } while (await timer.WaitForNextTickAsync(token).ConfigureAwait(false));
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
    }

    internal async Task<ManagerTuningReply> ActAsync(RouterCore router, WriterRequestJournal journal, OwnedTicketPolicy policy,
        WriterTuningRequest request, byte[] body, CancellationToken token)
    {
        if (!journal.Available) return new(TuningBrokerOutcome.Unknown);
        if (request.Action == WriterTuningAction.Acquire)
        {
            await _changes.WaitAsync(token).ConfigureAwait(false);
            try { return await AcquireAsync(router, journal, policy, request, token).ConfigureAwait(false); }
            finally { _changes.Release(); }
        }

        if (journal.Read().Tuning is not { } reservation || reservation.Acquire.Id != request.Lease)
            return new(TuningBrokerOutcome.Refused, RefusalStage: TuningRefusalStage.WriterLease);
        var acquire = reservation.Acquire;
        if (reservation.Released) return new(TuningBrokerOutcome.Released);
        if (request.Action == WriterTuningAction.Release)
        {
            await _changes.WaitAsync(token).ConfigureAwait(false);
            try { return await ReleaseAsync(router, journal, acquire, request.Challenge, token).ConfigureAwait(false); }
            finally { _changes.Release(); }
        }

        if (request.Action == WriterTuningAction.Read)
            return await manager.TuneAsync(new(ManagerTuningAction.Read, acquire, Guid.Empty, request.Original), default, token).ConfigureAwait(false) ??
                new(TuningBrokerOutcome.Unknown);
        if (reservation.Draining || reservation.Epoch != journal.Read().Epoch || acquire.Expires <= DateTimeOffset.UtcNow)
            return new(TuningBrokerOutcome.Refused, RefusalStage: TuningRefusalStage.WriterLease);
        if (router.TuningReservationRefusal(acquire, policy) is { } refusal)
            return new(TuningBrokerOutcome.Refused, RefusalStage: refusal);

        switch (request.Action)
        {
            case WriterTuningAction.Count:
                if (TuningBrokerProtocol.ReadTextAllowance(body, target.Model) == 0)
                    return new(TuningBrokerOutcome.Refused, RefusalStage: TuningRefusalStage.WriterCountShape);
                return await manager.TuneAsync(new(ManagerTuningAction.Count, acquire, request.Challenge,
                    BodySha256: TuningBrokerProtocol.Digest(body), BodyLength: body.Length), body, token).ConfigureAwait(false) ??
                    new(TuningBrokerOutcome.Unknown);

            case WriterTuningAction.Start:
                if (await manager.ReadInventoryAsync(token).ConfigureAwait(false) is not { AcceptingOperations: true } inventory ||
                    !ManagedOperationDeadline.MatchesTuningPolicy(acquire.ManagedOperationTimeoutMs, inventory.ManagedOperationTimeoutMs) ||
                    token.IsCancellationRequested)
                    return new(TuningBrokerOutcome.Refused, RefusalStage: TuningRefusalStage.WriterPolicy);
                var allowance = TuningBrokerProtocol.ReadTextAllowance(body, target.Model);
                if (allowance == 0) return new(TuningBrokerOutcome.Refused);
                return await manager.TuneAsync(new(ManagerTuningAction.Claim, acquire, Guid.Empty, request.Original,
                    BodySha256: TuningBrokerProtocol.Digest(body), OutputAllowance: allowance), default, token).ConfigureAwait(false) ??
                    new(TuningBrokerOutcome.Unknown);

            case WriterTuningAction.Observe:
                return await manager.TuneAsync(new(ManagerTuningAction.Observe, acquire, request.Challenge, request.Original),
                    default, token).ConfigureAwait(false) ?? new(TuningBrokerOutcome.Unknown);

            default:
                return new(TuningBrokerOutcome.Refused);
        }
    }

    internal static TuningAuthorizedSample? ToAuthorizedSample(WriterRequestJournal journal, WriterTuningRequest request,
        ReadOnlySpan<byte> body, ManagerTuningReply result)
    {
        if (journal.Available && journal.Read().Tuning is { Draining: false, Released: false } reservation &&
            reservation.Acquire.Id == request.Lease && result is { Outcome: TuningBrokerOutcome.Held,
                Original: { Phase: TuningOriginalPhase.Claimed, Count: { } count } original } && original.Request == request.Original &&
            count.IsValid() && count.BodySha256 == TuningBrokerProtocol.Digest(body))
            return new(new(request.Lease, original.Request), reservation.Acquire.Target, reservation.Acquire.Route,
                original.Count.PromptTokens + (long)original.Count.OutputAllowance, reservation.Acquire.ManagedOperationTimeoutMs);
        return null;
    }

    private async Task<ManagerTuningReply> AcquireAsync(RouterCore router, WriterRequestJournal journal, OwnedTicketPolicy policy,
        WriterTuningRequest request, CancellationToken token)
    {
        if (journal.Read().Tuning is { } prior)
        {
            if (prior.Acquire.Id == request.Lease) return prior.Released ? new(TuningBrokerOutcome.Released) :
                await manager.TuneAsync(new(ManagerTuningAction.Read, prior.Acquire, Guid.Empty), default, token).ConfigureAwait(false) ??
                    new(TuningBrokerOutcome.Unknown);
            if (!prior.Released) return new(TuningBrokerOutcome.Refused);
        }
        if (await manager.ReadInventoryAsync(token).ConfigureAwait(false) is not { AcceptingOperations: true } inventory || token.IsCancellationRequested)
            return new(TuningBrokerOutcome.Refused, RefusalStage: TuningRefusalStage.ManagerEnrollment);
        var now = DateTimeOffset.UtcNow;
        if (TuningBrokerProtocol.IssuedAt(request.Lease) is not { } start || start > now + TuningBrokerProtocol.ClockSkew ||
            start + TuningBrokerProtocol.LeaseLifetime <= now ||
            router.ReadTuningResident(target, policy) is not { } resident) return new(TuningBrokerOutcome.Refused);

        var writer = manager.TuningWriter;
        if (manager.RequiresTuningWriter && writer is null) return new(TuningBrokerOutcome.Refused);
        var acquire = new TuningAcquire(request.Lease, grant.OwnerSha256, authority, target, resident.Route,
            resident.Credential.Epoch, grant.Target.CapabilitySha256, OriginWriter: writer,
            ManagedOperationTimeoutMs: inventory.ManagedOperationTimeoutMs);
        if (!router.TryFenceTuning(acquire, policy)) return new(TuningBrokerOutcome.Refused);
        if (!journal.RegisterTuning(acquire))
        {
            // A failed journal advance may have committed. The next writer restores that
            // fence from the anchored head. This writer must retain the local exclusion.
            return new(TuningBrokerOutcome.Unknown);
        }

        _abandoned = acquire.Id;
        var reply = await manager.TuneAsync(new(ManagerTuningAction.Acquire, acquire, request.Challenge), default, token)
            .ConfigureAwait(false);
        if (reply?.Outcome == TuningBrokerOutcome.Held && !token.IsCancellationRequested) _abandoned = Guid.Empty;
        else if (reply?.Outcome is TuningBrokerOutcome.Refused or TuningBrokerOutcome.Released && journal.ClearTuning(acquire))
        {
            router.EndTuningFence(acquire, released: true);
            _abandoned = Guid.Empty;
        }
        return reply ?? new(TuningBrokerOutcome.Unknown);
    }

    private async Task<ManagerTuningReply> ReleaseAsync(RouterCore router, WriterRequestJournal journal, TuningAcquire acquire,
        Guid challenge, CancellationToken token)
    {
        router.EndTuningFence(acquire, released: false);
        if (!journal.DrainTuning(acquire)) return new(TuningBrokerOutcome.Unknown);
        var reply = await manager.TuneAsync(new(ManagerTuningAction.Release, acquire, challenge), default, token)
            .ConfigureAwait(false);
        if (reply?.Outcome != TuningBrokerOutcome.Released) return reply ?? new(TuningBrokerOutcome.Unknown);
        if (!journal.ClearTuning(acquire)) return new(TuningBrokerOutcome.Unknown);
        router.EndTuningFence(acquire, released: true);
        _abandoned = Guid.Empty;
        return reply;
    }
}

public static partial class ServerApp
{
    private static async Task AcceptTuningAsync(HttpContext ctx, RequestDelegate next, ProtectedWriterTuning tuning,
        ProtectedIngressWriter ingress, OwnedPrivateServerComposition composition, TimeProvider clock)
    {
        if (ctx.Request.Path.Value != WriterTuningRequest.Path)
        {
            await next(ctx).ConfigureAwait(false);
            return;
        }
        var token = ctx.RequestAborted;
        var ingressAdmission = (OwnedHttpAdmission)ctx.Items[ProtectedInferenceRequest]!;
        var ingressCutoff = ingressAdmission.Deadline!.Value;
        var router = ctx.RequestServices.GetRequiredService<RouterCore>();
        var transportLimit = RemoteManagerProtocol.MaximumBody + RemoteManagerProtocol.MaximumMetadata + sizeof(int);
        if (ctx.Connection.LocalPort != ingress.DirectPort || ingress.Journal is not { } journal ||
            ctx.Request.ContentLength is not { } length || length <= sizeof(int) || length > transportLimit ||
            ctx.Request.ContentType != "application/octet-stream" || ProtectedIngressProtocol.RequestHeaders.Any(ctx.Request.Headers.ContainsKey) ||
            await composition.Verify(ctx, token).ConfigureAwait(false) is not { } scope || !scope.Permits(OwnedInferencePermission.Tune))
        {
            await OwnedScopeError(ctx).ConfigureAwait(false);
            return;
        }

        ctx.Response.Headers.CacheControl = "no-store";
        UseCountedIngressBody(ctx);
        WriterTuningRequest command;
        try
        {
            command = await BoundedJsonFrame.ReadAsync(ctx.Request.Body, TuningTransportJson.Default.WriterTuningRequest,
                RemoteManagerProtocol.MaximumMetadata, token).ConfigureAwait(false);
        }
        catch (Exception error) when (!token.IsCancellationRequested && OperationHeadTransport.IsUnavailable(error))
        {
            await InvalidTuningBodyAsync(ctx).ConfigureAwait(false);
            return;
        }
        if (!command.IsValid() || !tuning.Admits(scope, command))
        {
            await OwnedScopeError(ctx).ConfigureAwait(false);
            return;
        }
        if (command.BodyLength > router.MaxRequestBodyBytes)
        {
            await IngressBodyTooLarge(ctx).ConfigureAwait(false);
            return;
        }

        if (command.Action == WriterTuningAction.Start)
        {
            var reservation = journal.Read().Tuning?.Acquire;
            if (reservation is not { Expires: { } leaseCutoff } || reservation.Id != command.Lease)
            {
                await TuningOriginalUnavailableAsync(ctx).ConfigureAwait(false);
                return;
            }
            if (leaseCutoff < ingressCutoff) ingressCutoff = leaseCutoff;
            var remaining = ingressCutoff - clock.GetUtcNow();
            token.ThrowIfCancellationRequested();
            if (remaining <= TimeSpan.Zero)
            {
                await IngressDeadline(ctx).ConfigureAwait(false);
                return;
            }
            await RunWithinIngressDeadlineAsync(ctx, StartSampleAsync, remaining, clock).ConfigureAwait(false);
            return;
        }

        if (await ReadTuningArgumentsAsync().ConfigureAwait(false) is not { } arguments) return;
        var observationLease = journal.Read().Tuning?.Acquire;
        var reply = await tuning.ActAsync(router, journal, new(arguments.Group, scope, PrivateDestinationCapability.Chat),
            command, arguments.Payload, token).ConfigureAwait(false);
        if (command.Action == WriterTuningAction.Acquire && reply.Outcome == TuningBrokerOutcome.Held)
            reply = reply with { MaximumBodyBytes = Math.Min(router.MaxRequestBodyBytes, RemoteManagerProtocol.MaximumBody) };

        if (reply.Observation is { Target: { } target } observation && target.DeadlinePolicySha256.Value is { } backendDeadline &&
            observationLease is { } acquire && acquire.Id == command.Lease)
        {
            var digest = TuningDeadlineDigest(backendDeadline, ingress.Deadline, acquire);
            reply = reply with { Observation = observation with
            {
                Target = target with { DeadlinePolicySha256 = new TuneFact<string> { Kind = "known", Value = digest } },
            } };
        }
        await BoundedJsonFrame.WriteAsync(ctx.Response.Body, reply, TuningTransportJson.Default.ManagerTuningReply,
            RemoteManagerProtocol.MaximumMetadata, token).ConfigureAwait(false);

        async Task<(byte[] Payload, OwnedPolicyGroup Group)?> ReadTuningArgumentsAsync(Action? checkCutoff = null)
        {
            var readToken = ctx.RequestAborted;
            var payload = new byte[command.BodyLength];
            try
            {
                checkCutoff?.Invoke();
                await ctx.Request.Body.ReadExactlyAsync(payload, readToken).ConfigureAwait(false);
                checkCutoff?.Invoke();
                if (await ctx.Request.Body.ReadAsync(new byte[1], readToken).ConfigureAwait(false) != 0)
                    throw new IOException("Unexpected tuning payload.");
                checkCutoff?.Invoke();
            }
            catch (Exception error) when (!readToken.IsCancellationRequested && OperationHeadTransport.IsUnavailable(error))
            {
                checkCutoff?.Invoke();
                await InvalidTuningBodyAsync(ctx).ConfigureAwait(false);
                return null;
            }

            try
            {
                var group = await router.ResolveOwnedPolicyAsync(scope, scope.ExistingGroup, OwnedInferencePermission.Tune, false, readToken)
                    .ConfigureAwait(false);
                return (payload, group);
            }
            catch (RouterRequestException)
            {
                checkCutoff?.Invoke();
                await OwnedScopeError(ctx).ConfigureAwait(false);
                return null;
            }
        }

        async Task StartSampleAsync(HttpContext context, CancellationTokenSource expiry)
        {
            var sampleToken = context.RequestAborted;
            if (await ReadTuningArgumentsAsync(CheckCutoff).ConfigureAwait(false) is not { } sampleArguments) return;
            CheckCutoff();
            var claim = await tuning.ActAsync(router, journal, new(sampleArguments.Group, scope, PrivateDestinationCapability.Chat),
                command, sampleArguments.Payload, sampleToken).ConfigureAwait(false);
            CheckCutoff();
            if (ProtectedWriterTuning.ToAuthorizedSample(journal, command, sampleArguments.Payload, claim) is not { } sample)
            {
                if (claim.Original is { Ticket: { } ticket } existing && existing.Request == command.Original)
                    context.Response.Headers[ProtectedIngressProtocol.Ticket] = ticket;
                await TuningOriginalUnavailableAsync(context).ConfigureAwait(false);
                return;
            }
            context.Items[OwnedRequestKey] = new OwnedHttpRequest(scope, sampleArguments.Group.Group, sampleArguments.Group);
            ingressAdmission.Deadline = ingressCutoff;
            await HandleInference(context, router, clock, sampleArguments.Payload, sample, CheckCutoff).ConfigureAwait(false);

            void CheckCutoff()
            {
                sampleToken.ThrowIfCancellationRequested();
                if (clock.GetUtcNow() < ingressCutoff) return;
                // A late timer callback cannot turn a crossed cutoff into an upload, claim or reply.
                expiry.Cancel();
                sampleToken.ThrowIfCancellationRequested();
            }
        }
    }

    private static Task InvalidTuningBodyAsync(HttpContext context) =>
        WriteErrorAsync(context, 400, "invalid_request", "the tuning request could not be read");

    private static Task TuningOriginalUnavailableAsync(HttpContext context) =>
        WriteErrorAsync(context, 409, "tuning_original_unavailable", "the original tuning sample was not admitted");

    internal static string TuningDeadlineDigest(string backendDeadline, TimeSpan ingressDeadline, TuningAcquire acquire)
    {
        var host = acquire.Authority;
        var duration = acquire.ManagedOperationTimeoutMs ?? ManagedOperationDeadline.LegacyMilliseconds;
        var policy = FormattableString.Invariant(
            $"air-tuning-deadlines-v2\n{backendDeadline}\n{ingressDeadline.Ticks}\n{host.Domain}\n{host.Generation}\n{host.Manager:N}\n{host.Writer:N}\n{duration}");
        return TuningBrokerProtocol.Digest(Encoding.UTF8.GetBytes(policy)).ToLowerInvariant();
    }
}
