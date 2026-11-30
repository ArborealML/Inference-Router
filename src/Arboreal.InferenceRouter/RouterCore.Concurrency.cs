using Arboreal.InferenceRouter.Lifecycle;

namespace Arboreal.InferenceRouter;

public sealed partial class RouterCore
{
    internal enum ConcurrencyStatus { Ready, Ambiguous, Unavailable, IdleUnverified, Stale, Closing, StorageFailed }
    internal readonly record struct ConcurrencyResult(ConcurrencyStatus Status, AdmissionConcurrencySnapshot? Snapshot = null,
        string? Tag = null);

    private readonly AdmissionConcurrency? _concurrency;
    private readonly object _concurrencyEdits = new();
    private readonly Dictionary<AdmissionConcurrencyScope, long> _concurrencyRevisions = [];

    private string? ResolveConcurrencyHost(EngineDefinition definition)
    {
        if (_concurrency is null) return null;
        if (_hostManager?.ReadExecutionHost(definition.Name) is { } enrollment)
            return enrollment.Id;
        if (_hostManager?.ProvesLocalExecution(definition.Name) == true ||
            definition.ResolveLifecycleOwner() == EngineLifecycleOwner.Router && definition.Endpoint.IsLoopback &&
            definition.Docker is { } docker && DockerLifecycleProvider.TryParseUnixSocket(docker.Socket, out _))
            return definition.Inventory is { Kind: "machine" } hint ? hint.Id : "router";
        return null;
    }

    internal ConcurrencyResult ReadConcurrency(string? host, string? engineName)
    {
        lock (_gate)
        {
            if (_closing) return new(ConcurrencyStatus.Closing);
            var generation = CurrentGeneration;
            var observations = generation.Engines.Values.Where(engine =>
                engine.ConcurrencyHost is { } known && (host is null || host == known) &&
                (engineName is null || engineName == engine.Name)).Select(static engine => (Engine: engine, Cap: engine.Capability)).ToArray();
            ConcurrencyResult result = new(ConcurrencyStatus.Unavailable);
            foreach (var (engine, cap) in observations)
            {
                if (ReadOperatorConcurrencyScope(engine, cap) is not { } scope) continue;
                if (result.Snapshot is not null)
                {
                    result = new(ConcurrencyStatus.Ambiguous);
                    break;
                }
                result = ReadConcurrency(engine, cap, scope, generation.Number);
            }
            if (result.Status == ConcurrencyStatus.Unavailable && _concurrency is { } store &&
                observations.Any(observation => observation.Cap.NativeWatch is null && LocalGroup(observation.Engine.Name) is not null &&
                    store.HasTargetForEngine(observation.Engine.ConcurrencyHost!, observation.Engine.Name)))
                result = new(ConcurrencyStatus.IdleUnverified);
            return observations.All(static observation => ReferenceEquals(observation.Cap, observation.Engine.Capability))
                ? result : new(ConcurrencyStatus.Stale);
        }
    }

    internal ConcurrencyResult ChangeConcurrency(string host, string engineName, string tag, int? desired, CancellationToken caller)
    {
        if (_concurrency is not { } store) return new(ConcurrencyStatus.Unavailable);
        lock (_concurrencyEdits)
        {
            caller.ThrowIfCancellationRequested();
            AdmissionConcurrencyScope scope;
            lock (_gate)
            {
                if (_closing || _serviceDraining) return new(ConcurrencyStatus.Closing);
                var generation = CurrentGeneration;
                if (generation.Engines.GetValueOrDefault(engineName) is not { } engine ||
                    !TryReadConcurrencyScope(generation, engine, host, engineName, tag, out var cap, out scope))
                    return new(ConcurrencyStatus.Stale);
                if (store.Desired(scope) == desired) return ReadConcurrency(engine, cap, scope, generation.Number);
            }

            try
            {
                using var edit = store.Stage(scope, desired);
                ConcurrencyResult result;
                lock (_gate)
                {
                    if (_closing || _serviceDraining) return new(ConcurrencyStatus.Closing);
                    var generation = CurrentGeneration;
                    if (generation.Engines.GetValueOrDefault(engineName) is not { } engine)
                        return new(ConcurrencyStatus.Stale);
                    lock (engine.ReloadTransitionGate)
                    {
                        caller.ThrowIfCancellationRequested();
                        if (!TryReadConcurrencyScope(generation, engine, host, engineName, tag, out var cap, out var current) ||
                            current != scope) return new(ConcurrencyStatus.Stale);
                        store.Commit(edit);
                        _concurrencyRevisions[scope] = _concurrencyRevisions.GetValueOrDefault(scope) + 1;
                        _failedExpansions.Remove(engine);
                        RefreshConcurrencyExpansion(engine);
                        result = ReadConcurrency(engine, cap, scope, generation.Number);
                    }
                }
                SignalDispatch();
                return result;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return new(ConcurrencyStatus.StorageFailed);
            }
        }
    }

