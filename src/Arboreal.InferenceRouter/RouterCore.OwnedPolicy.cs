using System.Text.Json;

namespace Arboreal.InferenceRouter;

internal sealed class OwnedHttpAdmission(bool forwarded)
{
    internal bool Forwarded { get; } = forwarded;
    internal DateTimeOffset? Deadline { get; set; }
    internal volatile bool QueueInserted;
}

public sealed partial class RouterCore
{
    private const int OwnedDefaultStreamBufferLimitBytes = 256 * 1024;
    internal bool OwnedPolicyEnabled => _ownedPolicy is not null;
    internal bool RequiresOwnedPolicy => _ownedPolicy is not null && _workstationRoute is null;
    internal bool HasWorkstationPolicy => _workstationRoute is not null;
    internal EventRing EventFeed => _events;
    internal EventRing OwnedEventFeed => _writerJournal?.Events ?? _events;

    internal async ValueTask<OwnedPolicyGroup> ResolveOwnedPolicyAsync(VerifiedInferenceScope scope, string? requestedGroup,
        OwnedInferencePermission operation, bool mayCreate, CancellationToken cancellationToken)
    {
        if (_ownedPolicy is not { } policy || !scope.Permits(operation)) throw ScopeRequired();
        if (!policy.ValidRestrictions(scope))
            throw new RouterRequestException("policy_restriction_invalid", "the verified scope has an invalid destination restriction");
        var group = await policy.Store.ResolveAsync(scope, requestedGroup, mayCreate, cancellationToken).ConfigureAwait(false);
        if (group is null || !policy.ValidRestrictions(group))
        {
            SignalDispatch();
            throw new RouterRequestException("policy_group_unavailable", "the authorized policy group could not be resolved");
        }
        return group;
    }

    internal ValueTask<RouterTicket> EnqueueOwnedHttpAsync(string? threadId, InferenceRequest request,
        OwnedTicketPolicy policy, CancellationToken cancellationToken, OwnedHttpAdmission? admission = null)
    {
        if (!policy.Scope.Permits(OwnedInferencePermission.Inference) || policy.Scope.Owner != policy.Group.Owner ||
            (policy.Scope.ExistingGroup is { } group ? group != policy.Group.Group : policy.Scope.NewRootIntent != policy.Group.RootIntent))
            throw ScopeRequired();
        if (_workstationRoute is not null && (request.Options?.NumericContextMinimum is not null ||
            request.Options?.AutomaticContextFit == true || request.Tuning is not null))
            throw new RouterRequestException("policy_capability_unavailable", "the shared private route qualifies generation only");
        return EnqueueAsync(threadId, request, httpRequest: true, cancellationToken, policy, admission);
    }

    internal static RouterRequestException ScopeRequired() => new("verified_scope_required", "a verified owned inference scope is required");

    private static string ScopedThreadKey(PolicyGroupKey key, string thread) => key.Owner + "/" + key.Group + "/" + thread;

    private bool AllowsOwnedRoute(OwnedTicketPolicy policy, EngineRuntime engine) => _ownedPolicy is { } authority &&
        authority.IsCurrent(policy) && (engine.DirectChat is { } provider
            ? _directChat is EnrolledDirectChat commercial && commercial.Allows(policy, provider)
            : authority.Allows(policy, engine.Name));

    private bool AllowsOwnedRoute(RouterTicket ticket, EngineRuntime engine, string? model = null)
    {
        if (ticket.PrivateOnly && !engine.AllowsPrivateInference(model ?? ticket.DispatchModel)) return false;
        if (ticket.OwnedPolicy is not { } policy) return _ownedPolicy is null || _workstationRoute is not null;
        if (_workstationRoute is { } route && (route.Engine != engine.Name || route.Model != (model ?? ticket.DispatchModel))) return false;
        return AllowsOwnedRoute(policy, engine) &&
            (_writerJournal is null || (!_combinedCommercial || _writerJournal.AllowsChoice(ticket.Id, engine.Name, engine.DirectChat is not null,
                    ticket.LogicalIntent is not null ? model ?? ticket.DispatchModel : null)) &&
                (engine.DirectChat is not null && _combinedCommercial ||
                    _writerJournal.AllowsRoute(_hostManager?.RemoteAuthority(engine.Name), engine.Definition.Endpoint)));
    }

    private void RequireOwnedDispatchRoute(QueuedRequest request, EngineRuntime engine)
    {
        if (request.PrivateOnly && !engine.AllowsPrivateInference(request.Ticket.DispatchModel)) throw PrivateRouteUnavailable();
        if (!AllowsOwnedRoute(request.Ticket, engine))
            throw new RouterRequestException("policy_route_denied", "the owned private route is no longer eligible");
    }

