namespace Arboreal.InferenceRouter;

public sealed partial class RouterCore
{
    private readonly Dictionary<LocalLifecycleGroup, Task> _concurrencyStartup = [];

    private void BeginConcurrencyRestartDiscovery()
    {
        if (_concurrency is not { } store) return;
        var saved = store.ConsumeIdleResidents();
        lock (_gate)
        {
            if (_closing) return;
            foreach (var receipt in saved)
            {
                if (receipt is null || store.Desired(receipt.Scope) is null ||
                    CurrentGeneration.Engines.GetValueOrDefault(receipt.Scope.Engine) is not { } engine ||
                    LocalGroup(engine.Name) is not { } group || _concurrencyStartup.ContainsKey(group)) continue;

                group.SetConcurrencyDrain(true);
                _engineAdminUses++;
                _concurrencyStartup.Add(group, RequalifyConcurrencyAsync(group, engine, receipt));
            }
        }
    }

    private async Task RequalifyConcurrencyAsync(LocalLifecycleGroup group, EngineRuntime engine, ConcurrencyIdleResident receipt)
    {
        // Publication and the group admission fence are visible before any observations start.
        await Task.Yield();
        var ready = false;
        try
        {
            ready = await engine.RequalifyIdleConcurrencyResidentAsync(receipt, group, _shutdownToken).ConfigureAwait(false);
        }
        catch (Exception error) when (OwnedPrivatePolicy.IsRecoverableAuthorityFailure(error))
        {
            // Failure leaves the request-owned discovery and recovery paths available.
        }
        finally
        {
            lock (_gate)
            {
                _concurrencyStartup.Remove(group);
                _engineAdminUses--;
                group.SetConcurrencyDrain(false);
                if (!_closing && ready && engine.Capability.NativeWatch is { Health: NativeLaunchHealth.Eligible } watch &&
                    watch.Launch == receipt.Launch && watch.Baseline == receipt.Baseline)
                {
                    group.PublishIdleResidency(engine, receipt.Scope.Model);
                    RefreshConcurrencyExpansion(engine);
                }
            }
            SignalDispatch();
        }
    }

    // Called after the router closes admission. A transport or group use still retiring excludes the group.
    private ConcurrencyIdleResident[] CaptureCleanConcurrencyResidents(ConfigurationGeneration generation)
    {
        if (_concurrency is not { HasTargets: true } store || _engineAdminUses != 0) return [];
        List<ConcurrencyIdleResident> idle = [];
        foreach (var engine in generation.Engines.Values)
        {
            var cap = engine.Capability;
            if (engine.Inflight != 0 || engine.InferenceUses != 0 || engine.HasNamedUse || engine.HasMayaPlan ||
                engine.ReadConcurrencyScope(cap) is not { } scope || store.Desired(scope) is null ||
                engine.NeedsConcurrencyRetirementProof(cap, scope.Model) ||
                LocalGroup(engine.Name) is not { IsIdle: true } group || !group.IsResident(engine.Name, scope.Model) ||
                cap.NativeWatch is not { Health: NativeLaunchHealth.Eligible, Baseline: { } stamp } watch ||
                watch.Launch.Model != scope.Model) continue;

            idle.Add(new(scope, watch.Launch, stamp, watch.ServingProcess));
        }
        return [.. idle];
    }
}
