using Arboreal.InferenceRouter.Lifecycle;
using System.Collections.Concurrent;

namespace Arboreal.InferenceRouter;

internal sealed partial class InProcessHostManager
{
    private readonly Dictionary<string, RemoteHostEnrollment> _remoteEngines = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<ExactTicketAdmission.DomainIdentity, HostManagerLink> _remoteLinks = new();

    internal bool IsRemoteOnly => _members.Count == 0 && _remoteEngines.Count != 0;

    internal bool OwnsRemote(string engine) => _remoteEngines.ContainsKey(engine);

    internal ManagerAuthorityBinding? RemoteAuthority(string engine) => _remoteEngines.GetValueOrDefault(engine)?.Authority;

    internal bool CanReachRemote(string engine) => _remoteEngines.GetValueOrDefault(engine) is { } remote &&
        _remoteLinks.GetValueOrDefault(remote.Domain)?.AcceptingOperations == true;

    internal ExecutionHostEnrollment? ReadExecutionHost(string engine) =>
        _remoteEngines.GetValueOrDefault(engine)?.ExecutionHosts?.GetValueOrDefault(engine);

    internal HostManagerLink? ReadHostLink(string engine) => _remoteEngines.GetValueOrDefault(engine) is { } remote
        ? _remoteLinks.GetValueOrDefault(remote.Domain) : null;

    private void ValidateRemote(RouterConfig config, Dictionary<string, ExactTicketAdmission.DomainIdentity> domains)
    {
        foreach (var (name, enrollment) in _remoteEngines)
        {
            if (!config.Engines.TryGetValue(name, out var engine) || engine.Name != name ||
                engine.LifecycleGroup is not null || engine.LifecycleOwner != EngineLifecycleOwner.External ||
                engine.ResolveLifecycleOwner() != EngineLifecycleOwner.External || engine.ApiKey is not null || engine.ApiKeyFile is not null ||
                config.Engines.Values.Any(other => other.Name != name && !OwnsRemote(other.Name) &&
                    VerifiedDispatchEnvelope.SameEffectiveUri(engine.Endpoint, other.Endpoint)))
                throw InvalidEnrollment();

            foreach (var recipe in enrollment.Recipes.Where(recipe => recipe.Engine == name))
            {
                if (!engine.Catalog.TryGetValue(recipe.Model, out var entry) ||
                    EngineRuntime.UniqueNamedProfile(entry.ServingProfiles, recipe.Tier) is null ||
                    !VerifiedDispatchEnvelope.SameEffectiveUri(recipe.Endpoint, engine.Endpoint) ||
                    !OperationHeadProtocol.IsCanonicalDigest(recipe.PlanDigest) ||
                    !_recipes.TryAdd((name, recipe.Model, recipe.Tier), recipe)) throw InvalidEnrollment();
            }
            foreach (var (model, entry) in engine.Catalog)
                _supportedProfiles.Add((name, model), entry.ServingProfiles.Where(profile => Recipe(name, model, profile.Name) is not null).ToArray());
            domains.Add(name, enrollment.Domain);
        }
    }

    internal void StartRemoteObservations(Action wake, TimeProvider time, CancellationToken ct)
    {
        foreach (var remote in _remoteEngines.Values.Distinct()) _ = ObserveRemoteAsync(remote, wake, time, ct);
    }

    private async Task ObserveRemoteAsync(RemoteHostEnrollment remote, Action wake, TimeProvider time, CancellationToken ct)
    {
        using var clock = new PeriodicTimer(TimeSpan.FromMilliseconds(250));
        try
        {
            do
            {
                if (Admission.Snapshot(remote.Domain) is { Transitioning: false } observed)
                {
                    var inventory = await remote.Client.ReadInventoryAsync(ct).ConfigureAwait(false);
                    bool authenticated = inventory?.Authority == remote.Authority;
                    bool accepting = authenticated && inventory!.AcceptingOperations;
                    bool wasAccepting = _remoteLinks.GetValueOrDefault(remote.Domain)?.AcceptingOperations == true;
                    string state = !authenticated ? "unavailable" : accepting ? "reachable" : "not-accepting";
                    _remoteLinks[remote.Domain] = new(remote.Authority.Manager, new(state, time.GetUtcNow()), accepting);
                    if (accepting != wasAccepting) wake();
                    if (!PublishRemote(remote, inventory, duringTransition: false, observed.TransitionRevision, ct))
                        WithdrawRemote(remote, observed.TransitionRevision);
                }
            } while (await clock.WaitForNextTickAsync(ct).ConfigureAwait(false));
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
    }

    private async ValueTask<EngineRuntime.SwitchResult> ExecuteRemoteAsync(RemoteHostEnrollment remote, Transition transition)
    {
        var observed = await remote.Client.ActivateAsync(transition.Recipe, transition.Ticket, transition.Request,
            transition.Cancellation).ConfigureAwait(false);
        if (observed?.ResidentRecipe != transition.Recipe ||
            !PublishRemote(remote, observed, duringTransition: true, expectedTransitionRevision: null, transition.Cancellation))
            return EngineRuntime.SwitchResult.Failed(SwitchReason.LaunchFailed);
        return new(EngineRuntime.SwitchOutcome.Ready, null);
    }

    private bool PublishRemote(RemoteHostEnrollment remote, ManagerRouteInventory? inventory, bool duringTransition,
        long? expectedTransitionRevision, CancellationToken ct)
    {
        if (inventory is not { AcceptingOperations: true, Route: { } route, ResidentRecipe: { } recipe,
                TotalSlots: > 0, Context: > 0, CredentialEpoch: > 0 } ||
            inventory.Authority != remote.Authority || inventory.AvailableSlots < 0 || inventory.AvailableSlots > inventory.TotalSlots ||
            !_remoteEngines.TryGetValue(recipe.Engine, out var enrolled) || !ReferenceEquals(enrolled, remote) ||
            Recipe(recipe.Engine, recipe.Model, recipe.Tier) != recipe || !recipe.Matches(route) ||
            _engines?.GetValueOrDefault(recipe.Engine) is not { } engine || engine.GetProfile(recipe.Model, recipe.Tier) is not { } tier ||
            inventory.Context != tier.MaxContext || inventory.TotalSlots != tier.MaxSlots) return false;
        var credential = VerifiedDispatchCredential.Capture(engine.Definition, resolvedKey: null, inventory.CredentialEpoch);
        var resident = new VerifiedDispatchResident(recipe, route, tier.MaxContext, inventory.Context, inventory.TotalSlots,
            recipe.Endpoint, credential, remote.Client);
        return Admission.PublishRemoteVerified(resident, () => engine.TryPublishRemoteResident(resident, ct), duringTransition,
            expectedTransitionRevision);
    }

    private void WithdrawRemote(RemoteHostEnrollment remote, long expectedTransitionRevision)
    {
        foreach (var recipe in remote.Recipes)
            if (Admission.ReadManagedResident(recipe.Engine) is { } resident)
                Admission.CloseVerified(resident, expectedTransitionRevision);
    }
}
