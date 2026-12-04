namespace Arboreal.InferenceRouter;

/// <summary>One frozen physical-group scheduling comparison from the ordinary event feed.</summary>
public sealed record GroupSchedulingObservation(string Group, string Mode, string Phase, string Outcome,
    int CohortSize, int CandidateCount, int TransitionSamples, int WorkSamples, int ToolSamples, int CensoredToolSamples,
    GroupSchedulingEstimate[] Estimates, double? BaselineKeepProbability = null, double? MeasuredKeepProbability = null,
    bool? BaselineWouldKeep = null, bool? MeasuredWouldKeep = null);

/// <summary>Expected cohort completion times from one candidate first target, in seconds.</summary>
public sealed record GroupSchedulingEstimate(string Engine, string Model, double LastSeconds, double MeanSeconds);

internal readonly record struct GroupWorkItem(PhysicalTimingRoute Route, UsefulWorkMode Mode, long PromptTokens);

internal readonly record struct GroupToolOpportunity(GroupWorkItem Work, TimeSpan Elapsed, TimeSpan HoldLimit,
    TimeSpan NoReturnHold, bool CanReuse);

internal sealed class MeasuredGroupScheduling(PhysicalTimingSnapshot snapshot)
{
    internal const int CohortLimit = 64;
    private const int MinimumSamples = 3;
    private const int PhaseSampleLimit = 5;
    private const int ToolSampleLimit = 16;

    private readonly Dictionary<(PhysicalTimingRoute Source, PhysicalTimingRoute Target), double?> _transitions = [];
    private readonly Dictionary<(PhysicalTimingRoute Route, UsefulWorkMode Mode), WorkSample[]> _work = [];
    private int _transitionSamples;
    private int _workSamples;
    private int _toolSamples;
    private int _censored;

    private readonly record struct WorkSample(double PrefillSecondsPerToken, double ServiceSeconds, long Reused);
    private readonly record struct Scenario(double Weight, double? Arrival);
    private readonly record struct Work(double ColdSeconds, double WarmSeconds);
    private readonly record struct Score(double Last, double Mean);

    internal GroupSchedulingObservation Compare(PhysicalTimingRoute resident, List<GroupWorkItem> items, GroupToolOpportunity? opportunity,
        string mode)
    {
        var phase = opportunity is null ? "queued" : "tool_continuation";
        var estimates = Calculate(resident, items, opportunity);
        return new(resident.Group, mode, phase, estimates.Length == 0 ? "insufficient_evidence" : "compared",
            items.Count + (opportunity is null ? 0 : 1), estimates.Length, _transitionSamples, _workSamples, _toolSamples, _censored, estimates);
    }

    private GroupSchedulingEstimate[] Calculate(PhysicalTimingRoute resident, List<GroupWorkItem> items, GroupToolOpportunity? opportunity)
    {
        if (snapshot.PersistenceError) return [];
        var batches = new Dictionary<PhysicalTimingRoute, List<Work>> { [resident] = [] };
        var targets = new List<PhysicalTimingRoute> { resident };
        foreach (var item in items)
        {
            if (EstimateWork(item, reuse: false) is not { } work) return [];
            if (!batches.TryGetValue(item.Route, out var batch))
            {
                batches.Add(item.Route, batch = []);
                targets.Add(item.Route);
            }
            batch.Add(work);
        }

        Work? tool = null;
        Scenario[] scenarios = [new(1, null)];
        if (opportunity is { } pending)
        {
            if (EstimateWork(pending.Work, pending.CanReuse) is not { } predicted) return [];
            tool = predicted;
            scenarios = ToolScenarios(resident, pending.Elapsed);
            if (scenarios.Length == 0) return [];
        }

        var routes = targets.ToArray();
        var estimates = new GroupSchedulingEstimate[routes.Length];
        for (var first = 0; first < routes.Length; first++)
        {
            double last = 0, mean = 0;
            foreach (var scenario in scenarios)
            {
                if (Simulate(resident, routes, batches, first, tool, opportunity, scenario.Arrival) is not { } score) return [];
                last += scenario.Weight * score.Last;
                mean += scenario.Weight * score.Mean;
            }
            estimates[first] = new(routes[first].Engine, routes[first].Model, last, mean);
        }
        return estimates;
    }

