using Arboreal.InferenceRouter.Lifecycle;

namespace Arboreal.InferenceRouter;

// Internal enrollment is supplied by a trusted composition root. Public configuration cannot
// create a controller, a verified issuer, or evidence that they own the physical domain.
internal sealed record HostManagerEnrollment(ExactTicketAdmission.DomainIdentity Domain, HostLifecycleCoordinator Controller,
    HostClosedRouteStaging Staging, IVerifiedDispatchIssuer Issuer, IReadOnlyDictionary<string, HostStagedRuntimeFixture?> Members,
    Func<HostClosedRouteStage, VerifiedDispatchResident?> ObserveResident,
    Func<EngineDefinition, LifecycleTarget, VerifiedDispatchTarget?> ResolveRecipe, bool LocalExecutionProved = false);

internal sealed partial class InProcessHostManager
{
    private readonly Dictionary<ExactTicketAdmission.DomainIdentity, CommissionedRouteIssuer> _commissioned = [];
    private readonly TimeSpan _drainBudget;
    private readonly Dictionary<string, HostManagerEnrollment> _members = new(StringComparer.Ordinal);
    private readonly Dictionary<ExactTicketAdmission.DomainIdentity, Transition> _active = [];
    private readonly Dictionary<(string Engine, string Model, string Tier), VerifiedDispatchTarget> _recipes = [];
    private readonly Dictionary<(string Engine, string Model), IReadOnlyList<ServingProfile>> _supportedProfiles = [];
    private IReadOnlyDictionary<string, EngineRuntime>? _engines;

    internal InProcessHostManager(IEnumerable<HostManagerEnrollment> enrollments, TimeSpan? drainBudget = null,
        IEnumerable<RemoteHostEnrollment>? remotes = null)
    {
        _drainBudget = drainBudget ?? TimeSpan.FromSeconds(30);
        if (_drainBudget <= TimeSpan.Zero) throw InvalidEnrollment();
        var names = new HashSet<string>(StringComparer.Ordinal);
        var controllers = new HashSet<HostLifecycleCoordinator>();
        var partitions = new HashSet<(string Daemon, string Partition)>();
        var issuers = new HashSet<IVerifiedDispatchIssuer>(ReferenceEqualityComparer.Instance);
        foreach (var enrollment in enrollments)
        {
            if (string.IsNullOrWhiteSpace(enrollment.Domain.Name) || enrollment.Domain.Generation <= 0 ||
                !names.Add(enrollment.Domain.Name) || !controllers.Add(enrollment.Controller) || !issuers.Add(enrollment.Issuer) ||
                !enrollment.Controller.OwnsStaging(enrollment.Staging) || !enrollment.Staging.MatchesEnrollment(enrollment.Domain) ||
                enrollment.Members.Count == 0)
                throw InvalidEnrollment();
            if (enrollment.Issuer is ICommissionedServingAuthority authority)
            {
                var scope = authority.Scope;
                if (string.IsNullOrWhiteSpace(authority.Daemon) || string.IsNullOrWhiteSpace(authority.Partition) ||
                    !partitions.Add((authority.Daemon, authority.Partition)) ||
                    scope.Identity == Guid.Empty || scope.Enrollment?.Group != enrollment.Domain.Name ||
                    scope.Enrollment.Generation != enrollment.Domain.Generation || !enrollment.Controller.MatchesScope(scope) ||
                    HostReservationScope.Read(scope.Slot) != scope)
                    throw InvalidEnrollment();
                _commissioned.Add(enrollment.Domain, new(authority, enrollment.Staging));
            }
            foreach (var (engine, fixture) in enrollment.Members)
                if (fixture is null && !enrollment.Controller.UsesCommissionedDriver || !_members.TryAdd(engine, enrollment))
                    throw InvalidEnrollment();
        }
        Guid? commonWriter = null;
        var remoteDomains = new HashSet<string>(names, StringComparer.OrdinalIgnoreCase);
        var executionHosts = new Dictionary<string, ExecutionHostEnrollment>(StringComparer.Ordinal);
        foreach (var remote in remotes ?? [])
        {
            if (!remote.Authority.IsValid() || !remoteDomains.Add(remote.Domain.Name) || !issuers.Add(remote.Client) ||
                commonWriter is { } writer && remote.Authority.Writer != writer ||
                remote.Recipes.Count == 0) throw InvalidEnrollment();
            commonWriter ??= remote.Authority.Writer;
            if (remote.ExecutionHosts is { } hosts)
                foreach (var (engine, host) in hosts)
                {
                    if (!remote.Recipes.Any(recipe => recipe.Engine == engine) || host?.IsValid() != true)
                        throw InvalidEnrollment();
                    var normalized = host with { Name = host.Name ?? host.Id };
                    if (!executionHosts.TryAdd(host.Id, normalized) && executionHosts[host.Id] != normalized)
                        throw InvalidEnrollment();
                }
            foreach (var engine in remote.Recipes.Select(recipe => recipe.Engine).Distinct(StringComparer.Ordinal))
                if (_members.ContainsKey(engine) || !_remoteEngines.TryAdd(engine, remote)) throw InvalidEnrollment();
        }
    }

