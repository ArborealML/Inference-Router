namespace Arboreal.InferenceRouter;

public sealed partial class RouterCore
{
    private readonly PhysicalTimingHistory? _physicalTiming;
    private Dictionary<RouterThread, PendingToolReturn>? _toolReturnSamples;
    private ITimer? _toolReturnSampleTimer;

    private sealed record PendingToolReturn(PhysicalTimingRoute Route, string RequestedModel, long SettledAt,
        string Compatibility, ToolContinuationTranscript.Candidate Evidence, PiToolRun? Run, long Lineage);

    internal PhysicalTimingSnapshot ReadPhysicalTimingPrediction() =>
        _physicalTiming?.Snapshot() ?? new([], [], []);

    private PhysicalUsefulWork? ObservePhysicalForward(QueuedRequest request, EngineRuntime engine, SwitchServingProof? proof,
        CancellationToken ct)
    {
        var ticket = request.Ticket;
        if (_physicalTiming is not { } history || ticket.OwnedPolicy is not null || request.Request.Tuning is not null ||
            request.MeasurementCompatibility is not { } compatible ||
            LocalGroup(engine.Name) is not { } group || proof is null)
        {
            engine.ObserveFirstForward(proof, ticket.DispatchModel, ct);
            return null;
        }
        var at = _clock.GetTimestamp();
        if (!engine.ObserveVerifiedForward(proof, ticket.DispatchModel, at, out var first, ct)) return null;
        var association = first ? history.ClaimFirstForward(proof.Attempt, compatible) : null;
        var route = new PhysicalTimingRoute(group.Name, engine.Name,
            proof.Target.CanonicalModel, proof.Target.EffectiveProfile).WithCapacity(engine.ReadDispatchObservation());
        var work = new PhysicalUsefulWork(route, at,
            association?.Id, association is { } value ? _clock.GetElapsedTime(value.ReadyAt, at) : null,
            compatible, proof.NativeLaunch is not null, proof.Version);
        return ticket.AttachUsefulWork(work) ? work : null;
    }

    internal sealed record PhysicalUsefulWork(PhysicalTimingRoute Route, long ForwardedAt,
        Guid? Transition, TimeSpan? ReadyToForward, string Compatibility, bool VerifiedResident, long ReadinessVersion)
    {
        internal HttpResponseMessage? Response;
        internal InferenceWorkEvidence Evidence;
        internal PhysicalTimingOutcome StreamOutcome;
    }

    private void SettlePhysicalUsefulWork(RouterTicket ticket, TicketState terminal, PhysicalUsefulWork? expected = null)
    {
        if (_physicalTiming is not { } history || ticket.TakeUsefulWork(expected) is not { } observation) return;
        var at = _clock.GetTimestamp();
        var outcome = terminal switch
        {
            TicketState.Cancelled => PhysicalTimingOutcome.Cancelled,
            TicketState.Failed => PhysicalTimingOutcome.Failed,
            _ when ticket.IsStreamingRequest => observation.StreamOutcome,
            _ => observation.Evidence.SeenSemantic ? PhysicalTimingOutcome.Complete : PhysicalTimingOutcome.Unknown,
        };
        var work = observation.Work;
        var evidence = observation.Evidence;
        var endedAt = evidence.UpstreamEndedAt is { } end && end >= work.ForwardedAt ? end : at;
        history.AddUsefulWork(new(work.Transition, work.Route, _clock.GetUtcNow(),
            ticket.IsStreamingRequest ? UsefulWorkMode.Streaming : UsefulWorkMode.Buffered, outcome,
            work.ReadyToForward, evidence.FirstPrefillAt is { } prefill && prefill >= work.ForwardedAt
                ? _clock.GetElapsedTime(work.ForwardedAt, prefill) : null,
            evidence.FirstSemanticAt is { } first && first >= work.ForwardedAt
                ? _clock.GetElapsedTime(work.ForwardedAt, first) : null,
            _clock.GetElapsedTime(work.ForwardedAt, endedAt), evidence.Prefill, evidence.ProcessedPromptTokens,
            evidence.ReusedPromptTokens, evidence.OutputTokens, !ticket.IsStreamingRequest && evidence.SeenSemantic,
            work.VerifiedResident, work.ReadinessVersion, ticket.HttpDelivery?.BackpressureObserved == true), work.Compatibility);
    }

