namespace Dbos.Transact.Tests.Fixtures;

// Every wait test of the recorded wait rests on this clock, so its own rules are pinned here: a timer fires at its due
// time and not before, in due order, never after Dispose, at the due time a Change gave it; and Task.Delay over it (the
// overload the system database's poll uses) ends only when the clock reaches it.
public sealed class ManualClockTests
{
    private static readonly TimeSpan OneSecond = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan OneMillisecond = TimeSpan.FromMilliseconds(1);

    [Fact]
    public void ATimerFiresAtItsDueTimeAndNotBefore()
    {
        var clock = new ManualClock();
        var fired = new List<DateTimeOffset>();
        using var timer = clock.CreateTimer(_ => fired.Add(clock.GetUtcNow()), null, OneSecond, Timeout.InfiniteTimeSpan);

        clock.Advance(OneSecond - OneMillisecond);
        Assert.Empty(fired);
        Assert.Equal(1, clock.ArmedTimers);

        clock.Advance(OneMillisecond);
        Assert.Equal([ManualClock.DefaultStart + OneSecond], fired);
        Assert.Equal(0, clock.ArmedTimers);

        clock.Advance(TimeSpan.FromHours(1));
        Assert.Single(fired);
    }

    [Fact]
    public void TimersFireInDueOrderAndTiesInTheOrderTheyWereArmed()
    {
        var clock = new ManualClock();
        var fired = new List<(string Name, DateTimeOffset At)>();
        TimerCallback record = name => fired.Add(((string)name!, clock.GetUtcNow()));
        using var late = clock.CreateTimer(record, "late", TimeSpan.FromSeconds(2), Timeout.InfiniteTimeSpan);
        using var early = clock.CreateTimer(record, "early", OneSecond, Timeout.InfiniteTimeSpan);
        using var tieFirst = clock.CreateTimer(record, "tie-first", TimeSpan.FromSeconds(3), Timeout.InfiniteTimeSpan);
        using var tieSecond = clock.CreateTimer(record, "tie-second", TimeSpan.FromSeconds(3), Timeout.InfiniteTimeSpan);

        clock.Advance(TimeSpan.FromSeconds(5));

        var start = ManualClock.DefaultStart;
        Assert.Equal(
            [
                ("early", start + OneSecond),
                ("late", start + TimeSpan.FromSeconds(2)),
                ("tie-first", start + TimeSpan.FromSeconds(3)),
                ("tie-second", start + TimeSpan.FromSeconds(3)),
            ],
            fired);
        Assert.Equal(start + TimeSpan.FromSeconds(5), clock.GetUtcNow());
    }

    [Fact]
    public void ADisposedTimerNeverFiresAndCannotBeChanged()
    {
        var clock = new ManualClock();
        var fired = 0;
        var timer = clock.CreateTimer(_ => fired++, null, OneSecond, Timeout.InfiniteTimeSpan);

        timer.Dispose();

        Assert.Equal(0, clock.ArmedTimers);
        Assert.False(timer.Change(OneSecond, Timeout.InfiniteTimeSpan));
        clock.Advance(TimeSpan.FromSeconds(10));
        Assert.Equal(0, fired);
    }

