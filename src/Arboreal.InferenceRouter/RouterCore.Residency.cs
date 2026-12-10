namespace Arboreal.InferenceRouter;

public sealed partial class RouterCore
{
    private sealed class ResidencyClaim(RouterTicket ticket, EngineRuntime engine, string model, long epoch,
        long origin, EngineCapability? capability)
    {
        internal readonly RouterTicket Ticket = ticket;
        internal readonly EngineRuntime Engine = engine;
        internal readonly string Model = model;
        internal readonly long Epoch = epoch;
        internal readonly long Origin = origin;
        internal EngineCapability? Capability = capability;
        internal long? SettledAt;
        internal bool HasVerifiedOpenFinish;
    }

    private sealed class ResidencyDomain(ConfigurationGeneration generation, long epoch, TimeSpan window)
    {
        internal readonly ConfigurationGeneration Generation = generation;
        internal readonly long Epoch = epoch;
        internal readonly TimeSpan Window = window;
        internal readonly Dictionary<RouterThread, ResidencyClaim> Claims = [];
        internal ResidencyContest? Contest;
    }

    private sealed record ResidencyContest(QueuedRequest Replacement, long StartedAt);

    private readonly Dictionary<LocalLifecycleGroup, ResidencyDomain> _residency = [];
    private long _residencyRevision;
    private ITimer? _residencyTimer;

    private void NoteResidencyDispatch(QueuedRequest candidate, EngineRuntime engine, string model,
        ConfigurationGeneration generation, LocalLifecycleGroup group, bool claimedToolOffer)
    {
        // The local lease is the authority for shared residency. Configuration and group
        // construction already exclude separately commissioned and injected admission routes.
        if (candidate.Ticket.IsStateless || candidate.Ticket.OwnedPolicy is not null ||
            candidate.Request.Tuning is not null || candidate.LocalLease is not { } lease) return;

        var (resident, epoch) = group.ReadResidency();
        var now = _clock.GetTimestamp();
        var window = TimeSpan.FromMilliseconds(generation.Settings.Engines[engine.Name].ToolContinuationGraceMs);
        if (lease.Cold)
        {
            // The physical lease owns the transition. Its first forward will bind the next published epoch.
            RemoveResidency(group, "resident_replaced");
            epoch++;
        }
        else if (resident != (engine.Name, model)) return;

        // A stale declaration already takes the ordinary admission path in the Pi protocol.
        // It cannot acquire a fallback hold on a route where that protocol handles declarations.
        if (candidate.PiToolRunRequested && candidate.PiToolRun is null && SupportsDeclaredToolPreference(engine)) return;
        if (claimedToolOffer || HasBoundResidencyRun(candidate.Thread, engine, now))
        {
            ReleaseResidencyForToolOffer(group, candidate.Thread);
            return;
        }
        if (!_residency.TryGetValue(group, out var domain))
            _residency.Add(group, domain = new(generation, epoch, window));
        if (domain.Epoch != epoch || !ReferenceEquals(domain.Generation, generation)) return;

        // The rejected replacement keeps its original cutoff and deadline across later admissions.
        var prior = domain.Claims.GetValueOrDefault(candidate.Thread);
        var continuing = prior is not null && MatchesResidency(group, domain, prior) &&
            IsResidencyOpen(prior, domain, now) && IsResidencyReturn(candidate, prior) ? prior : null;
        if (domain.Contest is { } contest &&
            (_clock.GetElapsedTime(contest.StartedAt, now) >= domain.Window ||
             candidate.EnqueuedSeq >= contest.Replacement.EnqueuedSeq && continuing is null)) return;

        var claim = new ResidencyClaim(candidate.Ticket, engine, model, epoch, continuing?.Origin ?? candidate.EnqueuedSeq,
            lease.Cold ? null : engine.Capability)
        {
            HasVerifiedOpenFinish = continuing?.HasVerifiedOpenFinish == true,
        };
        if (prior is not null) AppendResidencyEvent("residency.release", prior, "superseded");
        domain.Claims[candidate.Thread] = claim;
        candidate.Ticket.HasResidencyClaim = true;
        AppendResidencyEvent("residency.claim", claim, "admitted");
        SignalResidencyChanged(now);
    }

