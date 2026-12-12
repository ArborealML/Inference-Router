using System.Threading.Channels;

namespace Arboreal.InferenceRouter.Tests;

public sealed class CommercialCapacityWakeTests
{
    [Theory(Timeout = 20_000)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CommercialDeadlineWakeRearmsAnIntermediateStep(bool crossesExpiry)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var ct = timeout.Token;
        var day = TimeSpan.FromDays(1);
        var due = TimeSpan.FromDays(2).Ticks;
        var clock = new ReadinessDeadlineTests.ManualClock();
        var wakes = Channel.CreateUnbounded<bool>();
        object? capacityGate = null;
        using var capacity = new CommercialCapacity([], CommercialRecovery.EmptyFixture(), clock,
            () => wakes.Writer.TryWrite(Monitor.IsEntered(capacityGate!)));
        capacityGate = capacity.Gate;
        capacity.WakeAfter(TimeSpan.FromDays(2));
        Assert.Equal(day.Ticks, clock.NextDue);
        var oldCallback = clock.CaptureCallback();
        using var registration = new ConfigReloadRaceTests.Cut();
        clock.BeforeTimerRegistration = _ => registration.Hold();
        var step = Task.Run(() => clock.AdvanceToTicks(day.Ticks), ct);
        try
        {
            await registration.Entered.Task.WaitAsync(ct);
            clock.AdvanceToTicks(crossesExpiry ? due : day.Ticks + day.Ticks / 2, fireTimers: false);
            Assert.False(wakes.Reader.TryPeek(out _));
        }
        finally
        {
            clock.BeforeTimerRegistration = null;
            registration.Release();
        }
        await step.WaitAsync(ct);
        if (!crossesExpiry)
        {
            Assert.Equal(due, clock.NextDue);
            oldCallback();
            Assert.Equal(due, clock.NextDue);
            clock.AdvanceToTicks(due - 1);
            Assert.False(wakes.Reader.TryPeek(out _));
            clock.AdvanceToTicks(due);
        }
        Assert.False(await wakes.Reader.ReadAsync(ct));
        oldCallback();
        Assert.False(wakes.Reader.TryRead(out _));
        Assert.Equal(0, clock.ActiveTimers);
        Assert.Null(capacity.Status().NextRecheckMilliseconds);
    }

    [Fact(Timeout = 20_000)]
    public async Task CommercialDeadlineWakeIgnoresAnOldCallbackRacingEarlierRegistration()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var ct = timeout.Token;
        var clock = new ReadinessDeadlineTests.ManualClock();
        var wakes = 0;
        using var capacity = new CommercialCapacity([], CommercialRecovery.EmptyFixture(), clock,
            () => Interlocked.Increment(ref wakes));
        capacity.WakeAfter(TimeSpan.FromSeconds(5));
        var oldCallback = clock.CaptureCallback();
        var registrations = 0;
        using var registration = new ConfigReloadRaceTests.Cut();
        clock.BeforeTimerRegistration = _ =>
        {
            if (Interlocked.Increment(ref registrations) == 1) registration.Hold();
        };
        var replacing = Task.Run(() => capacity.WakeAfter(TimeSpan.FromSeconds(1)), ct);
        var callbackStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task callback;
        try
        {
            await registration.Entered.Task.WaitAsync(ct);
            callback = Task.Run(() =>
            {
                callbackStarted.TrySetResult();
                oldCallback();
            }, ct);
            await callbackStarted.Task.WaitAsync(ct);
        }
        finally { registration.Release(); }
        await Task.WhenAll(replacing, callback).WaitAsync(ct);
        Assert.Equal(1, registrations);
        Assert.Equal(TimeSpan.FromSeconds(1).Ticks, clock.NextDue);
        clock.AdvanceTo(1_000, fireTimers: false);
        oldCallback();
        Assert.Equal(0, wakes);
        Assert.Equal(1, clock.ActiveTimers);
        clock.AdvanceTo(1_000);
        Assert.Equal(1, wakes);
        Assert.Equal(0, clock.ActiveTimers);
    }

    [Fact]
    public void CommercialDeadlineWakeBoundsRepeatedLateRegistration()
    {
        var clock = new ReadinessDeadlineTests.ManualClock();
        var wakes = 0;
        using var capacity = new CommercialCapacity([], CommercialRecovery.EmptyFixture(), clock, () => wakes++);
        var registrations = 0;
        clock.BeforeTimerRegistration = _ =>
        {
            registrations++;
            if (registrations <= 2) clock.AdvanceTo(registrations * 1_000, fireTimers: false);
        };
        capacity.WakeAfter(TimeSpan.FromSeconds(5));
        Assert.Equal(3, registrations);
        Assert.Equal(TimeSpan.FromMilliseconds(2_001).Ticks, clock.NextDue);
        Assert.Equal(1, clock.ActiveTimers);
        clock.AdvanceTo(2_001);
        Assert.Equal(4, registrations);
        Assert.Equal(TimeSpan.FromSeconds(5).Ticks, clock.NextDue);
        clock.AdvanceTo(4_999);
        Assert.Equal(0, wakes);
        clock.AdvanceTo(5_000);
        Assert.Equal(1, wakes);
        Assert.Equal(0, clock.ActiveTimers);
    }

    [Theory(Timeout = 20_000)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CommercialDeadlineWakeDisposalRetiresCapturedExpiry(bool expiresBeforeDisposal)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var ct = timeout.Token;
        var clock = new ReadinessDeadlineTests.ManualClock();
        var wakes = 0;
        using var capacity = new CommercialCapacity([], CommercialRecovery.EmptyFixture(), clock,
            () => Interlocked.Increment(ref wakes));
        capacity.WakeAfter(TimeSpan.FromSeconds(1));
        var expiry = clock.CaptureCallback();
        clock.AdvanceTo(1_000, fireTimers: expiresBeforeDisposal);
        Task callback;
        lock (capacity.Gate)
        {
            callback = Task.Run(expiry, ct);
            capacity.Dispose();
        }
        await callback.WaitAsync(ct);
        Assert.Equal(expiresBeforeDisposal ? 1 : 0, wakes);
        Assert.Equal(0, clock.ActiveTimers);
    }
}