    internal ExactTicketAdmission Admission { get; } = new(
        static (_, _) => throw new InvalidOperationException("Managed admission requires a verified resident."),
        static (_, _) => throw new InvalidOperationException("Managed admission requires the enrolled issuer."),
        static (claim, _) => ValueTask.FromResult<VerifiedPreparedSender?>(VerifiedPreparedSender.CreateFromResident(claim)));

    internal bool OwnsCommissioned(string engine) => OwnsRemote(engine) || _members.TryGetValue(engine, out var enrollment) &&
        _commissioned.ContainsKey(enrollment.Domain);

    internal bool Owns(string engine) => _members.ContainsKey(engine) || OwnsRemote(engine);

    internal bool ProvesLocalExecution(string engine) => _members.GetValueOrDefault(engine)?.LocalExecutionProved == true;

    internal bool IsResident(string engine) => Admission.IsManagedResident(engine);

    internal VerifiedDispatchTarget? Recipe(string engine, string model, string tier) => _recipes.GetValueOrDefault((engine, model, tier));

    internal IReadOnlyList<ServingProfile> SupportedProfiles(string engine, string model) =>
        _supportedProfiles.GetValueOrDefault((engine, model)) ?? [];

    internal bool MatchesResident(string engine, string model, string tier) =>
        Recipe(engine, model, tier) is { } expected && Admission.ReadManagedResident(engine)?.Target == expected;

    internal string? Scope(string engine) => _members.GetValueOrDefault(engine)?.Domain.Name ?? _remoteEngines.GetValueOrDefault(engine)?.Domain.Name;