    private void BindResidencyForward(QueuedRequest candidate, EngineRuntime engine, string suffix)
    {
        if (!candidate.Ticket.HasResidencyClaim || LocalGroup(engine.Name) is not { } group) return;
        lock (_gate)
        {
            if (!_residency.TryGetValue(group, out var domain) ||
                domain.Claims.GetValueOrDefault(candidate.Thread) is not { } claim ||
                !ReferenceEquals(claim.Ticket, candidate.Ticket)) return;
            if (suffix != "chat/completions")
            {
                ReleaseResidencyClaim(domain, candidate.Thread, claim, "unsupported_request");
                SignalResidencyChanged(_clock.GetTimestamp());
            }
            else
            {
                var (resident, epoch) = group.ReadResidency();
                if (epoch == claim.Epoch && resident == (claim.Engine.Name, claim.Model))
                    claim.Capability ??= engine.Capability;
            }
        }
    }

    private void NoteResidencyEnd(RouterTicket ticket, ReadOnlyMemory<byte> body, string? failure)
    {
        if (!ticket.HasResidencyClaim || ticket.Engine is not { } engineName ||
            LocalGroup(engineName) is not { } group || TicketThread(ticket) is not { } thread) return;

        var finish = failure is not null ? null : ticket.IsStreamingRequest
            ? ticket.StreamObservation?.FinishReason : SemanticStreamObserver.BufferedFinishReason(body);
        lock (_gate)
        {
            if (!_residency.TryGetValue(group, out var domain) ||
                domain.Claims.GetValueOrDefault(thread) is not { } claim || !ReferenceEquals(ticket, claim.Ticket)) return;

            var now = _clock.GetTimestamp();
            if (failure is not null)
                ReleaseResidencyClaim(domain, thread, claim, failure == "cancelled" ? "cancelled" : "failed");
            else if (!MatchesResidency(group, domain, claim))
                ReleaseResidencyClaim(domain, thread, claim, "resident_changed");
            else if (finish is "tool_calls" or "length")
            {
                if (domain.Window == TimeSpan.Zero)
                    ReleaseResidencyClaim(domain, thread, claim, "grace_disabled");
                else
                {
                    claim.SettledAt = now;
                    claim.HasVerifiedOpenFinish = true;
                }
            }
            else
                ReleaseResidencyClaim(domain, thread, claim, finish is null ? "unknown_finish" : finish);
            SignalResidencyChanged(now);
        }
    }

    private bool HasBoundResidencyRun(RouterThread thread, EngineRuntime engine, long now)
    {
        if (_piToolRuns is not { Count: > 0 } runs || !SupportsDeclaredToolPreference(engine)) return false;
        foreach (var run in runs.Values)
            if (run.Binding is { } binding && ReferenceEquals(binding.Thread, thread) && IsPiToolRunCurrent(run, now))
                return true;
        return false;
    }

    private bool SupportsDeclaredToolPreference(EngineRuntime engine) =>
        _scheduler is PrefixAwareScheduler && IsToolContinuationRoute(engine);

    private void ReleaseResidencyForToolOffer(LocalLifecycleGroup group, RouterThread thread, RouterTicket? parent = null)
    {
        if (_residency.GetValueOrDefault(group) is not { } domain ||
            domain.Claims.GetValueOrDefault(thread) is not { } claim ||
            parent is not null && !ReferenceEquals(parent, claim.Ticket)) return;
        ReleaseResidencyClaim(domain, thread, claim, "tool_continuation");
        SignalResidencyChanged(_clock.GetTimestamp());
    }

    private static bool MatchesResidency(LocalLifecycleGroup group, ResidencyDomain domain, ResidencyClaim claim)
    {
        var (resident, epoch) = group.ReadResidency();
        var current = claim.Engine.Capability;
        if (epoch != domain.Epoch || resident != (claim.Engine.Name, claim.Model) ||
            !current.Healthy || current.SwitchingToward is not null || !claim.Engine.CanServeModel(claim.Model, current))
            return false;
        if (claim.Capability?.NativeWatch is { } watched)
            return current.NativeWatch is { Health: NativeLaunchHealth.Eligible } watch && watched == watch;
        return claim.Capability?.SwitchProof is not { } proof || ReferenceEquals(proof, current.SwitchProof);
    }

    private bool IsResidencyOpen(ResidencyClaim claim, ResidencyDomain domain, long now) =>
        ResidencyDeadlineCause(claim, domain, now) is null;

    private string? ResidencyDeadlineCause(ResidencyClaim claim, ResidencyDomain domain, long now)
    {
        if (domain.Contest is { } contest && _clock.GetElapsedTime(contest.StartedAt, now) >= domain.Window)
            return "contested_window";
        return claim.SettledAt is { } settled && _clock.GetElapsedTime(settled, now) >= domain.Window
            ? "idle_window" : null;
    }

