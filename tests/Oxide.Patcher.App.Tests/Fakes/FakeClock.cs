namespace Oxide.Patcher.App.Fakes;

/// <summary>
/// A <see cref="TimeProvider"/> whose time is set by the test and whose local time zone is UTC.
/// </summary>
internal sealed class FakeClock(DateTimeOffset now) : TimeProvider
{
    private DateTimeOffset _now = now;

    public override TimeZoneInfo LocalTimeZone => TimeZoneInfo.Utc;

    private readonly List<Timer> _timers = [];

    public void Advance(TimeSpan by) => _now += by;

    /// <summary>
    /// Fires every one-shot timer that is waiting (a <see cref="Task.Delay(TimeSpan, TimeProvider)"/> on this clock ends), whatever its due time.
    /// </summary>
    public void FireTimers()
    {
        var waiting = _timers.ToArray();
        _timers.Clear();
        foreach (var timer in waiting)
        {
            timer.Fire();
        }
    }

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        var timer = new Timer(this, callback, state);
        _timers.Add(timer);

        return timer;
    }

    public override DateTimeOffset GetUtcNow() => _now;

    private sealed class Timer(FakeClock clock, TimerCallback callback, object? state) : ITimer
    {
        public void Fire() => callback(state);

        public bool Change(TimeSpan dueTime, TimeSpan period) => true;

        public void Dispose() => clock._timers.Remove(this);

        public ValueTask DisposeAsync()
        {
            Dispose();

            return ValueTask.CompletedTask;
        }
    }
}
