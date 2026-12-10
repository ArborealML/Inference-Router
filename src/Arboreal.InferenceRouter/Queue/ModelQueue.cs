namespace Arboreal.InferenceRouter;

/// <summary>One queued request with scheduler metadata.</summary>
public sealed class QueuedRequest
{
    internal static readonly TimeSpan DefaultOrdinaryQueueTime = TimeSpan.FromHours(1);
    internal static readonly TimeSpan DefaultProtectedQueueTime = TimeSpan.FromMinutes(5);
    private PrioritizedRequest _priorityNode = null!;
    internal IReadOnlyDictionary<ModelRoute, CommercialRouteOffer>? CommercialService { get; init; }
    internal Dictionary<ModelRoute, string>? CommercialRefusals { get; set; }
    internal CommercialCapacity.Attempt? CommercialAttempt { get; set; }
    internal bool ReservedSwitch { get; set; }
    internal RouterCore.ToolContinuationAttempt? ToolContinuationAttempt { get; set; }
    internal bool PiToolRunRequested { get; init; }
    internal RouterCore.PiToolRun? PiToolRun { get; init; }
    internal bool ToolContinuationParsed { get; set; }
    internal bool? HasResidencyToolTail { get; set; }
    internal long? ToolChainOrigin { get; set; }
    internal long ChainOrigin => ToolChainOrigin ?? EnqueuedSeq;
    internal string? MeasurementCompatibility { get; set; }
    internal ToolContinuationTranscript.Candidate? ToolContinuationInput { get; set; }
    internal bool UsesPreferredProfile { get; set; }
    internal bool ReservedProfileUse { get; set; }
    internal ServingProfile? PreferredColdTarget { get; set; }
    internal bool HasProfileSelection => Request.Options?.Profile is not null || UsesPreferredProfile;
    internal string? PreferredProfile => Ticket.OwnedPolicy is null && Request.Tuning is null && AutomaticFit is null &&
        Request.Options?.NumericContextMinimum is null ? Request.Options?.PreferredProfile : null;

    internal bool RequiresExactProfile(ServingProfile? selected) => Request.Options?.Profile is not null ||
        PreferredColdTarget is not null && PreferredColdTarget == selected;
    internal LocalLifecycleGroup.Lease? LocalLease { get; set; }
    internal AutomaticMayaFit? AutomaticFit { get; init; }
    internal MayaFitEvidence? SelectedFit { get; set; }
    public required RouterTicket Ticket { get; init; }
    public required InferenceRequest Request { get; init; }
    internal bool PrivateOnly => Ticket.PrivateOnly;
    internal string? OriginalModel { get; init; }
    internal LogicalModelIntent? LogicalIntent => Ticket.LogicalIntent;
    public required PrioritizedRequest PriorityNode
    {
        get => Volatile.Read(ref _priorityNode);
        init => _priorityNode = value;
    }
    public required RouterThread Thread { get; init; }
    public required long EnqueuedSeq { get; init; }
    internal long EnqueuedAtTimestamp { get; init; }
    internal TimeSpan QueueTime { get; init; } = DefaultOrdinaryQueueTime;
    internal CancellationToken CallerToken { get; init; }
    internal bool QueueExpired(TimeProvider clock) => QueueExpired(clock.GetElapsedTime(EnqueuedAtTimestamp));
    internal bool QueueExpired(TimeSpan elapsed) => QueueTime <= TimeSpan.Zero || elapsed >= QueueTime;
    public required long PromptChars { get; init; }
    /// <summary>Context demand for tier selection, from the client minimum or the prompt estimate (§7.6).</summary>
    public long RequiredContextTokens { get; init; }
    internal long ExplicitContextMinimum => Math.Max(0L, Request.Options?.NumericContextMinimum ?? Request.Options?.RequiredContext ?? 0);

    // Called under the model queue gate. The ticket, original sequence and age stay with this node.
    internal bool RefreshInheritedPriority(ThreadPriority priority)
    {
        if (Request.Options?.Priority is not null || _priorityNode.Priority == priority) return false;
        Volatile.Write(ref _priorityNode, _priorityNode with { Priority = priority });
        return true;
    }
}

internal readonly record struct QueueDispatchCandidate(int Depth, long BaselineOrdinal, QueuedRequest? Request);
internal readonly record struct ModelQueueRound(int Depth, QueuedRequest[] Requests);

