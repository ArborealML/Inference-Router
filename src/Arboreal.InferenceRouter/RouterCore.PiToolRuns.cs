namespace Arboreal.InferenceRouter;

public sealed partial class RouterCore
{
    private const int MaxPiToolRuns = 4096;
    private static readonly TimeSpan s_unboundPiToolRunLifetime = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan s_boundPiToolRunLifetime = TimeSpan.FromHours(1);
    private Dictionary<Guid, PiToolRun>? _piToolRuns;
    private long _nextPiToolRun;
    internal enum PiToolRunEndReason { UserCancelled, Settled, Superseded }

    // A registration can end before the first request binds. The handle is never issued again.
    internal sealed class PiToolRun(string threadId, long openedAt, long sequence)
    {
        internal readonly string ThreadId = threadId;
        internal readonly long OpenedAt = openedAt;
        internal readonly long Sequence = sequence;
        internal (RouterThread Thread, long At)? Binding;
        internal bool Ended;
    }

    internal Guid? OpenPiToolRun(string threadId)
    {
        lock (_gate)
        {
            if (_closing || _shutdownToken.IsCancellationRequested) return null;
            var now = _clock.GetTimestamp();
            var runs = _piToolRuns ??= [];
            foreach (var (id, expired) in runs)
            {
                if (IsPiToolRunCurrent(expired, now)) continue;
                runs.Remove(id);
                CensorPiToolReturnSample(expired, now);
            }
            if (runs.Count == MaxPiToolRuns) return null;

            var capability = Guid.NewGuid();
            runs.Add(capability, new(threadId, now, ++_nextPiToolRun));
            return capability;
        }
    }

    private PiToolRun? BindPiToolRun(Guid? capability, string? threadId, RouterThread thread)
    {
        if (capability is not { } id || threadId is null || _piToolRuns?.GetValueOrDefault(id) is not { } run ||
            !string.Equals(run.ThreadId, threadId, StringComparison.Ordinal)) return null;
        var now = _clock.GetTimestamp();
        if (!IsPiToolRunCurrent(run, now)) return null;
        if (run.Binding is { } bound) return ReferenceEquals(bound.Thread, thread) ? run : null;
        run.Binding = (thread, now);
        return run;
    }

    internal void EndPiToolRun(string threadId, Guid capability, PiToolRunEndReason reason)
    {
        lock (_gate)
        {
            if (_piToolRuns?.GetValueOrDefault(capability) is not { } run ||
                !string.Equals(run.ThreadId, threadId, StringComparison.Ordinal)) return;

            var now = _clock.GetTimestamp();
            _piToolRuns.Remove(capability);
            if (IsPiToolRunCurrent(run, now)) ToolContinuationMetrics.RecordPiRunEnd(reason);
            run.Ended = true;
            CensorPiToolReturnSample(run, now);
            if (_toolContinuationDomains is not { } domains) return;
            foreach (var domain in domains.Values)
                if (run.Binding is { } binding && domain.Offers.GetValueOrDefault(binding.Thread) is { } offer &&
                    ReferenceEquals(offer.Run, run))
                    EndToolOffer(domain, offer, now);
        }
    }

    private bool IsPiToolRunCurrent(PiToolRun run, long now) => !run.Ended && (run.Binding is { } bound
        ? _clock.GetElapsedTime(bound.At, now) < s_boundPiToolRunLifetime
        : _clock.GetElapsedTime(run.OpenedAt, now) < s_unboundPiToolRunLifetime);

    private bool IsCurrentToolLineage(RouterThread thread, PiToolRun? run, long lineage, long now) =>
        thread.ToolContinuationLineage == lineage && (run is null || IsPiToolRunCurrent(run, now));
}
