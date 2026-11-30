namespace Arboreal.InferenceRouter.Lifecycle;

// The router owns the drain and intent. The native transaction owns incumbent
// verification and checks this authorization before its first stop.
internal sealed record ConcurrencyResize(EngineCapability Incumbent, EngineRuntime Engine, LocalLifecycleGroup? Group,
    Func<bool> TryAuthorize, CancellationToken Cancellation)
{
    internal ValueTask<bool> OtherEnginesVacantAsync(LifecycleTarget target, CancellationToken ct) =>
        Group is { } group ? group.OtherEnginesVacantAsync(Engine, target, ct) : ValueTask.FromResult(true);
}