    private Score? Simulate(PhysicalTimingRoute resident, PhysicalTimingRoute[] routes,
        Dictionary<PhysicalTimingRoute, List<Work>> batches, int first, Work? tool,
        GroupToolOpportunity? pending, double? arrival)
    {
        Span<double> lanes = stackalloc double[CohortLimit];
        var current = resident;
        double time = 0, total = 0;
        var toolPending = tool is not null && arrival is not null;
        var count = toolPending ? 1 : 0;

        // The first target changes between alternatives. The remaining batches have one fixed order.
        for (var step = -1; step < routes.Length; step++)
        {
            if (step == first) continue;
            var route = routes[step < 0 ? first : step];
            var batch = batches[route];
            var offerFirst = step < 0 && route == resident && pending is not null;
            var arrivalInBatch = toolPending && route == resident &&
                (arrival <= time || offerFirst && arrival <= pending!.Value.HoldLimit.TotalSeconds);
            if (batch.Count == 0 && !arrivalInBatch && !offerFirst) continue;

            if (route != current)
            {
                if (TransitionSeconds(current, route) is not { } transition) return null;
                time += transition;
            }

            var laneCount = Math.Min(route.AdmissionLanes!.Value, CohortLimit);
            var batchLanes = lanes[..laneCount];
            batchLanes.Fill(time);
            // A return can use the incumbent cache only before another resident job takes that lane.
            var toolCanReuse = offerFirst;
            for (var i = 0; i < batch.Count; i++)
            {
                if (arrivalInBatch && arrival <= Earliest(batchLanes))
                {
                    total += FinishWork(batchLanes, arrival!.Value, toolCanReuse ? tool!.Value.WarmSeconds : tool!.Value.ColdSeconds);
                    arrivalInBatch = false;
                    toolPending = false;
                }
                total += FinishWork(batchLanes, time, batch[i].ColdSeconds);
                toolCanReuse = false;
            }
            if (arrivalInBatch || toolPending && route == resident && arrival <= Latest(batchLanes))
            {
                total += FinishWork(batchLanes, arrival!.Value, toolCanReuse ? tool!.Value.WarmSeconds : tool!.Value.ColdSeconds);
                toolPending = false;
            }
            count += batch.Count;
            time = Latest(batchLanes);
            if (offerFirst && toolPending)
                time = Math.Max(time, pending!.Value.HoldLimit.TotalSeconds);
            else if (offerFirst && arrival is null)
                time = Math.Max(time, pending!.Value.NoReturnHold.TotalSeconds);
            current = route;
        }

        if (toolPending)
        {
            // There is no switch to a target whose only remaining work has yet to arrive.
            time = Math.Max(time, arrival!.Value);
            if (current != resident)
            {
                if (TransitionSeconds(current, resident) is not { } transition) return null;
                time += transition;
            }
            time += tool!.Value.ColdSeconds;
            total += time;
        }
        return new(time, total / count);
    }

    private static double Earliest(ReadOnlySpan<double> lanes)
    {
        var result = lanes[0];
        foreach (var lane in lanes[1..]) result = Math.Min(result, lane);
        return result;
    }

    private static double Latest(ReadOnlySpan<double> lanes)
    {
        var result = lanes[0];
        foreach (var lane in lanes[1..]) result = Math.Max(result, lane);
        return result;
    }

    private static double FinishWork(Span<double> lanes, double arrival, double duration)
    {
        var index = 0;
        for (var i = 1; i < lanes.Length; i++)
            if (lanes[i] < lanes[index]) index = i;
        var finish = Math.Max(lanes[index], arrival) + duration;
        lanes[index] = finish;
        return finish;
    }

    private double? TransitionSeconds(PhysicalTimingRoute source, PhysicalTimingRoute target)
    {
        if (_transitions.TryGetValue((source, target), out var cached)) return cached;
        Span<double> values = stackalloc double[PhaseSampleLimit];
        var count = 0;
        for (var i = snapshot.Transitions.Length - 1; i >= 0 && count < values.Length; i--)
        {
            var row = snapshot.Transitions[i];
            if (row.Source != source || row.Target != target || row.Outcome != PhysicalTimingOutcome.Complete || !row.VerifiedFresh ||
                row.ActivationToReady is not { Outcome: PhysicalTimingOutcome.Complete } activation ||
                source.Engine != target.Engine && row.SiblingStops <= 0) continue;
            values[count++] = activation.Elapsed.TotalSeconds;
        }
        _transitionSamples += count;
        double? estimate = count < MinimumSamples ? null : Median(values[..count]);
        _transitions.Add((source, target), estimate);
        return estimate;
    }