    private bool RejectResidencyReplacement(LocalLifecycleGroup group, QueuedRequest candidate, long now)
    {
        if (ReadReplacementResidency(group) is not { } domain) return false;

        var holds = false;
        var expired = false;
        foreach (var (thread, claim) in domain.Claims)
        {
            if (!MatchesResidency(group, domain, claim)) continue;
            // A deadline can cross after the round prunes the group. Record that release at
            // the exact grant so the cold take cannot overwrite its cause.
            if (ResidencyDeadlineCause(claim, domain, now) is { } cause)
            {
                ReleaseResidencyClaim(domain, thread, claim, cause);
                expired = true;
                continue;
            }
            if (ProtectsAgainstReplacement(thread, claim, candidate, now)) holds = true;
        }
        if (holds && domain.Contest is null)
        {
            // Only rejection at an exact grant starts the timer. Subsequent checks leave its origin intact.
            domain.Contest = new(candidate, now);
            ArmResidencyTimer(now);
            SignalDispatch();
        }
        if (expired) SignalResidencyChanged(now);
        return holds;
    }

    // Predecessor checks observe the hold per route without starting a contest or releasing claims.
    private bool IsResidencyReplacementBlocked(RouteProbe probe, QueuedRequest candidate)
    {
        if (!probe.Replacement || probe.Group is not { } group || ReadReplacementResidency(group) is not { } domain)
            return false;

        var now = _clock.GetTimestamp();
        foreach (var (thread, claim) in domain.Claims)
            if (MatchesResidency(group, domain, claim) && IsResidencyOpen(claim, domain, now) &&
                ProtectsAgainstReplacement(thread, claim, candidate, now)) return true;
        return false;
    }

    private ResidencyDomain? ReadReplacementResidency(LocalLifecycleGroup group) =>
        _residency.GetValueOrDefault(group) is { } domain &&
        ReferenceEquals(domain.Generation, CurrentGeneration) && domain.Window != TimeSpan.Zero ? domain : null;

    private bool ProtectsAgainstReplacement(RouterThread thread, ResidencyClaim claim, QueuedRequest candidate, long now) =>
        !ReferenceEquals(thread, candidate.Thread) && claim.Origin < candidate.EnqueuedSeq &&
        !HasBoundResidencyRun(thread, claim.Engine, now) && ReadToolOffer(claim.Engine, thread) is null;

    private RouterTicket? ReadResidencyContestReplacement(LocalLifecycleGroup group) =>
        ReadReplacementResidency(group)?.Contest?.Replacement.Ticket;

    private RouterTicket? ReadAcceptedResidencyReplacement(LocalLifecycleGroup group) =>
        ReadResidencyContestReplacement(group) is { } replacement &&
        ReferenceEquals(group.ReadDrainInterest().Owner, replacement) ? replacement : null;

    private bool CanUseContestedResident(LocalLifecycleGroup group, QueuedRequest request, EngineRuntime engine, string model)
    {
        if (_residency.GetValueOrDefault(group) is not { Contest: { } contest } domain ||
            request.EnqueuedSeq < contest.Replacement.EnqueuedSeq ||
            !ReferenceEquals(domain.Generation, CurrentGeneration) || group.ReadResidency().Epoch != domain.Epoch ||
            contest.Replacement.Ticket.State != TicketState.Queued || ReadQueueEnd(contest.Replacement) is not null ||
            _clock.GetElapsedTime(contest.StartedAt) >= domain.Window) return true;

        var cutoff = contest.Replacement.EnqueuedSeq;
        if (IsResidentContinuation(group, request, engine, model, cutoff) ||
            ReadToolOffer(engine, request.Thread) is { } offer && offer.ChainOrigin < cutoff &&
            MatchesToolOffer(offer, request, engine, model, requiresSwitch: false)) return true;
        // The cold ticket may already have been vetoed in this dispatch round. Keep its
        // cutoff through final release while it waits for the next exact grant attempt.
        if (!ReferenceEquals(request, contest.Replacement) || domain.Claims.Count != 0) return false;

        // The same ticket can still use a fitting resident route after its blockers clear.
        // An older strict offer can take over during physical cleanup.
        if (_toolContinuationDomains?.GetValueOrDefault(group) is not { } tools) return true;
        var now = _clock.GetTimestamp();
        foreach (var current in tools.Offers.Values)
            if (current.ChainOrigin < cutoff && IsCurrentToolOffer(current, now)) return false;
        return true;
    }

    private bool IsResidentContinuation(LocalLifecycleGroup group, QueuedRequest request, EngineRuntime engine, string model, long cutoff)
    {
        if (_residency.GetValueOrDefault(group) is not { } domain ||
            !ReferenceEquals(domain.Generation, CurrentGeneration) ||
            domain.Claims.GetValueOrDefault(request.Thread) is not { } claim ||
            !ReferenceEquals(claim.Engine, engine) || claim.Model != model || claim.Origin >= cutoff ||
            !MatchesResidency(group, domain, claim) || !IsResidencyOpen(claim, domain, _clock.GetTimestamp())) return false;
        return IsResidencyReturn(request, claim);
    }

