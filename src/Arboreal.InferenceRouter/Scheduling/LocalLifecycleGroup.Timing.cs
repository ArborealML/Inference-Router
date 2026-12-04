using Arboreal.InferenceRouter.Lifecycle;

namespace Arboreal.InferenceRouter;

internal sealed partial class LocalLifecycleGroup
{
    private GroupTiming? _drainTiming;

    private GroupTiming? StartTiming(QueuedRequest request, EngineRuntime engine, string model, ServingProfile? profile)
    {
        if (_timing is null || request.Ticket.OwnedPolicy is not null || request.Request.Tuning is not null) return null;
        PhysicalTimingRoute? source = null;
        if (_resident is { } resident)
        {
            var current = _engines[resident.Engine];
            var observation = current.ReadDispatchObservation();
            source = new PhysicalTimingRoute(Name, resident.Engine, resident.Model,
                observation.Capability.SwitchProof?.Target.EffectiveProfile ?? current.ActiveProfile).WithCapacity(observation);
        }
        return new(_timing, _timingClock, source, new(Name, engine.Name, model, profile?.Name ?? engine.DefaultServingTier(model)));
    }

    private static void RecordRetiredDrain(GroupTiming? observation) =>
        observation?.Finish(PhysicalTimingOutcome.Cancelled, proof: null);

    internal sealed class GroupTiming(PhysicalTimingHistory history, TimeProvider clock,
        PhysicalTimingRoute? source, PhysicalTimingRoute target)
    {
        private readonly Guid _id = Guid.NewGuid();
        private readonly long _startedAt = clock.GetTimestamp();
        private readonly string _compatibility = history.Compatibility;
        private long? _drainStart;
        private long? _activatedAt;
        private PhysicalTimingPhase? _drain;
        private long? _teardownStart;
        private PhysicalTimingPhase? _teardown;
        private int _siblingStops;
        private int _releasedUses;
        private int _releasedProbeUses;
        private SwitchAttemptRecord? _attempt;
        private int _finished;

        internal void StartDrain() => _drainStart = _startedAt;
        internal void BeginActivation() => _activatedAt ??= _drainStart is null ? _startedAt : clock.GetTimestamp();
        internal void ObserveDrainRelease(bool probe, bool last)
        {
            if (probe) _releasedProbeUses++;
            else _releasedUses++;
            if (last && _drainStart is { } start) _drain = new(clock.GetElapsedTime(start), PhysicalTimingOutcome.Complete);
        }

        internal void StartTeardown() => _teardownStart ??= clock.GetTimestamp();

        internal void ObserveSiblingStops(LifecycleResult result)
        {
            if (!result.NativeStops.IsDefaultOrEmpty)
                _siblingStops += result.NativeStops.Where(static stop => stop.Stop == NativeStopDisposition.Stopped)
                    .Select(static stop => stop.Peer.Id).Distinct(StringComparer.Ordinal).Count();
            if (!result.Succeeded) EndTeardown(PhysicalTimingOutcome.Failed);
        }

        internal void EndTeardown(PhysicalTimingOutcome outcome)
        {
            if (_teardownStart is { } start && _teardown is null) _teardown = new(clock.GetElapsedTime(start), outcome);
        }

        internal void ObserveAttempt(SwitchAttemptRecord attempt) => Volatile.Write(ref _attempt, attempt);

        internal void Finish(PhysicalTimingOutcome outcome, SwitchServingProof? proof, EngineRuntime.DispatchObservation? observation = null)
        {
            if (Interlocked.Exchange(ref _finished, 1) != 0) return;
            if (_drain is null && _drainStart is { } start)
                _drain = new(clock.GetElapsedTime(start), PhysicalTimingOutcome.Incomplete);
            EndTeardown(PhysicalTimingOutcome.Incomplete);
            var attempt = Volatile.Read(ref _attempt);
            var verifiedFresh = proof is not null && attempt is { NativeLaunch: not null, Outcome: SwitchAttemptOutcome.Ready } &&
                attempt.Target.ObservationClass == SwitchObservationClass.FreshContainer;
            var route = attempt is null ? target : target with { Profile = attempt.Target.EffectiveProfile };
            var launch = SwitchAttemptHistory.ObserveLaunchReady(attempt, clock);
            if (observation is { } serving && ReferenceEquals(serving.Capability.SwitchProof, proof)) route = route.WithCapacity(serving);
            var endedAt = outcome == PhysicalTimingOutcome.Complete && attempt is { Outcome: SwitchAttemptOutcome.Ready }
                ? attempt.EndedAt : clock.GetTimestamp();
            var total = new PhysicalTimingPhase(clock.GetElapsedTime(_startedAt, endedAt), outcome);
            PhysicalTimingPhase? activation = _activatedAt is { } activate
                ? new(clock.GetElapsedTime(activate, endedAt), outcome) : null;
            history.AddTransition(new(_id, source, route, clock.GetUtcNow(), outcome, _drain, _teardown,
                _siblingStops, launch, verifiedFresh, _releasedUses, _releasedProbeUses, proof?.Version, total, activation), proof?.Attempt, outcome == PhysicalTimingOutcome.Complete ? attempt?.EndedAt : null,
                _compatibility);
        }
    }
}
