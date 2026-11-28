using System.Net;

namespace Arboreal.InferenceRouter.Lifecycle;

internal sealed class CatalogInitialLaunch(HostReservation reservation, HostEffectCheckpoint checkpoint,
    string checkpointLock, ISupervisedLaunchHead head, CheckedEnrolledStartup startup,
    Func<CancellationToken, ValueTask<CatalogInitialHostEvidence?>> readHost,
    Func<HostMutation, CancellationToken, ValueTask<CatalogInitialEffects?>> readEffects,
    Func<SupervisedLaunchCommand, string, ReadOnlyMemory<byte>, CancellationToken, ValueTask> submit,
    Func<CancellationToken, Task<bool>> catalogCurrent)
{
    private readonly HostReservationScope _scope = startup.Authority.Scope.Reservation;
    private readonly SupervisedLaunchJournal _journal = new(startup.Authority.Scope.Reservation, head);

    internal async Task<SupervisedLaunchSnapshot?> RunAsync(EnrolledPlanKey selected, CancellationToken ct)
    {
        if (startup.Configured.Catalog.Targets.SingleOrDefault(target => target.Key == selected) is not { } target ||
            reservation.Enrolled is not { } installed || installed.Record.Scope != _scope) return null;

        if (head.Read(_scope) is null)
        {
            var before = HostEffectCheckpoint.ReadInstalledCommitment(checkpointLock);
            if (checkpoint.State != HostEffectCheckpointState.Genesis || before.State != checkpoint.State ||
                installed.Record.Revision != 0 || !await catalogCurrent(ct).ConfigureAwait(false) ||
                await readHost(ct).ConfigureAwait(false) is not { Pristine: true, ExactInstance: null, Running: false,
                    Serving: null, Approval: { } approval } || !approval.Approves(startup, target)) return null;

            var plan = target.Plan;
            var operation = new HostMutation(1, Guid.NewGuid(), HostMutationKind.Launch, plan.Engine, plan.Model,
                plan.Tier, plan.Digest());
            ct.ThrowIfCancellationRequested();
            _journal.ProvisionCatalog(installed, new(approval, target.Intent, operation, before.Digest));
        }

        using var fence = _journal.EnterFence();
        for (var revision = 0; revision <= SupervisedLaunchJournal.LastRevision; revision++)
        {
            ct.ThrowIfCancellationRequested();
            if (_journal.Read() is not { Frame.CatalogInitial: { Genesis: { } genesis } state } snapshot ||
                genesis.Intent != target.Intent || !genesis.Approval.Approves(startup, target) ||
                !await catalogCurrent(ct).ConfigureAwait(false) || await readHost(ct).ConfigureAwait(false) is not { } host ||
                !genesis.Approval.Matches(host.Approval)) return null;

            if (snapshot.Head.Revision == SupervisedLaunchJournal.LastRevision)
                return Finish(snapshot, state, host) ? snapshot : null;

            if (await readEffects(genesis.Operation, ct).ConfigureAwait(false) is not { } effects) return null;
            if (snapshot.Head.Revision <= 2 && (!Empty(host) || effects.Create.Frame is not null || effects.Start.Frame is not null))
                return null;
            if (snapshot.Head.Revision > 0 && !MatchesDispatch(state)) return null;

            switch (snapshot.Head.Revision)
            {
                case 0:
                    if (!Prepare(snapshot.Frame.History.GenesisDigest, genesis) || reservation.Enrolled is not { } prepared)
                        return null;
                    var commitment = HostEffectCheckpoint.ReadInstalledCommitment(checkpointLock);
                    _journal.AdvanceCatalog(snapshot, state with { Dispatch = new(prepared.Digest, commitment.Digest) });
                    break;
                case 1:
                case 2:
                    _journal.AdvanceCatalog(snapshot, state);
                    break;
                case 3:
                    if (!await CreateAsync(snapshot, state, host, effects, ct).ConfigureAwait(false)) return null;
                    break;
                case 4:
                    if (!await StartAsync(snapshot, state, host, effects, ct).ConfigureAwait(false)) return null;
                    break;
                default:
                    return null;
            }
        }
        return null;
    }

    private bool Prepare(string reservationGenesis, CatalogInitialGenesis genesis)
    {
        if (reservation.Enrolled is not { } old || HostReservation.ReadEnrolled(_scope) != old) return false;
        if (old.Record.Revision == 0) reservation.InstallInitialDispatch(genesis.Operation, genesis.Intent.Plan, reservationGenesis);
        else if (old.Record is not { Revision: 1, State.Phase: HostMutationPhase.Dispatching } ||
            old.Record.Predecessor != reservationGenesis || old.Record.State.Pending != genesis.Operation)
            return false;

        var current = HostEffectCheckpoint.ReadInstalledCommitment(checkpointLock);
        if (current.State != checkpoint.State) return false;
        if (current.State == HostEffectCheckpointState.Genesis)
        {
            if (current.Digest != genesis.CheckpointDigest) return false;
            checkpoint.PrepareInitialLaunch(genesis.Intent.Plan, genesis.Operation);
        }
        else if (current.State.Transition != new HostCheckpointTransition(genesis.Intent.Plan, Launch: genesis.Operation))
            return false;

        if (checkpoint.State is { Phase: HostCheckpointPhase.LaunchPrepared, Revision: 1 })
            checkpoint.MarkLaunchDispatching(genesis.Operation);
        return checkpoint.State is { Phase: HostCheckpointPhase.LaunchDispatching, Revision: 2 };
    }

    private async Task<bool> CreateAsync(SupervisedLaunchSnapshot snapshot, CatalogInitialJournalState state,
        CatalogInitialHostEvidence host, CatalogInitialEffects effects, CancellationToken ct)
    {
        if (effects.Start.Frame is not null) return false;
        var genesis = state.Genesis;
        var bytes = Convert.FromBase64String(genesis.Intent.CreateBytes);
        var path = $"/{genesis.Command.ApiVersion}/containers/create";
        if (effects.Create.Frame is null)
        {
            if (!Empty(host)) return false;
            await submit(genesis.Command, path, bytes, ct).ConfigureAwait(false);
            if (await readEffects(genesis.Operation, ct).ConfigureAwait(false) is not { Start.Frame: null } observed ||
                await readHost(ct).ConfigureAwait(false) is not { } installed || !genesis.Approval.Matches(installed.Approval)) return false;
            (effects, host) = (observed, installed);
        }

        if (host is not { ExactInstance: { } instance, Running: false, Serving: null } ||
            !Accepted(effects.Create.Frame, genesis.Command, SuccessorDaemonIngressKind.Create, 3, snapshot.Head.Digest,
                path, null, instance, bytes, HttpStatusCode.Created)) return false;

        ct.ThrowIfCancellationRequested();
        _journal.AdvanceCatalog(snapshot, state with { CreateIssueDigest = snapshot.Head.Digest },
            new(genesis.Command, instance, genesis.Intent.CreateDigest));
        return true;
    }

    private async Task<bool> StartAsync(SupervisedLaunchSnapshot snapshot, CatalogInitialJournalState state,
        CatalogInitialHostEvidence host, CatalogInitialEffects effects, CancellationToken ct)
    {
        var genesis = state.Genesis;
        if (snapshot.Frame.StartIssue is not { } issue || host.ExactInstance != issue.InstanceId ||
            !Accepted(effects.Create.Frame, genesis.Command, SuccessorDaemonIngressKind.Create, 3, state.CreateIssueDigest!,
                $"/{genesis.Command.ApiVersion}/containers/create", null, issue.InstanceId,
                Convert.FromBase64String(genesis.Intent.CreateBytes), HttpStatusCode.Created)) return false;

        var path = $"/{genesis.Command.ApiVersion}/containers/{issue.InstanceId}/start";
        if (effects.Start.Frame is null)
        {
            if (host.Running) return false;
            await submit(genesis.Command, path, default, ct).ConfigureAwait(false);
            if (await readEffects(genesis.Operation, ct).ConfigureAwait(false) is not { } observed ||
                await readHost(ct).ConfigureAwait(false) is not { } installed || !genesis.Approval.Matches(installed.Approval)) return false;
            (effects, host) = (observed, installed);
        }

        if (!host.Running || host.ExactInstance != issue.InstanceId ||
            !(Accepted(effects.Start.Frame, genesis.Command, SuccessorDaemonIngressKind.Start, 4, snapshot.Head.Digest,
                  path, issue.InstanceId, issue.InstanceId, default, HttpStatusCode.NoContent) ||
              Accepted(effects.Start.Frame, genesis.Command, SuccessorDaemonIngressKind.Start, 4, snapshot.Head.Digest,
                  path, issue.InstanceId, issue.InstanceId, default, HttpStatusCode.NotModified))) return false;

        ct.ThrowIfCancellationRequested();
        _journal.AdvanceCatalog(snapshot, state with { AppliedInstance = issue.InstanceId });
        return true;
    }

    private bool Finish(SupervisedLaunchSnapshot snapshot, CatalogInitialJournalState state, CatalogInitialHostEvidence host)
    {
        var genesis = state.Genesis;
        if (snapshot.Frame.InitialReceipt(genesis.Approval.Head) is not { } receipt ||
            !host.Running || host.ExactInstance != receipt.InstanceId || reservation.Enrolled is not { } installed ||
            HostReservation.ReadEnrolled(_scope) != installed || state.Dispatch is not { } dispatch) return false;

        var resident = new HostCheckpointLaunchEffect(receipt.Operation, receipt.Intent.Plan, receipt.InstanceId);
        var committed = HostEffectCheckpoint.ReadInstalledCommitment(checkpointLock);
        if (checkpoint.State != committed.State) return false;
        if (installed.Record.State.Phase == HostMutationPhase.Dispatching)
        {
            if (!dispatch.Matches(installed, committed, genesis)) return false;
            reservation.RecordAppliedLaunch(receipt.Operation, receipt.InstanceId);
        }
        else if (installed.Record is not { Revision: 2, State.Phase: HostMutationPhase.LaunchApplied } ||
            installed.Record.Predecessor != dispatch.ReservationDigest || installed.Record.State.Pending != receipt.Operation ||
            installed.Record.State.LaunchedContainerId != receipt.InstanceId) return false;

        if (committed.State.Phase == HostCheckpointPhase.LaunchDispatching && committed.Digest == dispatch.CheckpointDigest)
            checkpoint.RecordAppliedLaunch(new(receipt.Operation, HostMutationStatus.Applied, receipt.InstanceId), resident);

        return checkpoint.State is { Phase: HostCheckpointPhase.Resident, Revision: 3 } applied && applied.AppliedLaunch == resident;
    }

    private bool MatchesDispatch(CatalogInitialJournalState state) => reservation.Enrolled is { } installed &&
        HostReservation.ReadEnrolled(_scope) == installed && state.Dispatch?.Matches(installed,
            HostEffectCheckpoint.ReadInstalledCommitment(checkpointLock), state.Genesis) == true;

    private static bool Empty(CatalogInitialHostEvidence host) =>
        host is { ExactInstance: null, Running: false, Serving: null };

    internal static async Task<CatalogInitialHostEvidence?> WaitForServingAsync(ReadinessDeadline deadline,
        CatalogInitialGenesis genesis, string instance, Func<CancellationToken, ValueTask<CatalogInitialHostEvidence?>> read,
        Func<CancellationToken, Task<bool>> isCurrent)
    {
        var step = await deadline.ObserveAsync(PollAsync).ConfigureAwait(false);
        return step.Outcome == ReadinessStepOutcome.Completed ? step.Observation : null;

        bool WithinDeadline(CancellationToken token) =>
            !token.IsCancellationRequested && deadline.OutcomeForSettlement == ReadinessStepOutcome.Completed;

        async Task<CatalogInitialHostEvidence?> PollAsync(CancellationToken token)
        {
            while (WithinDeadline(token) && await isCurrent(token).ConfigureAwait(false) && WithinDeadline(token))
            {
                var host = await read(token).ConfigureAwait(false);
                if (host is not null)
                {
                    if (host.Pristine || !host.Running || host.ExactInstance != instance || !genesis.Approval.Matches(host.Approval))
                        return null;
                    if (host.Serving is not null)
                        return WithinDeadline(token) && await isCurrent(token).ConfigureAwait(false) ? host : null;
                }
                if (await deadline.DelayAsync(TimeSpan.FromMilliseconds(75)).ConfigureAwait(false) != ReadinessStepOutcome.Completed)
                    return null;
            }
            return null;
        }
    }

    private static bool Accepted(SuccessorDaemonAuditFrame? frame, SupervisedLaunchCommand command,
        SuccessorDaemonIngressKind kind, long revision, string digest, string path, string? requestInstance,
        string instance, ReadOnlyMemory<byte> body, HttpStatusCode accepted) =>
        frame is { Intent: { } intent } && frame.Status == accepted && frame.InstanceId == instance &&
        intent.Command == command && intent.Kind == kind && intent.HeadRevision == revision && intent.HeadDigest == digest &&
        intent.RequestTarget == path && intent.InstanceId == requestInstance && intent.Body.Span.SequenceEqual(body.Span);
}
