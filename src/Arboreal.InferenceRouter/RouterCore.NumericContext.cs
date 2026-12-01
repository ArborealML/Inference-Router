using System.Collections.Concurrent;
using System.Security.Cryptography;

namespace Arboreal.InferenceRouter;

// The queued request owns one model projection. Attempts are resident-specific
// and never supply evidence for another route, even when their windows match.
internal sealed class AutomaticMayaFit(byte[] body, ulong choices, int output)
{
    internal byte[] Body { get; } = body;
    internal ulong Choices { get; } = choices;
    internal int Output { get; } = output;
    internal string Digest { get; } = Convert.ToHexStringLower(SHA256.HashData(body));
    internal ConcurrentDictionary<EngineRuntime, Attempt> Attempts { get; } = new();

    internal sealed class Attempt(RouterCore.ConfigurationGeneration generation, EngineCapability capability)
    {
        internal RouterCore.ConfigurationGeneration Generation { get; } = generation;
        internal EngineCapability Capability { get; } = capability;
        internal volatile Result? Outcome;
    }

    internal sealed record Result(MayaFitEvidence? Evidence, string? Error);
}

public sealed partial class RouterCore
{
    // Auxiliary preparation is separately bounded and never spends inference capacity.
    private const int MaximumPendingFitReads = 8;
    private int _pendingFitReads;

    private bool SupportsNumericCandidate(EngineRuntime engine, string model, OwnedTicketPolicy? policy, bool automatic = false) =>
        _writerJournal is null && engine.ResponseTimeout is not null && engine.DirectChat is null &&
        engine.Definition.MayaContextFit is { } enrollment &&
        enrollment.Renderer == (automatic ? MayaContextFit.NativeRenderer : MayaContextFit.Renderer) &&
        enrollment.Model == model && (!automatic || enrollment.ContextReserve == 8 && !UsesExactAdmission(engine)) &&
        OwnedPrivatePolicy.IsPrivateLiteral(engine.Definition.Endpoint) && engine.Definition.Endpoint.AbsolutePath is "/v1" or "/v1/" &&
        _hostManager?.Owns(engine.Name) != true && (policy is null || _ownedPolicy?.AllowsMayaFit(policy, engine.Name) == true);

    internal bool HasAutomaticContextFit(ConfigurationGeneration generation, string engineName, string model,
        OwnedPolicyGroup? group, VerifiedInferenceScope? scope) =>
        (group is null ? !RequiresOwnedPolicy : !HasWorkstationPolicy && scope?.Permits(OwnedInferencePermission.Inference) == true) &&
        generation.Engines.TryGetValue(engineName, out var engine) &&
        SupportsNumericCandidate(engine, model,
            group is not null && scope is not null ? new OwnedTicketPolicy(group, scope, PrivateDestinationCapability.Chat) : null,
            automatic: true);

    private static MayaFitEvidence? ReadAutomaticFit(QueuedRequest request, EngineRuntime engine,
        EngineCapability capability, ConfigurationGeneration generation)
    {
        if (request.AutomaticFit is not { } automatic || !automatic.Attempts.TryGetValue(engine, out var attempt) ||
            !ReferenceEquals(attempt.Generation, generation) || !ReferenceEquals(attempt.Capability, capability)) return null;
        return attempt.Outcome?.Evidence is { } evidence && evidence.Required <= evidence.Window ? evidence : null;
    }

    private bool PrepareAutomaticFit(QueuedRequest request, ModelQueue queue, ConfigurationGeneration generation)
    {
        if (request.AutomaticFit is not { } frozen) return true;
        var model = request.Ticket.Model;
        var pending = false;
        var fitting = false;
        var measuredInsufficient = false;
        var unknown = false;
        var timedOut = false;
        var invalid = false;
        foreach (var engine in generation.Engines.Values)
        {
            if (!SupportsNumericCandidate(engine, model, request.Ticket.OwnedPolicy, automatic: true) ||
                !AllowsOwnedRoute(request.Ticket, engine) || !ReadTuningAdvice(request, engine).Allowed) continue;
            var capability = engine.Capability;
            var group = LocalGroup(engine.Name);
            if (!engine.IsMayaFitResident(model, capability) || group?.IsResident(engine.Name, model) == false) continue;

            if (frozen.Attempts.TryGetValue(engine, out var prior) &&
                ReferenceEquals(generation, prior.Generation) && ReferenceEquals(capability, prior.Capability))
            {
                var outcome = prior.Outcome;
                if (outcome is null) pending = true;
                else if (outcome.Evidence is { } proof)
                {
                    if (proof.Required <= proof.Window) fitting = true;
                    else measuredInsufficient = true;
                }
                else if (outcome.Error == "engine_timeout") timedOut = true;
                else if (outcome.Error == "invalid_context") invalid = true;
                else if (outcome.Error == "context_does_not_fit") measuredInsufficient = true;
                else unknown = true;
                continue;
            }
            LocalLifecycleGroup.Lease? lease;
            lock (_gate)
            {
                if (_serviceRestartCommitted || ConcurrencyFenced(engine) ||
                    Volatile.Read(ref _pendingFitReads) >= MaximumPendingFitReads || !engine.TryEnterMayaPlan())
                {
                    pending = true;
                    continue;
                }
                lease = group?.TryReserveResidentRead(request, engine);
                if (group is not null && lease is null)
                {
                    engine.ExitMayaPlan();
                    pending = true;
                    continue;
                }
                Interlocked.Increment(ref _pendingFitReads);
            }
            var attempt = new AutomaticMayaFit.Attempt(generation, capability);
            frozen.Attempts[engine] = attempt;
            pending = true;
            _ = Task.Run(() => ReadAutomaticFitAsync(request, engine, frozen, attempt, lease), CancellationToken.None);
        }
        if (fitting) return true;
        if (ReadQueueEnd(request) is not null)
            MaybeFailDeadline(request);
        else if (!pending && ReferenceEquals(generation, CurrentGeneration))
        {
            var error = measuredInsufficient && !unknown && !timedOut
                ? new RouterRequestException("context_does_not_fit", "No qualified warm resident fits the measured request.")
                : timedOut && !unknown ? new RouterRequestException("engine_timeout", "The native fit proof exceeded its engine budget.")
                : invalid && !unknown ? MayaContextFit.InvalidNative()
                : MayaContextFit.Unavailable();
            if (ClaimQueuedEnd(request.Ticket, error.Code) == QueueEndClaim.Removed)
                SettleQueueEnd(request.Ticket, error.Code, null, error.Message);
        }
        else
        {
            var evaluation = new DispatchEvaluation(request);
            evaluation.Routes = BuildEngineInfos(request, generation, null, evaluation, inspectionOnly: true);
            evaluation.RecordUnevaluated(evaluation.Routes);
            PublishDispatchWait(queue, request, new("context_fit_pending"), evaluation, generation);
        }
        return false;
    }