    internal IReadOnlyDictionary<string, ExactTicketAdmission.DomainIdentity> Validate(RouterConfig config)
    {
        if (_engines is not null || _members.Count == 0 && _remoteEngines.Count == 0) throw InvalidEnrollment();
        foreach (var (engine, enrollment) in _members)
            if (!config.Engines.TryGetValue(engine, out var definition) || definition.Name != engine ||
                definition.LifecycleGroup is null && !_commissioned.ContainsKey(enrollment.Domain) ||
                !definition.HasExplicitRouterLifecycle ||
                definition.Lifecycle != EngineLifecycleKind.Docker ||
                !_commissioned.ContainsKey(enrollment.Domain) && definition.Docker?.Resources is not null ||
                !enrollment.Members.ContainsKey(engine)) throw InvalidEnrollment();
        foreach (var group in config.Engines.Values.Where(static engine => engine.LifecycleGroup is not null)
                     .GroupBy(static engine => engine.LifecycleGroup, StringComparer.Ordinal))
        {
            var enrollment = group.Select(engine => _members.GetValueOrDefault(engine.Name)).FirstOrDefault(static owner => owner is not null);
            if (enrollment is null)
            {
                if (_commissioned.Count == 0) throw InvalidEnrollment();
                continue;
            }
            if (group.Any(engine => !ReferenceEquals(_members.GetValueOrDefault(engine.Name), enrollment)))
                throw InvalidEnrollment();
        }
        if (_commissioned.Count != 0)
        {
            foreach (var engine in config.Engines.Values.Where(engine => !OwnsCommissioned(engine.Name)))
            {
                if (config.Engines.Values.Any(managed => OwnsCommissioned(managed.Name) &&
                        VerifiedDispatchEnvelope.SameEffectiveUri(engine.Endpoint, managed.Endpoint)) ||
                    engine.ResolveLifecycleOwner() != EngineLifecycleOwner.External &&
                        _commissioned.Values.Any(issuer => !issuer.Authority.IsDisjointFromLocalController(engine)))
                    throw InvalidEnrollment();
            }
        }
        foreach (var (name, enrollment) in _members)
        {
            var definition = config.Engines[name];
            foreach (var (model, entry) in definition.Catalog)
            {
                var supported = new List<ServingProfile>();
                foreach (var tier in entry.ServingProfiles)
                {
                    if (EngineRuntime.UniqueNamedProfile(entry.ServingProfiles, tier.Name) is null) throw InvalidEnrollment();
                    var target = new LifecycleTarget(name, model, tier, entry);
                    if (enrollment.ResolveRecipe(definition, target) is not { } recipe) continue;
                    if (recipe.Engine != name || recipe.Model != model || recipe.Tier != tier.Name ||
                        !HostMutation.IsPlanDigest(recipe.PlanDigest) || recipe.Endpoint != definition.Endpoint ||
                        !enrollment.Controller.MatchesRecipe(target, recipe.PlanDigest) ||
                        _commissioned.TryGetValue(enrollment.Domain, out var issuer) && !issuer.Authority.Approves(recipe))
                        throw InvalidEnrollment();
                    _recipes.Add((name, model, tier.Name), recipe);
                    supported.Add(tier);
                }
                _supportedProfiles.Add((name, model), supported.AsReadOnly());
            }
        }
        var domains = _members.ToDictionary(static entry => entry.Key, static entry => entry.Value.Domain, StringComparer.Ordinal);
        ValidateRemote(config, domains);
        return domains;
    }

    internal bool TryAttachInitial(VerifiedDispatchResident resident, EnrolledInitialReadiness evidence,
        Func<bool> authorize, CancellationToken ct)
    {
        var route = resident.Route;
        if (ct.IsCancellationRequested || _engines?.GetValueOrDefault(route.Engine) is not { } engine ||
            !_members.TryGetValue(route.Engine, out var enrollment) ||
            !_commissioned.TryGetValue(enrollment.Domain, out var issuer) ||
            !ReferenceEquals(resident.Issuer, enrollment.Issuer) || evidence.Route != route ||
            evidence.CanonicalModel != resident.Target.Model || evidence.Serving.Model != resident.Target.Model ||
            evidence.Serving.Profile != resident.Target.Tier || evidence.Serving.TotalSlots != resident.TotalSlots ||
            evidence.Serving.ContextWindow != resident.MeasuredWindow || !resident.Fits(resident.TierWindow) ||
            Recipe(route.Engine, resident.Target.Model, resident.Target.Tier) != resident.Target ||
            engine.GetProfile(resident.Target.Model, resident.Target.Tier)?.MaxContext != resident.TierWindow) return false;
        return Admission.TryAttachInitial(enrollment.Domain, resident, issuer, enrollment.Staging,
            () => authorize() && engine.TryPublishAttachedResident(evidence, ct));
    }