    [Fact]
    public void ChangeGivesANewDueTimeFromNowAndInfiniteDisarms()
    {
        var clock = new ManualClock();
        var fired = new List<DateTimeOffset>();
        using var timer = clock.CreateTimer(_ => fired.Add(clock.GetUtcNow()), null, OneSecond, Timeout.InfiniteTimeSpan);

        clock.Advance(TimeSpan.FromMilliseconds(500));
        Assert.True(timer.Change(TimeSpan.FromSeconds(3), Timeout.InfiniteTimeSpan));
        clock.Advance(TimeSpan.FromSeconds(3) - OneMillisecond);
        Assert.Empty(fired);
        clock.Advance(OneMillisecond);
        Assert.Equal([ManualClock.DefaultStart + TimeSpan.FromMilliseconds(3500)], fired);

        Assert.True(timer.Change(OneSecond, Timeout.InfiniteTimeSpan));
        Assert.True(timer.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan));
        Assert.Equal(0, clock.ArmedTimers);
        clock.Advance(TimeSpan.FromSeconds(10));
        Assert.Single(fired);
    }

    [Fact]
    public void APeriodicTimerFiresOnceForEachPeriodAMoveCovers()
    {
        var clock = new ManualClock();
        var fired = new List<DateTimeOffset>();
        using var timer = clock.CreateTimer(_ => fired.Add(clock.GetUtcNow()), null, OneSecond, OneSecond);

        clock.Advance(TimeSpan.FromMilliseconds(3500));

        var start = ManualClock.DefaultStart;
        Assert.Equal([start + OneSecond, start + TimeSpan.FromSeconds(2), start + TimeSpan.FromSeconds(3)], fired);
        Assert.Equal(1, clock.ArmedTimers);
    }

    [Fact]
    public void ATimerDueNowFiresAtTheNextMoveNotWhenItIsCreated()
    {
        var clock = new ManualClock();
        var fired = 0;
        using var timer = clock.CreateTimer(_ => fired++, null, TimeSpan.Zero, Timeout.InfiniteTimeSpan);

        Assert.Equal(0, fired);
        clock.Advance(TimeSpan.Zero);
        Assert.Equal(1, fired);
    }

    [Fact]
    public void ASpanATimerCannotTakeIsRefused()
    {
        var clock = new ManualClock();

        Assert.Throws<ArgumentOutOfRangeException>(() =>
            clock.CreateTimer(_ => { }, null, TimeSpan.FromMilliseconds(-2), Timeout.InfiniteTimeSpan));
        using var timer = clock.CreateTimer(_ => { }, null, OneSecond, Timeout.InfiniteTimeSpan);
        Assert.Throws<ArgumentOutOfRangeException>(() => timer.Change(OneSecond, TimeSpan.FromMilliseconds(-2)));
        Assert.Throws<ArgumentOutOfRangeException>(() => clock.Advance(TimeSpan.FromTicks(-1)));
    }

    [Fact]
    public async Task ADelayOverTheClockEndsOnlyWhenTheClockReachesIt()
    {
        var clock = new ManualClock();

        var delay = Task.Delay(OneSecond, clock, CancellationToken.None);

        await clock.WhenArmedAsync(1);
        Assert.Equal(1, clock.ArmedTimers);
        clock.Advance(OneSecond - OneMillisecond);
        Assert.False(delay.IsCompleted);
        clock.Advance(OneMillisecond);
        await delay.WaitAsync(TimeSpan.FromSeconds(30));
        Assert.Equal(0, clock.ArmedTimers);
    }

    [Fact]
    public async Task ACancelledDelayDisposesItsTimer()
    {
        var clock = new ManualClock();
        using var cancel = new CancellationTokenSource();

        var delay = Task.Delay(OneSecond, clock, cancel.Token);
        await clock.WhenArmedAsync(1);
        await cancel.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => delay.WaitAsync(TimeSpan.FromSeconds(30)));
        Assert.Equal(0, clock.ArmedTimers);
    }

    [Fact]
    public async Task WhenArmedCompletesOnceTheCountIsReached()
    {
        var clock = new ManualClock();

        var two = clock.WhenArmedAsync(2);
        using var first = clock.CreateTimer(_ => { }, null, OneSecond, Timeout.InfiniteTimeSpan);
        Assert.False(two.IsCompleted);
        using var second = clock.CreateTimer(_ => { }, null, OneSecond, Timeout.InfiniteTimeSpan);

        await two.WaitAsync(TimeSpan.FromSeconds(30));
        // The signal comes after the arming: both timers are armed, and a move now fires both.
        Assert.Equal(2, clock.ArmedTimers);
        Assert.True(clock.WhenArmedAsync(2).IsCompleted);
    }
}