    private string ResolveOwnedModel(string requested, ConfigurationGeneration generation, OwnedTicketPolicy policy)
    {
        var exact = generation.ExactNames.ContainsKey(requested);
        if (!exact && generation.Aliases.TryGetValue(requested, out var alias) && alias is null)
            throw new RouterRequestException("policy_route_denied", "the requested alias has no unambiguous configured model");
        string? canonical = null;
        foreach (var engine in generation.Engines.Values)
        {
            if (_workstationRoute is { } route && (engine.Name != route.Engine ||
                engine.CanonicalModel(requested) != route.Model)) continue;
            if (!AllowsOwnedRoute(policy, engine)) continue;
            foreach (var model in engine.Definition.Catalog.Values)
            {
                if (!string.Equals(model.Name, requested, StringComparison.OrdinalIgnoreCase) &&
                    (exact || !model.Aliases.Contains(requested, StringComparer.OrdinalIgnoreCase))) continue;
                if (canonical is not null && !string.Equals(canonical, model.Name, StringComparison.OrdinalIgnoreCase))
                    throw new RouterRequestException("policy_route_denied", _directChat is EnrolledDirectChat
                        ? "the requested model has no unambiguous authorized route" : "the requested model has no unambiguous allowed private route");
                canonical = model.Name;
            }
            foreach (var reported in engine.Capability.ModelRoster)
                if (!exact && canonical is null && string.Equals(reported, requested, StringComparison.OrdinalIgnoreCase)) canonical = reported;
        }
        return canonical ?? throw new RouterRequestException("policy_route_denied", _directChat is EnrolledDirectChat
            ? "the requested model has no authorized route" : "the requested model has no allowed private route");
    }

    internal void RegisterOwnedThread(OwnedPolicyGroup group, string threadId, ThreadPriority priority, RouterThreadOptions? options)
    {
        if (_ownedPolicy?.Store.IsCurrent(group) != true) throw ScopeRequired();
        ApplyThreadPriority(ScopedThreadKey(group.Key, threadId), priority, options, expected: null, group.Key, threadId);
    }

    internal bool HasOwnedEvent(PolicyGroupKey key, string ticketId) => OwnedEventFeed.Replay(0)
        .Any(e => e.OwnerGroup == key && e.TicketId == ticketId);

    internal IAsyncEnumerable<RouterEvent> SubscribeOwnedEvents(RouterEventFilter filter, PolicyGroupKey key, CancellationToken ct) =>
        new EventEnumerable(OwnedEventFeed, filter with { OwnerGroup = key }, ct, _shutdown.Token);

    internal async ValueTask<OwnedSensitivityOutcome> EscalateOwnedSensitivityAsync(OwnedPolicyGroup group, string operation,
        long expectedRevision, CancellationToken cancellationToken)
    {
        if (_ownedPolicy is not { } authority) throw ScopeRequired();
        try { return await authority.Store.EscalateAsync(group, operation, expectedRevision, cancellationToken).ConfigureAwait(false); }
        finally { SignalDispatch(); }
    }

    internal async ValueTask<OwnedSensitivityOutcome> LowerOwnedSensitivityAsync(OwnedPolicyGroup group,
        VerifiedHumanSensitivityApproval approval, CancellationToken cancellationToken)
    {
        if (_ownedPolicy is not { } authority) throw ScopeRequired();
        try { return await authority.Store.LowerAsync(group, approval, cancellationToken).ConfigureAwait(false); }
        finally { SignalDispatch(); }
    }

    internal ScopedRouterStats GetOwnedStats(OwnedPolicyGroup group, VerifiedInferenceScope scope)
    {
        var key = group.Key;
        lock (_gate)
        {
            var engines = CurrentGeneration.Engines.Values
                .Where(engine => CanSeeOwnedEngine(group, scope, engine))
                .Select(engine => new ScopedEngineStats(engine.Name, OwnedInflight(key, engine.Name))).ToArray();
            var queues = _queues.Values.Select(queue => (queue.Model, Count: queue.CaptureRound().Requests.Count(
                    request => request.Ticket.OwnedPolicy?.Key == key)))
                .Where(static row => row.Count > 0).Take(128)
                .ToDictionary(static row => row.Model, static row => row.Count, StringComparer.Ordinal);
            var threads = _threads.Values.Where(thread => thread.OwnerGroup == key).Take(128).Select(ReadThreadStats).ToArray();
            var commercial = scope.Permits(OwnedInferencePermission.Read | OwnedInferencePermission.CommercialInference) &&
                _commercialSpend?.OwnsGroup(key) == true;
            return new ScopedRouterStats(engines, queues, threads,
                new ScopedPolicyStatus(group.Revision, group.Sensitive, _ownedPolicy?.Store.ReadEffectivePolicy(group.Key)),
                commercial ? _commercialCapacity?.Status() : null, commercial ? _commercialSpend?.Status() : null);
        }
    }