    private bool TryReadConcurrencyScope(ConfigurationGeneration generation, EngineRuntime engine, string host, string engineName,
        string tag, out EngineCapability capability, out AdmissionConcurrencyScope scope)
    {
        capability = engine.Capability;
        if (engine.Name == engineName && engine.ConcurrencyHost == host &&
            ReadOperatorConcurrencyScope(engine, capability) is { } active &&
            engine.ConcurrencyTag(capability, generation.Number, _concurrencyRevisions.GetValueOrDefault(active)) == tag)
        {
            scope = active;
            return true;
        }
        scope = default;
        return false;
    }

    private AdmissionConcurrencyScope? ReadOperatorConcurrencyScope(EngineRuntime engine, EngineCapability capability)
    {
        var expansion = ReadLaneExpansion(engine);
        return expansion is { Work: not null } && ReferenceEquals(expansion.Engine, engine) &&
            capability.SwitchingToward == expansion.Scope.Model ? expansion.Scope : engine.ReadConcurrencyScope(capability);
    }

    private ConcurrencyResult ReadConcurrency(EngineRuntime engine, EngineCapability capability, AdmissionConcurrencyScope scope,
        long generation)
    {
        var desired = _concurrency!.Desired(scope);
        var tag = engine.ConcurrencyTag(capability, generation, _concurrencyRevisions.GetValueOrDefault(scope));
        if (ReadLaneExpansion(engine) is { Work: not null } operation && ReferenceEquals(operation.Engine, engine) &&
            capability.SwitchingToward == scope.Model)
            return new(ConcurrencyStatus.Ready, new(scope.Host, scope.Engine, scope.Model,
                operation.Incumbent.Serving.ContextWindow, desired, 0, operation.Authorized ? null : operation.Incumbent.Serving.TotalSlots,
                operation.Profile.MaxSlots, "switching"), tag);

        var effective = Math.Min(engine.OrdinarySlotLimit(capability), desired ?? int.MaxValue);
        var physical = capability.Serving.TotalSlots;
        var profile = ReadConcurrencyExpansion(engine, capability, scope, desired, out var ambiguous);
        var attainable = ReadConcurrencyExpansion(engine, capability, scope, int.MaxValue, out _)?.MaxSlots ?? physical;
        var state = desired is null ? "default" : profile is not null
            ? CurrentExpansionFailure(engine, capability, scope, desired.Value, profile) ?? "pending_drain"
            : ambiguous ? "ambiguous_recipe" : desired <= physical ? "verified_active" :
            engine.NeedsConcurrencyRetirementProof(capability, scope.Model) ? "idle_unverified" :
            engine.HasConfiguredConcurrencyResident(capability, scope.Model)
                ? "at_context_limit" : "target_unavailable";
        return new(ConcurrencyStatus.Ready, new(scope.Host, scope.Engine, scope.Model, capability.Serving.ContextWindow,
            desired, effective, physical, Math.Max(profile?.MaxSlots ?? physical, attainable), state), tag);
    }
}
