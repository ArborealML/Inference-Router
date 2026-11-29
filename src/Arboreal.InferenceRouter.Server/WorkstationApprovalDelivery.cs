using System.Runtime.CompilerServices;
using System.Threading.Channels;

namespace Arboreal.InferenceRouter.Server;

// One scheduler per writer lease. Each group keeps its current exact selection
// until the durable approval is acknowledged or becomes ineligible.
internal sealed class WorkstationApprovalReplay(TimeProvider clock, TimeSpan interval)
{
    private readonly Dictionary<PolicyGroupKey, Selection> _groups = [];
    private PolicyGroupKey? _cursor;

    internal CommercialSensitivityIntent? Selected(PolicyGroupKey group) => _groups.GetValueOrDefault(group)?.Intent;

    internal CommercialSensitivityIntent? Next(IEnumerable<(PolicyGroupKey Group, CommercialSensitivityIntent? Intent)> groups)
    {
        var now = clock.GetTimestamp();
        PolicyGroupKey? first = null, following = null;
        foreach (var (group, intent) in groups)
        {
            if (intent is null)
            {
                _groups.Remove(group);
                continue;
            }
            var current = _groups.GetValueOrDefault(group);
            if (current is null || current.Intent != intent)
            {
                if (current is null && _groups.Count == WorkstationPolicyState.MaxGroups) continue;
                current = new(intent);
                _groups[group] = current;
            }

            if (current.SentAt is { } sent && clock.GetElapsedTime(sent, now) < interval) continue;
            if (first is null || Compare(group, first.Value) < 0) first = group;
            if ((_cursor is null || Compare(group, _cursor.Value) > 0) &&
                (following is null || Compare(group, following.Value) < 0)) following = group;
        }
        if ((following ?? first) is not { } next) return null;
        _cursor = next;
        var selection = _groups[next];
        selection.SentAt = now;
        return selection.Intent;
    }

    private static int Compare(PolicyGroupKey left, PolicyGroupKey right)
    {
        int group = string.CompareOrdinal(left.Group, right.Group);
        return group == 0 ? string.CompareOrdinal(left.Owner, right.Owner) : group;
    }

    private sealed class Selection(CommercialSensitivityIntent intent)
    {
        internal readonly CommercialSensitivityIntent Intent = intent;
        internal long? SentAt;
    }
}

internal enum WorkstationSensitivityDelivery { Accepted, Deferred, Invalid }

// Admission is lease-local. One slot represents a group from enqueue through the
// completion of its attempt, including the application acknowledgment exchange.
internal sealed class WorkstationSensitivityMailbox(Guid writer)
{
    private readonly object _gate = new();
    private (Guid Store, string Owner, Guid Grant)? _scope;
    private readonly Dictionary<PolicyGroupKey, CommercialSensitivityCommand> _groups = [];
    private readonly Channel<CommercialSensitivityCommand> _ready = Channel.CreateBounded<CommercialSensitivityCommand>(
        new BoundedChannelOptions(WorkstationPolicyState.MaxGroups) { SingleReader = true, SingleWriter = true });

    internal void BindScope(Guid store, string owner, Guid grant)
    {
        lock (_gate)
        {
            if (_scope is not null) throw new InvalidOperationException("Workstation approvals already have a bound reader.");
            _scope = (store, owner, grant);
        }
    }

    internal WorkstationSensitivityDelivery Deliver(CommercialSensitivityCommand command)
    {
        if (command.Writer != writer || command.Sensitive) return WorkstationSensitivityDelivery.Invalid;
        var group = new PolicyGroupKey(command.Owner, command.Group);
        lock (_gate)
        {
            if (_scope is not { } scope) return WorkstationSensitivityDelivery.Deferred;
            if (command.PolicyStore != scope.Store || command.Owner != scope.Owner || command.Grant != scope.Grant)
                return WorkstationSensitivityDelivery.Invalid;
            if (_groups.Count == WorkstationPolicyState.MaxGroups || !_groups.TryAdd(group, command))
                return WorkstationSensitivityDelivery.Deferred;
            if (_ready.Writer.TryWrite(command)) return WorkstationSensitivityDelivery.Accepted;
            _groups.Remove(group);
            return WorkstationSensitivityDelivery.Deferred;
        }
    }

    internal void Complete() => _ready.Writer.TryComplete();

    internal async IAsyncEnumerable<CommercialSensitivityCommand> ReadAllAsync([EnumeratorCancellation] CancellationToken ct)
    {
        await foreach (var command in _ready.Reader.ReadAllAsync(ct).ConfigureAwait(false))
        {
            try { yield return command; }
            finally
            {
                var group = new PolicyGroupKey(command.Owner, command.Group);
                lock (_gate)
                    if (_groups.GetValueOrDefault(group) == command) _groups.Remove(group);
            }
        }
    }
}
