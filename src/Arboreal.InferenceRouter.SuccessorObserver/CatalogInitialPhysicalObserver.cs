using Arboreal.InferenceRouter.Lifecycle;

namespace Arboreal.InferenceRouter.SuccessorObserver;

internal sealed class CatalogInitialPhysicalObserver(EnrolledSuccessorScope scope, string checkpointLock,
    DockerLifecycleProvider.SuccessorCensus daemon, OperationHeadClient head, OperationHeadServingBrokerAnchor broker,
    CommissionedPartitionKernelGuard kernel, CommissionedServingRegistration registration, CatalogAuthorityPeer catalogHead,
    Func<CommissionedPartitionPolicyRead> readPolicy, Func<CatalogInitialApproval> readApproval)
{
    private readonly SupervisedLaunchJournal _journal = new(scope.Reservation, head);

    internal async ValueTask<CatalogInitialHostEvidence?> ReadAsync(CancellationToken ct)
    {
        try { return await ReadCurrentAsync(ct).ConfigureAwait(false); }
        catch (Exception error) when (OperationHeadTransport.IsUnavailable(error) || error is HttpRequestException)
        {
            ct.ThrowIfCancellationRequested();
            return null;
        }
    }

    private async ValueTask<CatalogInitialHostEvidence?> ReadCurrentAsync(CancellationToken ct)
    {
        var approval = readApproval();
        var policyRead = readPolicy();
        var checkpoint = HostEffectCheckpoint.ReadInstalledCommitment(checkpointLock);
        var operationHead = head.Read(scope.Reservation);
        if (!MatchesPolicy(approval, policyRead) || !await IsCatalogCurrentAsync(approval.Scope, ct).ConfigureAwait(false) ||
            !broker.IsPristine(approval.Digest()) ||
            scope.Commission.Approvals.SingleOrDefault(entry => entry.Plan.Key == approval.Selected) is not { } recipe ||
            recipe.Launch.Image != approval.Image || recipe.Launch.ApiVersion != approval.ApiVersion ||
            !approval.ApprovesIntent(recipe.Launch.Intent) || !CatalogInitialDevices.Matches(approval.Devices, ct)) return null;

        var plan = recipe.Launch.Intent.Plan;
        HostMutation? operation = null;
        if (operationHead is not null)
        {
            if (_journal.Read() is not { Frame.CatalogInitial.Genesis: { } genesis } snapshot ||
                snapshot.Head != operationHead || !approval.Matches(genesis.Approval) || genesis.Intent != recipe.Launch.Intent)
                return null;
            operation = genesis.Operation;
        }

        if (!await daemon.HasImageAsync(approval.Image, ct).ConfigureAwait(false) ||
            await daemon.ReadHeldCandidateAsync(scope.Commission.Head.RouterId, operationHead?.Revision >= 3 ? plan.Engine : null, ct)
                .ConfigureAwait(false) is not { } candidate) return null;

        HostCheckpointLaunchEffect? resident = null;
        var residentCgroup = string.Empty;
        HeldServingGeneration? serving = null;
        if (candidate.InstanceId is { } instance)
        {
            if (operation is null || !plan.Matches(operation, 1) ||
                (checkpoint.State.Transition?.Launch ?? checkpoint.State.AppliedLaunch?.Operation) != operation ||
                !await daemon.MatchesFirstCreateAsync(instance, approval.Image, recipe.Launch.Intent, ct).ConfigureAwait(false))
                return null;
            resident = new(operation, plan, instance);
            if (candidate.Running &&
                (await daemon.ReadRunningInitPidAsync(scope.Commission.Head.RouterId, resident, approval.Image, ct)
                    .ConfigureAwait(false) is not { } init || !CommissionedServingRegistration.ReadLifetime(init, out var lifetime) ||
                 !kernel.TryGetMemberCgroup(lifetime, out residentCgroup))) return null;

            if (checkpoint.State is { Phase: HostCheckpointPhase.Resident, AppliedLaunch: { } applied })
            {
                if (applied != resident || operationHead?.Revision != SupervisedLaunchJournal.LastRevision || !candidate.Running)
                    return null;
                serving = await registration.CaptureBindingAsync(policyRead, checkpoint, resident, approval.Image,
                    routeGeneration: 1, journalDigest: null, expectedRoute: null, ct).ConfigureAwait(false);
                if (serving is not null && !kernel.IsServingCurrent(serving)) return null;
            }
        }
        else if (checkpoint.State.Phase == HostCheckpointPhase.Resident) return null;

        if (!CatalogInitialDevices.HoldsNoForeignDescriptors(approval.Devices, BelongsToResident, ct) ||
            !await daemon.CorroborateAsync(scope.Commission.Head.RouterId, resident, candidate.Running,
                resident is null ? null : approval.Image, stopped: null, ct).ConfigureAwait(false) ||
            !CatalogInitialDevices.Matches(approval.Devices, ct) || !MatchesPolicy(approval, readPolicy()) ||
            policyRead.Digest != readPolicy().Digest || !approval.Matches(readApproval()) ||
            !await IsCatalogCurrentAsync(approval.Scope, ct).ConfigureAwait(false) ||
            !broker.IsPristine(approval.Digest()) || head.Read(scope.Reservation) != operationHead ||
            HostEffectCheckpoint.ReadInstalledCommitment(checkpointLock) != checkpoint) return null;

        var pristine = operationHead is null && checkpoint.State == HostEffectCheckpointState.Genesis &&
            HostReservation.ReadEnrolled(scope.Reservation).Record.Revision == 0;
        return new(approval, pristine, candidate.InstanceId, candidate.Running, serving);

        bool BelongsToResident(int pid) => residentCgroup.Length > 0 &&
            CommissionedServingRegistration.ReadLifetime(pid, out var lifetime) &&
            kernel.TryGetMemberCgroup(lifetime, out var group) && group == residentCgroup;
    }

    private async Task<bool> IsCatalogCurrentAsync(CatalogAuthorityScope catalogScope, CancellationToken ct)
    {
        var clock = TimeProvider.System;
        var budget = new CommissionReadBudget(clock, clock.GetTimestamp(), CatalogAuthorityV2.Timeout);
        var installed = await CatalogAuthorityExchange.ReadAsync(catalogHead, catalogScope, CatalogAuthorityV2.ReadTopology,
            CatalogAuthorityV2.TopologyVersion, budget, ct).ConfigureAwait(false);
        return installed is not null && installed.Matches(new(catalogScope, scope.Commission));
    }

    private bool MatchesPolicy(CatalogInitialApproval approval, CommissionedPartitionPolicyRead current) =>
        approval.IsValid() && approval.Scope.Reservation == scope.Reservation && approval.Head == scope.Commission.Head &&
        approval.CoversCatalog(scope.Commission) &&
        current.Policy.Scope == scope.Reservation && current.Policy.Head == approval.Head &&
        current.Policy.OwnerGeneration == approval.OwnerGeneration && current.Policy.CoverageGeneration == approval.CoverageGeneration &&
        current.Policy.IngressGeneration == approval.IngressGeneration && current.Policy.Kernel.BootId == approval.BootId &&
        SupervisedLaunchCommission.SameDevices(scope.Commission.Devices, current.Policy.Devices) &&
        kernel.IsCurrent(current.Policy);
}
