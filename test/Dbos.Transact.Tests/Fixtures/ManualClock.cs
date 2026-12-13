namespace Dbos.Transact.Tests.Fixtures;

/// <summary>
/// A <see cref="TimeProvider" /> whose time moves only when a test calls <see cref="Advance" />, for tests of code that
/// waits on a clock (the system database's poll, through <c>Task.Delay(TimeSpan, TimeProvider, CancellationToken)</c>).
/// </summary>
/// <remarks>
/// <para>
/// Its timers fire inside <see cref="Advance" />, on the caller's thread, outside the clock's lock: in due-time order,
/// timers due at the same time in the order they were armed, and with the clock set to each timer's due time while its
/// callback runs. A timer whose due time is now (a due time of zero) fires at the next <see cref="Advance" />, even of
/// zero, never inside <see cref="CreateTimer" />. A periodic timer fires once for each period the move covers.
/// </para>
/// <para>
/// <see cref="WhenArmedAsync" /> completes once a given number of timers is armed, so a test can wait until the code
/// under test is waiting before it moves the time. Its continuations run on the thread pool, never inline in the call
/// that armed the timer.
/// </para>
/// </remarks>
public sealed class ManualClock : TimeProvider
{
    /// <summary>Where a clock starts unless told: 2026-01-01T00:00:00Z.</summary>
    public static readonly DateTimeOffset DefaultStart = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    private readonly object _gate = new();
    private readonly List<ManualTimer> _timers = [];
    private readonly List<(int Count, TaskCompletionSource Signal)> _armedWaiters = [];
    private DateTimeOffset _now;
    private long _armings;

    public ManualClock() : this(DefaultStart)
    {
    }

    public ManualClock(DateTimeOffset start) => _now = start;

    public override DateTimeOffset GetUtcNow()
    {
        lock (_gate)
            return _now;
    }

    // Elapsed time (GetElapsedTime, Stopwatch-style) follows the same clock.
    public override long GetTimestamp() => GetUtcNow().UtcTicks;

    public override long TimestampFrequency => TimeSpan.TicksPerSecond;

    public override TimeZoneInfo LocalTimeZone => TimeZoneInfo.Utc;

    /// <summary>The number of timers armed now: created or changed to a due time, not yet fired (one-shot), changed to
    /// <see cref="Timeout.InfiniteTimeSpan" /> or disposed.</summary>
    public int ArmedTimers
    {
        get
        {
            lock (_gate)
                return _timers.Count(t => t.Due is not null);
        }
    }

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        ArgumentNullException.ThrowIfNull(callback);
        var timer = new ManualTimer(this, callback, state);
        lock (_gate)
            _timers.Add(timer);
        timer.Change(dueTime, period);
        return timer;
    }

    /// <summary>Completes once at least <paramref name="count" /> timers are armed (at once if they are now).</summary>
    public Task WhenArmedAsync(int count = 1)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(count);
        lock (_gate)
        {
            if (_timers.Count(t => t.Due is not null) >= count)
                return Task.CompletedTask;
            var signal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _armedWaiters.Add((count, signal));
            return signal.Task;
        }
    }

    /// <summary>Moves the time forward by <paramref name="by" /> (zero or more), firing every timer it reaches.</summary>
    public void Advance(TimeSpan by)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(by, TimeSpan.Zero);
        DateTimeOffset target;
        lock (_gate)
            target = _now + by;

        while (true)
        {
            TimerCallback callback;
            object? state;
            lock (_gate)
            {
                var next = _timers
                    .Where(t => t.Due is { } due && due <= target)
                    .OrderBy(t => t.Due)
                    .ThenBy(t => t.Arming)
                    .FirstOrDefault();
                if (next is null)
                {
                    _now = target;
                    break;
                }

                _now = next.Due!.Value;
                next.Due = next.Period > TimeSpan.Zero ? next.Due + next.Period : null;
                callback = next.Callback;
                state = next.State;
            }

            callback(state);
        }
    }

    // Arms (or disarms, with Timeout.InfiniteTimeSpan) a timer; returns false for a disposed one. Called by ManualTimer.
    private bool Arm(ManualTimer timer, TimeSpan dueTime, TimeSpan period)
    {
        CheckSpan(dueTime, nameof(dueTime));
        CheckSpan(period, nameof(period));
        List<TaskCompletionSource> reached = [];
        lock (_gate)
        {
            if (timer.Disposed)
                return false;
            timer.Due = dueTime == Timeout.InfiniteTimeSpan ? null : _now + dueTime;
            timer.Period = period == Timeout.InfiniteTimeSpan ? TimeSpan.Zero : period;
            timer.Arming = ++_armings;

            var armed = _timers.Count(t => t.Due is not null);
            for (var i = _armedWaiters.Count - 1; i >= 0; i--)
            {
                if (armed >= _armedWaiters[i].Count)
                {
                    reached.Add(_armedWaiters[i].Signal);
                    _armedWaiters.RemoveAt(i);
                }
            }
        }

        foreach (var signal in reached)
            signal.TrySetResult();
        return true;
    }

    private void Disarm(ManualTimer timer)
    {
        lock (_gate)
        {
            timer.Disposed = true;
            timer.Due = null;
            _timers.Remove(timer);
        }
    }

    // As System.Threading.Timer: Timeout.InfiniteTimeSpan or a span of zero or more whole-millisecond range.
    private static void CheckSpan(TimeSpan span, string name)
    {
        if (span != Timeout.InfiniteTimeSpan && (span < TimeSpan.Zero || span.TotalMilliseconds > uint.MaxValue - 1))
            throw new ArgumentOutOfRangeException(name, span, "a timer span is Timeout.InfiniteTimeSpan or 0 to 4294967294 ms");
    }

    private sealed class ManualTimer(ManualClock clock, TimerCallback callback, object? state) : ITimer
    {
        public TimerCallback Callback { get; } = callback;
        public object? State { get; } = state;

        // Guarded by the clock's lock.
        public DateTimeOffset? Due { get; set; }
        public TimeSpan Period { get; set; }
        public long Arming { get; set; }
        public bool Disposed { get; set; }

        public bool Change(TimeSpan dueTime, TimeSpan period) => clock.Arm(this, dueTime, period);

        public void Dispose() => clock.Disarm(this);

        public ValueTask DisposeAsync()
        {
            Dispose();
            return ValueTask.CompletedTask;
        }
    }
}