    internal bool CanSeeOwnedEngine(OwnedPolicyGroup group, VerifiedInferenceScope scope, string engine) =>
        CurrentGeneration.Engines.TryGetValue(engine, out var runtime) && CanSeeOwnedEngine(group, scope, runtime);

    internal bool CanSeeOwnedModel(string engine, string model) =>
        _workstationRoute is not { } route || route.Engine == engine && route.Model == model;

    internal bool CanSeeOwnedEngine(OwnedPolicyGroup group, VerifiedInferenceScope scope, EngineRuntime engine) =>
        AllowsOwnedRoute(new OwnedTicketPolicy(group, scope, PrivateDestinationCapability.Chat), engine) ||
        AllowsOwnedRoute(new OwnedTicketPolicy(group, scope, PrivateDestinationCapability.Text), engine);

    internal static PrivateDestinationCapability CheckOwnedWorkload(JsonElement root, bool chat)
    {
        // Plain requests retain their existing admission. Expanded Pi text requests
        // require independent destination enrollment and cannot select a commercial route.
        if (root.ValueKind != JsonValueKind.Object) throw WorkloadRefused();
        var piFields = false;
        foreach (var property in root.EnumerateObject())
        {
            var value = property.Value;
            var allowed = property.Name switch
            {
                "model" or "reasoning_effort" => value.ValueKind == JsonValueKind.String && value.GetString() is { Length: > 0 and <= 128 },
                "stream" => value.ValueKind is JsonValueKind.True or JsonValueKind.False,
                "max_tokens" or "max_completion_tokens" or "seed" or "n" or "temperature" or "top_p" => value.ValueKind == JsonValueKind.Number,
                "stop" => value.ValueKind == JsonValueKind.String || value.ValueKind == JsonValueKind.Array &&
                    value.EnumerateArray().All(static stop => stop.ValueKind == JsonValueKind.String),
                "stream_options" => value.ValueKind == JsonValueKind.Object && value.EnumerateObject().All(static option =>
                    option.Name == "include_usage" && option.Value.ValueKind is JsonValueKind.True or JsonValueKind.False),
                _ => false,
            };
            if (allowed) continue;
            if (chat && property.Name == "messages" || !chat && property.Name == "prompt") continue;
            if (chat && PrivatePiTextChat.IsDialectField(property))
            {
                piFields = true;
                continue;
            }
            throw WorkloadRefused();
        }
        if (chat)
        {
            if (!root.TryGetProperty("messages", out var messages) || messages.ValueKind != JsonValueKind.Array ||
                messages.GetArrayLength() == 0) throw WorkloadRefused();
            if (!piFields && messages.EnumerateArray().All(IsPlainChatMessage))
                return PrivateDestinationCapability.Chat;
            if (PrivatePiTextChat.IsSupported(root, messages))
                return PrivateDestinationCapability.Chat | PrivateDestinationCapability.PiTextChat;
            throw WorkloadRefused();
        }
        if (!root.TryGetProperty("prompt", out var prompt) || prompt.ValueKind != JsonValueKind.String) throw WorkloadRefused();
        return PrivateDestinationCapability.Text;

        static RouterRequestException WorkloadRefused() => new("policy_capability_unavailable", "the request is outside the qualified private text dialect");
    }

    private static bool IsPlainChatMessage(JsonElement message) =>
        message.ValueKind == JsonValueKind.Object && message.TryGetProperty("content", out var content) &&
        content.ValueKind == JsonValueKind.String && message.TryGetProperty("role", out var role) &&
        role.ValueKind == JsonValueKind.String && role.GetString() is "system" or "user" or "assistant" &&
        message.EnumerateObject().All(static property => property.Name is "content" or "role");
}

internal sealed record ScopedPolicyStatus(long Revision, bool Sensitive,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    OwnedEffectivePolicy? Effective = null);
internal sealed record ScopedEngineStats(string Engine, int Inflight);
internal sealed record ScopedRouterStats(ScopedEngineStats[] Engines, IReadOnlyDictionary<string, int> QueueDepths,
    ThreadStats[] Threads, ScopedPolicyStatus Policy,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    CommercialCapacityStatus? CommercialCapacity = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    CommercialLiabilityStatus? CommercialLiability = null);