    private void RegisterToolReturnSample(QueuedRequest parent, ToolContinuationAttempt attempt)
    {
        if (_physicalTiming is null || attempt.Generation.Settings.Scheduler.MeasurementCompatibility is not { } compatible ||
            attempt.Evidence is not { } evidence || attempt.Resident is not { } resident ||
            attempt.SettledAt is not { } settledAt ||
            parent.Ticket.Engine is not { } engineName || !attempt.Generation.Engines.TryGetValue(engineName, out var engine)) return;
        var now = settledAt;
        var model = parent.Ticket.DispatchModel;
        var route = new PhysicalTimingRoute(LocalGroup(engineName)?.Name ?? engineName, engineName, model,
            resident.SwitchProof?.Target.EffectiveProfile ?? engine.ActiveProfile).WithCapacity(engine.ReadDispatchObservation());
        lock (_gate)
        {
            if (_closing || !IsCurrentToolLineage(parent.Thread, attempt.Run, attempt.Lineage, _clock.GetTimestamp()) ||
                _physicalTiming.Compatibility != compatible) return;
            var samples = _toolReturnSamples ??= [];
            if (samples.Remove(parent.Thread, out var prior)) RecordToolReturn(prior, now, ToolReturnOutcome.Censored);
            if (samples.Count == PhysicalTimingHistory.ToolOpportunityLimit)
            {
                var oldest = samples.First();
                foreach (var entry in samples)
                    if (entry.Value.SettledAt < oldest.Value.SettledAt) oldest = entry;
                samples.Remove(oldest.Key);
                RecordToolReturn(oldest.Value, now, ToolReturnOutcome.Censored);
            }
            samples.Add(parent.Thread, new(route, parent.Ticket.Model, now, compatible, evidence, attempt.Run, attempt.Lineage));

            // An early pipelined child can already be published when the parent settles.
            // It proves a match without establishing a natural elapsed return duration.
            if (_queues.TryGetValue(parent.Ticket.Model, out var queue))
                _ = queue.HasCompetitor(child => !child.Ticket.PendingEnqueuePublication &&
                    ReferenceEquals(child.Thread, parent.Thread) && MatchToolReturnSample(child));
            ArmToolReturnSampleTimer(now);
        }
    }

    // Router gate held. This measures the accepted enqueue, independently of the lane offer.
    private bool MatchToolReturnSample(QueuedRequest child)
    {
        if (_toolReturnSamples is not { } samples || !samples.TryGetValue(child.Thread, out var parent) ||
            child.CallerToken.IsCancellationRequested || !CanContinueTools(child) ||
            child.PiToolRunRequested && child.PiToolRun is null || !ReferenceEquals(parent.Run, child.PiToolRun) ||
            !IsCurrentToolLineage(child.Thread, parent.Run, parent.Lineage, _clock.GetTimestamp()) ||
            !string.Equals(child.Ticket.Model, parent.RequestedModel, StringComparison.OrdinalIgnoreCase)) return false;
        if (!child.ToolContinuationParsed)
        {
            child.ToolContinuationInput = ToolContinuationTranscript.Continuation(child.Request.Body);
            child.ToolContinuationParsed = true;
        }
        if (!ToolContinuationTranscript.Matches(child.ToolContinuationInput, parent.Evidence, parent.Run is not null)) return false;

        samples.Remove(child.Thread);
        var arrived = child.EnqueuedAtTimestamp;
        var elapsed = arrived >= parent.SettledAt ? _clock.GetElapsedTime(parent.SettledAt, arrived) : TimeSpan.Zero;
        var outcome = arrived < parent.SettledAt ? ToolReturnOutcome.ArrivedBeforeSettlement :
            elapsed <= MaximumToolReturnTime(parent) ? ToolReturnOutcome.Returned : ToolReturnOutcome.Censored;
        RecordToolReturn(parent, arrived, outcome);
        return true;
    }