    private static bool IsResidencyReturn(QueuedRequest request, ResidencyClaim claim)
    {
        if (claim.HasVerifiedOpenFinish) return true;
        request.HasResidencyToolTail ??= ToolContinuationTranscript.HasToolTail(request.Request.Body);
        return request.HasResidencyToolTail == true;
    }

    private void RetireResidencyInterest(QueuedRequest request)
    {
        foreach (var domain in _residency.Values)
            if (ReferenceEquals(domain.Contest?.Replacement, request))
            {
                domain.Contest = null;
                SignalResidencyChanged(_clock.GetTimestamp());
            }
    }

    private void PruneResidency(ConfigurationGeneration generation)
    {
        if (_residency.Count == 0) return;
        var changed = false;
        var now = _clock.GetTimestamp();
        foreach (var (group, domain) in _residency)
        {
            if (!ReferenceEquals(generation, domain.Generation))
            {
                RemoveResidency(group, "configuration_changed");
                changed = true;
                continue;
            }

            var (_, epoch) = group.ReadResidency();
            if (epoch > domain.Epoch)
            {
                RemoveResidency(group, "resident_changed");
                changed = true;
                continue;
            }
            foreach (var (thread, claim) in domain.Claims)
            {
                var cause = epoch == domain.Epoch && !MatchesResidency(group, domain, claim) ? "resident_changed" :
                    HasBoundResidencyRun(thread, claim.Engine, now) ? "declared_run" :
                    ResidencyDeadlineCause(claim, domain, now);
                if (cause is null) continue;
                ReleaseResidencyClaim(domain, thread, claim, cause);
                changed = true;
            }
            if (domain.Contest is { } contest && (contest.Replacement.Ticket.State != TicketState.Queued ||
                ReadQueueEnd(contest.Replacement) is not null))
            {
                domain.Contest = null;
                changed = true;
            }
            if (domain.Claims.Count == 0 && domain.Contest is null) _residency.Remove(group);
        }

        if (changed) SignalResidencyChanged(now);
        else ArmResidencyTimer(now);
    }

    private void ArmResidencyTimer(long now)
    {
        var earliest = Timeout.InfiniteTimeSpan;
        foreach (var domain in _residency.Values)
        {
            if (domain.Contest is { } contest)
                Include(domain.Window - _clock.GetElapsedTime(contest.StartedAt, now));
            foreach (var claim in domain.Claims.Values)
                if (claim.SettledAt is { } settled) Include(domain.Window - _clock.GetElapsedTime(settled, now));
        }
        if (_residencyTimer is { } timer) timer.Change(earliest, Timeout.InfiniteTimeSpan);
        else if (earliest != Timeout.InfiniteTimeSpan)
            _residencyTimer ??= _clock.CreateTimer(static state => ((RouterCore)state!).ResidencyDeadlineReached(), this,
                earliest, Timeout.InfiniteTimeSpan);

        void Include(TimeSpan remaining)
        {
            if (remaining > TimeSpan.Zero && (earliest == Timeout.InfiniteTimeSpan || remaining < earliest))
                earliest = remaining;
        }
    }

    private void ResidencyDeadlineReached()
    {
        Interlocked.Increment(ref _residencyRevision);
        SignalDispatch();
    }

    private void SignalResidencyChanged(long now)
    {
        ArmResidencyTimer(now);
        ResidencyDeadlineReached();
    }

    private void CloseResidency()
    {
        _residencyTimer?.Dispose();
        _residencyTimer = null;
        _residency.Clear();
    }

    private void RemoveResidency(LocalLifecycleGroup group, string cause)
    {
        if (!_residency.Remove(group, out var domain)) return;
        foreach (var claim in domain.Claims.Values) AppendResidencyEvent("residency.release", claim, cause);
    }

    private void ReleaseResidencyClaim(ResidencyDomain domain, RouterThread thread, ResidencyClaim claim, string cause)
    {
        domain.Claims.Remove(thread);
        AppendResidencyEvent("residency.release", claim, cause);
    }

    private void AppendResidencyEvent(string kind, ResidencyClaim claim, string cause) =>
        _events.Append(new RouterEvent
        {
            Kind = kind, ThreadId = claim.Ticket.ThreadId, TicketId = claim.Ticket.Id,
            Engine = claim.Engine.Name, Model = claim.Model, Reason = cause,
        });
}
