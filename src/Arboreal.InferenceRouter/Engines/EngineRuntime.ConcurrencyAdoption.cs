using Arboreal.InferenceRouter.Lifecycle;

namespace Arboreal.InferenceRouter;

public sealed partial class EngineRuntime
{
    internal async Task<bool> RequalifyIdleConcurrencyResidentAsync(ConcurrencyIdleResident idle, LocalLifecycleGroup group,
        CancellationToken stop)
    {
        if (_lifecycle?.NativeProvider is not { } native ||
            idle.Scope.Host != ConcurrencyHost || idle.Scope.Engine != Name || idle.Scope.Model != idle.Launch.Model ||
            GetProfile(idle.Scope.Model, idle.Launch.Profile) is not { } profile || profile.Name != idle.Launch.Profile ||
            UsesVllmArgv != idle.Process.HasValue) return false;

        var expected = Capability;
        if (expected.NativeWatch is not null || expected.SwitchingToward is not null) return false;
        using var deadline = ReadinessDeadline.Start(_clock, Shorter(native.ObservationTimeout, TimeSpan.FromSeconds(10)), stop);
        if (!await EnterNativeGateAsync(native, deadline.Remaining, _clock, stop).ConfigureAwait(false)) return false;

        ServingCapacity serving;
        try
        {
            var peers = await deadline.ObserveAsync(token => native.ReadOwnedLocalPeersUnderGateAsync(token).AsTask()).ConfigureAwait(false);
            if (peers.Outcome != ReadinessStepOutcome.Completed || peers.Observation is not { } ownedPeers ||
                ownedPeers.Any(static peer => peer.QueryFailed || !peer.OwnedByUs) ||
                ownedPeers.Where(static peer => peer.ContainerState is not ("exited" or "created")).ToArray()
                    is not [var incumbent] || incumbent.ContainerState != "running" || !idle.Launch.Matches(incumbent)) return false;

            var target = LocalTarget(idle.Scope.Model, profile);
            var inspection = await deadline.ObserveAsync(token => native.InspectResidentAsync(target, incumbent, token).AsTask())
                .ConfigureAwait(false);
            if (inspection.Outcome != ReadinessStepOutcome.Completed ||
                inspection.Observation is not { SettingsMatch: true } observed ||
                observed.Launch != idle.Launch || observed.Baseline.Stamp != idle.Baseline) return false;

            var models = await deadline.ObserveAsync(ReadManagedModelsAsync).ConfigureAwait(false);
            if (models.Outcome != ReadinessStepOutcome.Completed || models.Observation is not { } roster) return false;

            var watch = new NativeLaunchWatch(default, idle.Launch, idle.Baseline, NativeLaunchHealth.Eligible, idle.Process);
            if (idle.Process is { } process)
            {
                var before = await native.ObserveVllmAsync(idle.Launch, idle.Baseline, deadline).ConfigureAwait(false);
                if (before.Outcome != ReadinessStepOutcome.Completed || before.Observation.Evidence?.Process != process) return false;
                var round = await VerifyManagedProfileAsync(before.Observation, roster, profile, watch, native, deadline)
                    .ConfigureAwait(false);
                if (round.Capacity is not { } measured) return false;
                serving = measured;
            }
            else
            {
                var health = await deadline.ObserveAsync(ReadManagedHealthAsync).ConfigureAwait(false);
                if (health.Outcome != ReadinessStepOutcome.Completed ||
                    health.Observation is not { Answered: true, Satisfied: true } gauge) return false;
                serving = BindServing(roster, gauge);
            }

            if (!serving.MatchesExactly(idle.Scope.Model, profile)) return false;
            var groupEmpty = await deadline.ObserveAsync(token => group.OtherEnginesVacantAsync(this, target, token).AsTask())
                .ConfigureAwait(false);
            if (groupEmpty.Outcome != ReadinessStepOutcome.Completed || !groupEmpty.Observation) return false;
            var confirmedPeers = await deadline.ObserveAsync(token => native.ReadOwnedLocalPeersUnderGateAsync(token).AsTask())
                .ConfigureAwait(false);
            if (confirmedPeers.Outcome != ReadinessStepOutcome.Completed || confirmedPeers.Observation is not { } confirmedInventory ||
                !DockerLifecycleProvider.SameLocalInventory(ownedPeers, confirmedInventory)) return false;
            var confirmed = await native.ObserveContainerAsync(idle.Launch, deadline).ConfigureAwait(false);
            if (confirmed.Outcome != ReadinessStepOutcome.Completed || confirmed.Observation != observed.Baseline ||
                !native.CanRestoreIncumbentUnderGate(idle.Launch.ContainerId)) return false;

            lock (_transitionGate)
            {
                if (_stopped || _retiring || !ReferenceEquals(expected, Capability) ||
                    deadline.OutcomeForSettlement != ReadinessStepOutcome.Completed) return false;
                var next = WithModelsObservation(expected, roster, serving);
                watch = watch with { Attempt = new(_runtimeEpoch, ++_switchSequence) };
                Volatile.Write(ref _cap, next with { NativeWatch = watch, Version = expected.Version + 1 });
            }
        }
        finally { native.ExitOperation(); }

        NotifyServingChange(expected.Serving, serving);
        return true;
    }
}