    private void RecordToolReturn(PendingToolReturn sample, long observedAt, ToolReturnOutcome outcome)
    {
        var elapsed = observedAt < sample.SettledAt ? TimeSpan.Zero : _clock.GetElapsedTime(sample.SettledAt, observedAt);
        var maximum = MaximumToolReturnTime(sample);
        _physicalTiming!.AddToolReturn(new(sample.Route, _clock.GetUtcNow(), outcome,
            elapsed <= maximum ? elapsed : maximum), sample.Compatibility);
    }

    // Timings measure a valid opportunity, even when the preference is disabled.
    // Returning on another run, or after the original run ended, cannot complete it.
    private void CensorPiToolReturnSample(PiToolRun run, long now)
    {
        if (run.Binding is not { } binding || _toolReturnSamples is not { } samples ||
            !samples.TryGetValue(binding.Thread, out var sample) || !ReferenceEquals(sample.Run, run)) return;
        samples.Remove(binding.Thread);
        RecordToolReturn(sample, now, ToolReturnOutcome.Censored);
        ArmToolReturnSampleTimer(now);
    }

    private void CensorToolReturnOnNewLineage(RouterThread thread)
    {
        if (_toolReturnSamples is not { } samples || !samples.Remove(thread, out var sample)) return;
        var now = _clock.GetTimestamp();
        RecordToolReturn(sample, now, ToolReturnOutcome.Censored);
        ArmToolReturnSampleTimer(now);
    }

    private TimeSpan MaximumToolReturnTime(PendingToolReturn sample)
    {
        if (sample.Run?.Binding is not { } binding) return PhysicalTimingHistory.ToolReturnWindow;
        var runRemaining = s_boundPiToolRunLifetime - _clock.GetElapsedTime(binding.At, sample.SettledAt);
        return runRemaining < PhysicalTimingHistory.ToolReturnWindow ? runRemaining : PhysicalTimingHistory.ToolReturnWindow;
    }

    private void ExpireToolReturnSamples()
    {
        lock (_gate)
        {
            if (_closing || _toolReturnSamples is not { } samples) return;
            var now = _clock.GetTimestamp();
            foreach (var (thread, sample) in samples)
            {
                if (_clock.GetElapsedTime(sample.SettledAt, now) < MaximumToolReturnTime(sample)) continue;
                samples.Remove(thread);
                RecordToolReturn(sample, now, ToolReturnOutcome.Censored);
            }
            ArmToolReturnSampleTimer(now);
        }
    }

    private void ArmToolReturnSampleTimer(long now)
    {
        var earliest = Timeout.InfiniteTimeSpan;
        if (_toolReturnSamples is { Count: > 0 } samples)
        {
            foreach (var sample in samples.Values)
            {
                var remaining = MaximumToolReturnTime(sample) - _clock.GetElapsedTime(sample.SettledAt, now);
                if (remaining <= TimeSpan.Zero)
                {
                    earliest = TimeSpan.Zero;
                    break;
                }
                if (earliest == Timeout.InfiniteTimeSpan || remaining < earliest) earliest = remaining;
            }
        }
        if (_toolReturnSampleTimer is { } timer) timer.Change(earliest, Timeout.InfiniteTimeSpan);
        else if (earliest != Timeout.InfiniteTimeSpan)
            _toolReturnSampleTimer ??= _clock.CreateTimer(static state => ((RouterCore)state!).ExpireToolReturnSamples(),
                this, earliest, Timeout.InfiniteTimeSpan);
    }

    private void CloseToolReturnSamples()
    {
        _toolReturnSampleTimer?.Dispose();
        _toolReturnSampleTimer = null;
        if (_toolReturnSamples is not { } samples) return;
        var now = _clock.GetTimestamp();
        foreach (var sample in samples.Values) RecordToolReturn(sample, now, ToolReturnOutcome.Censored);
        samples.Clear();
    }
}