    internal HostEngineEnrollment? Bind(EngineDefinition definition)
    {
        if (!_members.TryGetValue(definition.Name, out var enrollment)) return null;
        return new(definition.Docker!.RouterId, definition.Name, enrollment.Controller, enrollment.Members[definition.Name],
            Manager: this, RouteOpened: (stage, proof) => Publish(definition, enrollment, stage, proof));
    }

    internal void Attach(IReadOnlyDictionary<string, EngineRuntime> engines) => _engines = engines;

    internal ExactTicketAdmission.DomainSnapshot? Snapshot(string engine) => _members.TryGetValue(engine, out var enrollment)
        ? Admission.Snapshot(enrollment.Domain) : _remoteEngines.TryGetValue(engine, out var remote) ? Admission.Snapshot(remote.Domain) : null;

    // Caller holds Admission.Gate, as at the exact acceptance cut.
    internal bool CanAccept(EngineRuntime runtime, string model, string? profile, RouterTicket ticket)
    {
        if (profile is null || Recipe(runtime.Name, model, profile) is null) return false;
        var remote = _remoteEngines.GetValueOrDefault(runtime.Name);
        if (remote is not null && !CanReachRemote(runtime.Name)) return false;
        var domain = remote?.Domain ?? _members[runtime.Name].Domain;
        return Admission.CanBeginTransition(domain, ticket, _commissioned.GetValueOrDefault(domain), remote is not null);
    }

    internal Transition? TryAccept(string engine, string model, string profile, RouterTicket? ticket, CancellationToken ct,
        VerifiedDispatchTarget? expected = null, InferenceRequest? request = null)
    {
        if (ct.IsCancellationRequested || _engines?.GetValueOrDefault(engine) is not { } runtime ||
            runtime.CanonicalModel(model) is not { } canonical ||
            runtime.GetProfile(canonical, profile) is not { } tier || Recipe(engine, canonical, tier.Name) is not { } recipe ||
            expected is not null && expected != recipe) return null;
        var remote = _remoteEngines.GetValueOrDefault(engine);
        if (remote is not null && !CanReachRemote(engine)) return null;
        var domain = remote?.Domain ?? _members[engine].Domain;
        lock (Admission.Gate)
        {
            if (!Admission.TryBeginTransition(domain, ticket, _commissioned.GetValueOrDefault(domain),
                _drainBudget, out var cut, remote: remote is not null)) return null;
            var transition = new Transition(this, runtime, canonical, tier, domain, recipe, cut, ticket, request, ct);
            _active.Add(domain, transition);
            return transition;
        }
    }

    internal Task<EngineRuntime.SwitchResult> ExecuteAsync(Transition transition)
    {
        lock (Admission.Gate)
        {
            if (transition.BelongsTo(this) && transition.Started) return transition.Completion.Task;
            if (!ReferenceEquals(_active.GetValueOrDefault(transition.Domain), transition))
                return Task.FromResult(EngineRuntime.SwitchResult.Failed(SwitchReason.NoLifecycleOwner));
            transition.Started = true;
        }
        _ = ExecuteAcceptedAsync(transition);
        return transition.Completion.Task;
    }

    internal bool TryClaimRuntime(Transition transition, EngineRuntime engine, string model, ServingProfile? profile)
    {
        lock (Admission.Gate)
        {
            if (!ReferenceEquals(_active.GetValueOrDefault(transition.Domain), transition) || !transition.Started ||
                transition.RuntimeClaimed || !transition.Matches(engine, model, profile)) return false;
            transition.RuntimeClaimed = true;
            return true;
        }
    }