    private async Task ReadAutomaticFitAsync(QueuedRequest request, EngineRuntime engine, AutomaticMayaFit frozen,
        AutomaticMayaFit.Attempt attempt, LocalLifecycleGroup.Lease? lease)
    {
        var preparationEnded = request.Ticket.AutomaticPreparationEnded!.Task;
        var started = _clock.GetTimestamp();
        var engineBudget = engine.ResponseTimeout!.Value;
        var remaining = request.QueueTime - ReadQueueElapsed(request);
        if (request.Ticket.WriterDeadline is { } writer)
        {
            var writerRemaining = writer - _clock.GetUtcNow();
            if (writerRemaining < remaining) remaining = writerRemaining;
        }
        if (engineBudget < remaining) remaining = engineBudget;
        using var limit = new CancellationTokenSource(remaining <= TimeSpan.Zero ? TimeSpan.Zero : remaining, _clock);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(_shutdownToken, request.CallerToken, limit.Token);
        try
        {
            Recheck();
            var read = engine.ProveMayaFitAsync(request.Ticket.Model, request.ExplicitContextMinimum,
                frozen.Body, request.Ticket.OwnedPolicy, lease, Recheck, stop.Token, frozen, attempt.Capability);
            // Taking or settling the original ends speculative reads. Hold the
            // route's resources until its I/O has observed cancellation and settled.
            if (await Task.WhenAny(read, preparationEnded).ConfigureAwait(false) != read)
                await stop.CancelAsync().ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            var fit = await read.ConfigureAwait(false);
            Recheck();
            attempt.Outcome = new(fit, null);
        }
        catch (Exception error) when (error is RouterRequestException or OperationCanceledException)
        {
            attempt.Outcome = new(null, _clock.GetElapsedTime(started) >= engineBudget ? "engine_timeout" : (error as RouterRequestException)?.Code);
        }
        finally
        {
            lease?.Release();
            engine.ExitMayaPlan();
            Interlocked.Decrement(ref _pendingFitReads);
            SignalDispatch();
        }

        void Recheck()
        {
            if (preparationEnded.IsCompleted || request.Ticket.State != TicketState.Queued || ReadQueueEnd(request) is not null ||
                _clock.GetElapsedTime(started) >= engineBudget || !ReferenceEquals(attempt.Generation, CurrentGeneration) ||
                !SupportsNumericCandidate(engine, request.Ticket.Model, request.Ticket.OwnedPolicy, automatic: true) ||
                !AllowsOwnedRoute(request.Ticket, engine) || !ReadTuningAdvice(request, engine).Allowed)
                throw MayaContextFit.Unavailable();
            stop.Token.ThrowIfCancellationRequested();
        }
    }

    private bool AutomaticWriterDeadlineElapsed(QueuedRequest request) =>
        request.AutomaticFit is not null && request.Ticket.WriterDeadline <= _clock.GetUtcNow();

    private TimeSpan? AutomaticWriterBudget(QueuedRequest request) =>
        request.AutomaticFit is null ? null : request.Ticket.WriterDeadline - _clock.GetUtcNow();

    private bool AutomaticWriterDeadlineWins(QueuedRequest request, ResponseGate? gate) =>
        AutomaticWriterDeadlineElapsed(request) && (gate?.HasElapsed != true || gate.WriterDeadlineFirst);

    private static RouterRequestException ProtectedFitDeadline() =>
        new("deadline_exceeded", "the protected request deadline expired");

    private void RequireNumericCandidates(ConfigurationGeneration generation, string model, long floor, OwnedTicketPolicy? policy,
        LogicalModelIntent? logical, bool privateOnly)
    {
        var anyQualified = false;
        var anyUnknownWindow = false;
        foreach (var (engine, concrete) in ReadModelRoutes(generation, model, logical, privateOnly))
        {
            if (!SupportsNumericCandidate(engine, concrete, policy)) continue;
            anyQualified = true;
            var cap = engine.Capability;
            var window = cap.Serving.WindowFor(concrete);
            if (window == 0) anyUnknownWindow = true;
            if (window >= floor || generation.Settings.AutoSwitch && LocalGroup(engine.Name) is not null &&
                PrefixAwareScheduler.SmallestFittingProfile(engine.ProfilesForModel(concrete), floor) is not null)
                return;
        }
        if (!anyQualified || anyUnknownWindow) throw MayaContextFit.Unavailable();
        throw new RouterRequestException("context_does_not_fit", "The requested floor exceeds the eligible serving context.");
    }
}