/// <summary>Per-model FIFO priority queue. Ordering: thread class, then sub, then seq.
/// Reorders in place when a thread's priority changes while queued.</summary>
public sealed class ModelQueue
{
    private readonly object _lock = new();
    private readonly List<QueuedRequest> _heap = [];
    private QueuedRequest? _earliestEnqueue;
    private readonly int _capacity;
    private readonly Action<QueuedRequest, string> _onReject;

    public ModelQueue(string model, int capacity, Action<QueuedRequest, string> onReject)
    {
        Model = model;
        _capacity = capacity;
        _onReject = onReject;
    }

    // Router dispatch holds this only after the router lock (and admission, when injected).
    // The outer hold keeps exact removal and physical accounting in one critical section.
    internal object Gate => _lock;

    internal long CreationOrdinal { get; init; }
    public string Model { get; }
    public int Depth { get { lock (_lock) return _heap.Count; } }

    public bool TryEnqueue(QueuedRequest item)
    {
        if (TryInsert(item)) return true;
        _onReject(item, "queue_overflow");
        return false;
    }

    internal bool TryInsert(QueuedRequest item)
    {
        lock (_lock)
        {
            if (_heap.Count >= _capacity) return false;
            if (_heap.Count == 0 || _earliestEnqueue is { } current && item.EnqueuedAtTimestamp < current.EnqueuedAtTimestamp)
                _earliestEnqueue = item;
            _heap.Add(item);
            _heap.Sort(HeadFirst);
            return true;
        }
    }

    /// <summary>Pop the head if it passes the admission predicate (thread inflight cap).</summary>
    public QueuedRequest? TryPopHead(Func<RouterThread, bool> admission)
    {
        lock (_lock)
        {
            var index = FirstAdmissibleIndex(admission);
            if (index < 0) return null;
            var item = _heap[index];
            RemoveExactTakeUnderGate(index);
            return item;
        }
    }

    internal QueueDispatchCandidate SnapshotCandidate(long baselineOrdinal, Func<RouterThread, bool> admission)
    {
        lock (_lock)
        {
            var index = FirstAdmissibleIndex(admission);
            return new QueueDispatchCandidate(_heap.Count, baselineOrdinal, index < 0 ? null : _heap[index]);
        }
    }

    internal ModelQueueRound CaptureRound()
    {
        lock (_lock) return new(_heap.Count, [.. _heap.Where(static item => !item.Ticket.PendingEnqueuePublication)]);
    }

    internal int FindExactTakeIndexUnderGate(QueuedRequest request, Predicate<QueuedRequest>? competes)
    {
        if (competes is null) return _heap.IndexOf(request);
        for (var i = 0; i < _heap.Count; i++)
        {
            var current = _heap[i];
            if (ReferenceEquals(current, request)) return i;
            if (competes(current)) break;
        }
        return -1;
    }

    internal bool HasCompetitor(Predicate<QueuedRequest> competes)
    {
        lock (_lock) return _heap.Exists(competes);
    }

    internal (bool HasOverdue, long? NextEnqueue) ReadFairnessWindow(TimeProvider clock, long now, TimeSpan threshold)
    {
        lock (_lock)
        {
            if (_heap.Count == 0) return default;
            if (_earliestEnqueue is { } first && MayReachFairness(first, threshold) &&
                clock.GetElapsedTime(first.EnqueuedAtTimestamp, now) < threshold) return (false, first.EnqueuedAtTimestamp);
            var overdue = false;
            long? next = null;
            QueuedRequest? earliest = null;
            foreach (var request in _heap)
            {
                var enqueued = request.EnqueuedAtTimestamp;
                if (earliest is null || enqueued < earliest.EnqueuedAtTimestamp) earliest = request;
                if (!MayReachFairness(request, threshold)) continue;
                if (clock.GetElapsedTime(enqueued, now) >= threshold) overdue = true;
                else if (next is null || enqueued < next) next = enqueued;
            }
            _earliestEnqueue = earliest;
            return (overdue, next);
        }
    }

    private static bool MayReachFairness(QueuedRequest request, TimeSpan threshold) =>
        !request.Ticket.PendingEnqueuePublication && !request.CallerToken.IsCancellationRequested && request.QueueTime > threshold;