    private async Task ExecuteAcceptedAsync(Transition transition)
    {
        EngineRuntime.SwitchResult result;
        Exception? failure = null;
        bool published;
        try
        {
            if (_remoteEngines.GetValueOrDefault(transition.Runtime.Name) is { } remote)
                result = await ExecuteRemoteAsync(remote, transition).ConfigureAwait(false);
            else
            {
                var observed = await transition.Runtime.EnsureLoadedAsync(transition.Model, transition.Profile, Timeout.InfiniteTimeSpan,
                    queue: null, transition.Cancellation, exactProfile: true, hostTransition: transition).ConfigureAwait(false);
                result = observed.Result;
            }
        }
        catch (Exception error)
        {
            result = EngineRuntime.SwitchResult.Failed(SwitchReason.LaunchFailed);
            failure = error;
        }
        finally
        {
            lock (Admission.Gate) _active.Remove(transition.Domain);
            published = Admission.EndTransition(transition.Domain);
        }
        if (result.IsReady && !published) result = EngineRuntime.SwitchResult.Failed(SwitchReason.LaunchFailed);
        if (failure is OperationCanceledException cancellation) transition.Completion.TrySetCanceled(cancellation.CancellationToken);
        else if (failure is not null) transition.Completion.TrySetException(failure);
        else transition.Completion.TrySetResult(result);
    }

    private void Publish(EngineDefinition definition, HostManagerEnrollment enrollment, HostClosedRouteStage stage,
        SwitchServingProof proof)
    {
        if (_engines?.GetValueOrDefault(definition.Name) is not { } runtime ||
            !ReferenceEquals(runtime.Capability.SwitchProof, proof) || !enrollment.Staging.CanMint(stage.Route) ||
            enrollment.ObserveResident(stage) is not { } resident || resident.Route != stage.Route ||
            !ReferenceEquals(resident.Issuer, enrollment.Issuer) || resident.Target.Model != stage.Launch.Plan.Model ||
            resident.Target.Tier != stage.Launch.Plan.Tier || resident.Endpoint != definition.Endpoint ||
            runtime.GetProfile(resident.Target.Model, resident.Target.Tier) is not { } tier ||
            resident.TierWindow != tier.MaxContext || resident.MeasuredWindow != runtime.Capability.Serving.ContextWindow ||
            resident.TotalSlots != runtime.Capability.Serving.TotalSlots) return;
        lock (Admission.Gate)
        {
            if (_active.GetValueOrDefault(enrollment.Domain)?.Recipe != resident.Target) return;
        }
        if (_commissioned.TryGetValue(enrollment.Domain, out var issuer))
        {
            if (issuer.Attach(stage.Route) is not { } stamp) return;
            Admission.PublishVerified(resident with { Issuer = issuer }, stamp);
        }
        else Admission.PublishVerified(resident);
    }

    private static RouterConfigException InvalidEnrollment() =>
        new("Managed lifecycle requires current enrollment for every physical domain and its engines.");

    internal sealed class Transition(InProcessHostManager manager, EngineRuntime runtime, string model, ServingProfile tier,
        ExactTicketAdmission.DomainIdentity domain, VerifiedDispatchTarget recipe, CommissionedHostCut? cut,
        RouterTicket? ticket, InferenceRequest? request, CancellationToken cancellation)
    {
        internal bool Started;
        internal bool RuntimeClaimed;
        internal TaskCompletionSource<EngineRuntime.SwitchResult> Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal EngineRuntime Runtime => runtime;
        internal string Model => model;
        internal ServingProfile Profile => tier;
        internal ExactTicketAdmission.DomainIdentity Domain => domain;
        internal VerifiedDispatchTarget Recipe => recipe;
        internal CancellationToken Cancellation => cancellation;
        internal CommissionedHostCut? Cut => cut;
        internal RouterTicket? Ticket => ticket;
        internal InferenceRequest? Request => request;

        internal bool BelongsTo(InProcessHostManager owner) => ReferenceEquals(owner, manager);

        internal bool Matches(EngineRuntime engine, string target, ServingProfile? profile) =>
            ReferenceEquals(engine, runtime) && target == model && ReferenceEquals(profile, tier);
    }
}
