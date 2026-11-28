using Arboreal.InferenceRouter.Lifecycle;

namespace Arboreal.InferenceRouter;

public sealed partial class RouterCore
{
    internal VerifiedDispatchResident? ReadTuningResident(VerifiedDispatchTarget target, OwnedTicketPolicy policy)
    {
        var engine = CurrentGeneration.Engines.GetValueOrDefault(target.Engine);
        if (engine is null || !AllowsOwnedRoute(policy, engine) || _hostManager?.OwnsRemote(engine.Name) != true ||
            _admission?.ReadManagedResident(engine.Name) is not { } resident || resident.Target != target ||
            resident.TotalSlots != 1)
            return null;
        return resident;
    }

    internal bool TryFenceTuning(TuningAcquire acquire, OwnedTicketPolicy policy)
    {
        if (_admission is not { } admission) return false;
        lock (admission.Gate)
        lock (_gate)
        {
            if (_closing || !_ownedPolicy!.IsCurrent(policy)) return false;
            var domain = CurrentGeneration.Engines.Values.Where(engine =>
                _hostManager?.RemoteAuthority(engine.Name) == acquire.Authority).ToArray();
            if (_queues.Values.Any(queue => queue.CaptureRound().Requests.Any(request => !request.Ticket.IsTerminal &&
                    request.Request.Tuning is null && domain.Any(engine =>
                        engine.CanServeModel(request.Ticket.Model) && AllowsOwnedRoute(request.Ticket, engine))))) return false;
            return admission.TryFenceTuning(acquire, recovering: false);
        }
    }

    internal bool RestoreTuningFence(TuningAcquire acquire) => _admission?.TryFenceTuning(acquire, recovering: true) == true;

    internal void EndTuningFence(TuningAcquire acquire, bool released) => _admission?.EndTuningFence(acquire, released);
}