    private Work? EstimateWork(GroupWorkItem item, bool reuse)
    {
        if (!_work.TryGetValue((item.Route, item.Mode), out var samples))
        {
            var values = new List<WorkSample>(PhaseSampleLimit);
            for (var i = snapshot.UsefulWork.Length - 1; i >= 0 && values.Count < PhaseSampleLimit; i--)
            {
                var row = snapshot.UsefulWork[i];
                if (row.Route != item.Route || row.Mode != item.Mode || row.Outcome != PhysicalTimingOutcome.Complete ||
                    !row.VerifiedResident || row.Prefill is not { } prefill ||
                    row.Mode == UsefulWorkMode.Streaming && row.RelayBackpressure != false ||
                    row.ForwardToEnd is not { } elapsed || elapsed < prefill || elapsed <= TimeSpan.Zero ||
                    row.ProcessedPromptTokens is not > 0 || row.ReusedPromptTokens is not >= 0 ||
                    row.ProcessedPromptTokens > item.Route.ContextWindow || row.ReusedPromptTokens > item.Route.ContextWindow - row.ProcessedPromptTokens)
                    continue;
                values.Add(new(prefill.TotalSeconds / row.ProcessedPromptTokens.Value, (elapsed - prefill).TotalSeconds,
                    row.Transition is null ? row.ReusedPromptTokens.Value : 0));
            }
            _workSamples += values.Count;
            samples = values.ToArray();
            _work.Add((item.Route, item.Mode), samples);
        }
        if (samples.Length < MinimumSamples) return null;
        Span<double> cold = stackalloc double[samples.Length];
        Span<double> warm = stackalloc double[samples.Length];
        for (var i = 0; i < samples.Length; i++)
        {
            var sample = samples[i];
            cold[i] = sample.ServiceSeconds + sample.PrefillSecondsPerToken * item.PromptTokens;
            warm[i] = !reuse ? cold[i] : sample.ServiceSeconds + sample.PrefillSecondsPerToken *
                Math.Max(0, item.PromptTokens - sample.Reused);
        }
        return new(Median(cold), Median(warm));
    }

    private Scenario[] ToolScenarios(PhysicalTimingRoute resident, TimeSpan elapsed)
    {
        var observations = snapshot.ToolReturns.Reverse()
            .Where(row => row.Route == resident && row.Elapsed > elapsed && row.Elapsed <= PhysicalTimingHistory.ToolReturnWindow &&
                row.Outcome is ToolReturnOutcome.Returned or ToolReturnOutcome.Censored)
            .Take(ToolSampleLimit)
            .OrderBy(static row => row.Elapsed)
            .ToArray();
        _toolSamples = observations.Length;
        _censored = observations.Count(static row => row.Outcome == ToolReturnOutcome.Censored);
        if (_toolSamples < MinimumSamples || _toolSamples == _censored) return [];

        // Conditional survival over opportunities still at risk. A censor only removes a row from
        // the risk set. Probability left after the last observed return represents no observed return.
        var risk = observations.Length;
        var survival = 1d;
        var scenarios = new List<Scenario>(risk + 1);
        var i = 0;
        while (i < observations.Length)
        {
            var at = observations[i].Elapsed;
            var group = 0;
            var returns = 0;
            do
            {
                if (observations[i].Outcome == ToolReturnOutcome.Returned) returns++;
                group++;
                i++;
            } while (i < observations.Length && observations[i].Elapsed == at);
            if (returns != 0)
            {
                var weight = survival * returns / risk;
                scenarios.Add(new(weight, (at - elapsed).TotalSeconds));
                survival -= weight;
            }
            risk -= group;
        }
        if (survival > 0) scenarios.Add(new(survival, null));
        return scenarios.ToArray();
    }

    private static double Median(Span<double> values)
    {
        values.Sort();
        var middle = values.Length / 2;
        return values.Length % 2 == 0 ? (values[middle - 1] + values[middle]) / 2 : values[middle];
    }

    internal static int BestIndex(GroupSchedulingObservation observation, int start = 0)
    {
        var estimates = observation.Estimates;
        if (estimates.Length <= start) return -1;
        var index = start;
        for (var i = start + 1; i < estimates.Length; i++)
        {
            var candidate = estimates[i];
            var best = estimates[index];
            const double tieSeconds = 0.000001;
            if (candidate.LastSeconds < best.LastSeconds - tieSeconds ||
                Math.Abs(candidate.LastSeconds - best.LastSeconds) <= tieSeconds && candidate.MeanSeconds < best.MeanSeconds - tieSeconds)
                index = i;
        }
        return index;
    }
}
