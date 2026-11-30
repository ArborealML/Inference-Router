namespace Arboreal.InferenceRouter;

public sealed partial class RouterCore
{
    internal const string ServiceDrainingCode = "service_draining";
    internal const string ServiceDrainingMessage = "AIR is draining for a restart. Retry shortly.";

    private bool _serviceDraining;
    private bool _serviceRestartCommitted;
    private int _serviceResponses;

    internal bool ServiceDraining => Volatile.Read(ref _serviceDraining);

    internal bool TryTrackServiceResponse()
    {
        lock (_gate)
        {
            if (_serviceDraining) return false;
            _serviceResponses++;
            return true;
        }
    }

    internal void ReleaseServiceResponse()
    {
        lock (_gate) _serviceResponses--;
        SignalDispatch();
    }

    internal bool TryBeginServiceDrain()
    {
        lock (_gate)
        {
            if (_closing || _serviceDraining) return false;
            Volatile.Write(ref _serviceDraining, true);
        }
        return true;
    }

    internal async Task WaitForServiceDrainAsync(CancellationToken ct)
    {
        while (true)
        {
            var revision = _dispatchWake.Revision;
            lock (_gate)
            {
                ct.ThrowIfCancellationRequested();
                if (ServiceDrainIdle()) return;
            }
            var wake = _dispatchWake.Arm();
            if (_dispatchWake.Revision == revision)
                await wake.WaitAsync(ct).ConfigureAwait(false);
        }
    }

    internal bool TryCommitServiceRestart(CancellationToken ct)
    {
        lock (_gate)
        {
            if (_closing || !_serviceDraining || _serviceRestartCommitted ||
                ct.IsCancellationRequested || !ServiceDrainIdle()) return false;
            _serviceRestartCommitted = true;
            return true;
        }
    }

    internal void EndServiceDrain()
    {
        lock (_gate)
        {
            if (_serviceRestartCommitted) return;
            Volatile.Write(ref _serviceDraining, false);
        }
        SignalDispatch();
    }

    // The router gate orders this check against queue insertion, queue take, admin
    // switch reservation and concurrency expansion. Late transports release independently.
    private bool ServiceDrainIdle() => _serviceResponses == 0 && _reloadHousekeeping is null &&
        Volatile.Read(ref _pendingFitReads) == 0 && IsReloadIdle(CurrentGeneration) &&
        !CurrentGeneration.Engines.Values.Any(static engine => engine.HasNamedUse || engine.HasMayaPlan);

    private void CheckServiceAdmission()
    {
        if (_closing) throw new RouterRequestException("cancelled", "router shutting down");
        if (_serviceDraining) throw new RouterRequestException(ServiceDrainingCode, ServiceDrainingMessage);
    }
}