    internal bool HasOverdueCompetitor(TimeProvider clock, long now, TimeSpan threshold, Predicate<QueuedRequest> competes)
    {
        lock (_lock)
        {
            if (_heap.Count == 0 || _earliestEnqueue is { } first &&
                clock.GetElapsedTime(first.EnqueuedAtTimestamp, now) < threshold) return false;
            foreach (var request in _heap)
                if (MayReachFairness(request, threshold) &&
                    clock.GetElapsedTime(request.EnqueuedAtTimestamp, now) >= threshold && competes(request)) return true;
            return false;
        }
    }

    internal bool Contains(QueuedRequest request)
    {
        lock (_lock) return _heap.Contains(request);
    }

    /// <summary>Take only the request the scheduler evaluated, while it is still first admissible.</summary>
    internal bool TryTakeExact(QueueDispatchCandidate candidate, Func<RouterThread, bool> admission)
    {
        lock (_lock)
        {
            var index = FindExactTakeIndexUnderGate(candidate, admission);
            if (index < 0) return false;
            RemoveExactTakeUnderGate(index);
            return true;
        }
    }

    // The router holds Gate across validation, the deadline check and removal.
    internal int FindExactTakeIndexUnderGate(QueueDispatchCandidate candidate, Func<RouterThread, bool> admission)
    {
        var index = FirstAdmissibleIndex(admission);
        return index >= 0 && ReferenceEquals(_heap[index], candidate.Request) ? index : -1;
    }

    internal void RemoveExactTakeUnderGate(int index)
    {
        if (ReferenceEquals(_heap[index], _earliestEnqueue)) _earliestEnqueue = null;
        _heap.RemoveAt(index);
    }

    private int FirstAdmissibleIndex(Func<RouterThread, bool> admission)
    {
        for (var i = 0; i < _heap.Count; i++)
            if (!_heap[i].Ticket.PendingEnqueuePublication && admission(_heap[i].Thread)) return i;
        return -1;
    }

    public bool TryRemove(RouterTicket ticket)
    {
        lock (_lock)
        {
            var idx = _heap.FindIndex(q => ReferenceEquals(q.Ticket, ticket));
            if (idx < 0) return false;
            RemoveExactTakeUnderGate(idx);
            return true;
        }
    }

    public bool TryRemoveById(string ticketId)
    {
        lock (_lock)
        {
            var idx = _heap.FindIndex(q => q.Ticket.Id == ticketId);
            if (idx < 0) return false;
            RemoveExactTakeUnderGate(idx);
            return true;
        }
    }

    /// <summary>Re-sort in place after a thread priority change; stable on enqueue sequence.</summary>
    /// <summary>Takes everything still waiting (used at shutdown, where each queued ticket needs an
    /// explicit terminal transition because it has no execution to cancel).</summary>
    public List<QueuedRequest> DrainAll()
    {
        lock (_lock)
        {
            var all = new List<QueuedRequest>(_heap);
            _heap.Clear();
            _earliestEnqueue = null;
            return all;
        }
    }

    public void Resort()
    {
        lock (_lock) _heap.Sort(HeadFirst);
    }

    internal bool RefreshInheritedPriority(RouterThread thread, ThreadPriority priority)
    {
        lock (_lock)
        {
            var changed = false;
            foreach (var item in _heap)
                if (ReferenceEquals(item.Thread, thread)) changed |= item.RefreshInheritedPriority(priority);
            if (changed) _heap.Sort(HeadFirst);
            return changed;
        }
    }

    /// <summary>Head-of-queue ordering: higher priority first, FIFO (enqueue sequence) within
    /// a priority. Index 0 is always the next request to dispatch.</summary>
    private static int HeadFirst(QueuedRequest a, QueuedRequest b)
    {
        var c = b.PriorityNode.Priority.CompareTo(a.PriorityNode.Priority); // descending priority
        return c != 0 ? c : a.PriorityNode.Sequence.CompareTo(b.PriorityNode.Sequence); // ascending FIFO
    }

    public QueuedRequest? PeekHead()
    {
        lock (_lock)
        {
            return _heap.Count > 0 ? _heap[0] : null;
        }
    }

    /// <summary>Queue depth for a specific thread (used by stats + wait estimation).</summary>
    public int DepthOfThread(string threadId)
    {
        lock (_lock)
        {
            var n = 0;
            foreach (var q in _heap) if (q.Thread.ThreadId == threadId) n++;
            return n;
        }
    }
}
