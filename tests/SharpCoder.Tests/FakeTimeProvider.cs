using System;
using System.Collections.Generic;
using System.Threading;

namespace SharpCoder.Tests;

/// <summary>
/// Deterministic <see cref="TimeProvider"/> for runtime-context, monotonic duration, and
/// <see cref="CancellationTokenSource(TimeSpan, TimeProvider)"/> timeout tests.
/// </summary>
internal sealed class FakeTimeProvider : TimeProvider
{
    private readonly object _sync = new();
    private readonly List<FakeTimer> _timers = new();
    private DateTimeOffset _utcNow;
    private long _timestampTicks;
    private TimeZoneInfo _localTimeZone;

    public FakeTimeProvider(DateTimeOffset? startUtc = null, TimeZoneInfo? localTimeZone = null)
    {
        _utcNow = startUtc ?? new DateTimeOffset(2026, 4, 17, 12, 0, 0, TimeSpan.Zero);
        _timestampTicks = 1_000_000_000; // non-zero baseline
        _localTimeZone = localTimeZone ?? TimeZoneInfo.Utc;
    }

    public override long TimestampFrequency => TimeSpan.TicksPerSecond;

    public override TimeZoneInfo LocalTimeZone => _localTimeZone;

    public void SetLocalTimeZone(TimeZoneInfo zone)
    {
        lock (_sync)
            _localTimeZone = zone;
    }

    public void SetUtcNow(DateTimeOffset utcNow)
    {
        lock (_sync)
            _utcNow = utcNow;
    }

    public override DateTimeOffset GetUtcNow()
    {
        lock (_sync)
            return _utcNow;
    }

    public override long GetTimestamp()
    {
        lock (_sync)
            return _timestampTicks;
    }

    public void Advance(TimeSpan delta)
    {
        if (delta < TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(delta));

        List<(TimerCallback Callback, object? State)>? due = null;
        lock (_sync)
        {
            _utcNow += delta;
            _timestampTicks += delta.Ticks;

            foreach (var timer in _timers)
            {
                if (!timer.Disposed && timer.DueTimestamp <= _timestampTicks)
                {
                    due ??= new List<(TimerCallback, object?)>();
                    due.Add((timer.Callback, timer.State));
                    if (timer.PeriodTicks > 0)
                        timer.DueTimestamp = _timestampTicks + timer.PeriodTicks;
                    else
                        timer.DueTimestamp = long.MaxValue;
                }
            }
        }

        if (due is not null)
        {
            foreach (var (callback, state) in due)
                callback(state);
        }
    }

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        var timer = new FakeTimer(this, callback, state);
        lock (_sync)
        {
            timer.Update(dueTime, period, _timestampTicks);
            _timers.Add(timer);
        }

        if (dueTime == TimeSpan.Zero)
            callback(state);

        return timer;
    }

    internal void UpdateTimer(FakeTimer timer, TimeSpan dueTime, TimeSpan period)
    {
        bool fireNow;
        lock (_sync)
        {
            if (timer.Disposed)
                return;
            timer.Update(dueTime, period, _timestampTicks);
            fireNow = dueTime == TimeSpan.Zero;
        }

        if (fireNow)
            timer.Callback(timer.State);
    }

    internal void RemoveTimer(FakeTimer timer)
    {
        lock (_sync)
        {
            timer.Disposed = true;
            _timers.Remove(timer);
        }
    }

    internal sealed class FakeTimer : ITimer
    {
        private readonly FakeTimeProvider _owner;
        public TimerCallback Callback { get; }
        public object? State { get; }
        public long DueTimestamp { get; set; } = long.MaxValue;
        public long PeriodTicks { get; set; } = -1;
        public bool Disposed { get; set; }

        public FakeTimer(FakeTimeProvider owner, TimerCallback callback, object? state)
        {
            _owner = owner;
            Callback = callback;
            State = state;
        }

        public void Update(TimeSpan dueTime, TimeSpan period, long nowTicks)
        {
            if (dueTime == Timeout.InfiniteTimeSpan)
            {
                DueTimestamp = long.MaxValue;
            }
            else if (dueTime == TimeSpan.Zero)
            {
                DueTimestamp = period > TimeSpan.Zero ? nowTicks + period.Ticks : long.MaxValue;
            }
            else
            {
                DueTimestamp = nowTicks + dueTime.Ticks;
            }

            PeriodTicks = period == Timeout.InfiniteTimeSpan || period <= TimeSpan.Zero
                ? -1
                : period.Ticks;
        }

        public bool Change(TimeSpan dueTime, TimeSpan period)
        {
            if (Disposed)
                return false;
            _owner.UpdateTimer(this, dueTime, period);
            return true;
        }

        public void Dispose() => _owner.RemoveTimer(this);

        public ValueTask DisposeAsync()
        {
            Dispose();
            return ValueTask.CompletedTask;
        }
    }
}
