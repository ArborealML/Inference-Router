using System.Globalization;
using Arboreal.InferenceRouter.Server;

namespace Arboreal.InferenceRouter.Tests;

public sealed class WorkstationApprovalDeliveryTests
{
    [Fact]
    public void DueApprovalsRotateAcrossGroupsAndStopAfterDurableRemoval()
    {
        var clock = new ReadinessDeadlineTests.ManualClock();
        var replay = new WorkstationApprovalReplay(clock, TimeSpan.FromSeconds(1));
        var first = Intent(1);
        var second = Intent(2);
        var third = Intent(3);
        var rows = new (PolicyGroupKey, CommercialSensitivityIntent?)[]
            { (Key(third), third), (Key(first), first), (Key(second), second) };

        Assert.Equal(first, replay.Next(rows));
        Assert.Equal(first, replay.Selected(Key(first)));
        clock.AdvanceTo(1000);
        Assert.Equal(second, replay.Next(rows));
        Assert.Equal(third, replay.Next(rows));
        Assert.Equal(first, replay.Next(rows));
        Assert.Null(replay.Next(rows));

        rows[1] = (Key(first), null);
        clock.AdvanceTo(2000);
        Assert.Equal(second, replay.Next(rows));
        Assert.Null(replay.Selected(Key(first)));
        Assert.Equal(third, replay.Next(rows));
        Assert.Null(replay.Next(rows));

        var later = first with { Operation = "new-lowering", ExpectedRevision = 10 };
        rows[1] = (Key(later), later);
        Assert.Equal(later, replay.Next(rows));
    }

    [Fact(Timeout = 10000)]
    public async Task WorkstationMailboxBoundsDistinctQueuedAndRunningGroupsWithoutLosingTheirOrder()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var ct = timeout.Token;
        var writer = Guid.NewGuid();
        var mailbox = new WorkstationSensitivityMailbox(writer);
        var authorityDomain = Guid.NewGuid();
        var store = Guid.NewGuid();
        var grant = Guid.NewGuid();
        var first = Command(1);
        Assert.False(mailbox.TryDeliver(first));
        mailbox.BindScope(store, first.Owner, grant);
        Assert.False(mailbox.TryDeliver(first with { PolicyStore = Guid.NewGuid() }));
        Assert.False(mailbox.TryDeliver(first with { Grant = Guid.NewGuid() }));
        Assert.False(mailbox.TryDeliver(first with { Owner = "other" }));
        Assert.False(mailbox.TryDeliver(first with { Sensitive = true }));
        Assert.False(mailbox.TryDeliver(first with { Writer = Guid.NewGuid() }));
        for (int group = 1; group <= WorkstationPolicyState.MaxGroups; group++)
            Assert.True(mailbox.TryDeliver(Command(group)));

        Assert.False(mailbox.TryDeliver(first));
        Assert.False(mailbox.TryDeliver(first with { Operation = "queued-different" }));
        Assert.False(mailbox.TryDeliver(Command(WorkstationPolicyState.MaxGroups + 1)));
        await using var records = mailbox.ReadAllAsync(ct).GetAsyncEnumerator(ct);
        Assert.True(await records.MoveNextAsync());
        Assert.Equal(first.Group, records.Current.Group);
        Assert.False(mailbox.TryDeliver(records.Current));
        Assert.False(mailbox.TryDeliver(records.Current with { Operation = "running-different" }));

        Assert.True(await records.MoveNextAsync());
        Assert.Equal(Command(2).Group, records.Current.Group);
        var retried = first with { Operation = "undelivered-until-first-finished" };
        Assert.True(mailbox.TryDeliver(retried));
        for (int group = 3; group <= WorkstationPolicyState.MaxGroups; group++)
        {
            Assert.True(await records.MoveNextAsync());
            Assert.Equal(Command(group).Group, records.Current.Group);
        }
        mailbox.Complete();
        Assert.True(await records.MoveNextAsync());
        Assert.Equal(retried, records.Current);
        Assert.False(await records.MoveNextAsync());

        CommercialSensitivityCommand Command(int group)
        {
            var intent = Intent(group);
            return new(authorityDomain, writer, new('A', 64), store, grant, intent.Owner,
                intent.Group, intent.Operation, intent.ExpectedRevision, intent.Sensitive);
        }
    }

    private static PolicyGroupKey Key(CommercialSensitivityIntent intent) => new(intent.Owner, intent.Group);

    private static CommercialSensitivityIntent Intent(int group) =>
        new(Guid.Empty, Guid.Empty, "owner", group.ToString("x32", CultureInfo.InvariantCulture), "lowering", 3, Sensitive: false);
}
