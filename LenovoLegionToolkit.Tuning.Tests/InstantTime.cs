using System;
using System.Threading;
using System.Threading.Tasks;

namespace LenovoLegionToolkit.Tuning.Tests;

/// <summary>Every wait ends at once and moves the clocks by the time waited, so that a run needs no real time.</summary>
public sealed class InstantTime : TimeProvider
{
    private TimeSpan _timestamp;
    private DateTimeOffset _clock = new(2026, 1, 2, 3, 4, 5, TimeSpan.Zero);

    public override long TimestampFrequency => TimeSpan.TicksPerSecond;
    public override TimeZoneInfo LocalTimeZone => TimeZoneInfo.Utc;
    public override long GetTimestamp() => _timestamp.Ticks;
    public override DateTimeOffset GetUtcNow() => _clock;

    public void Sleep(TimeSpan duration, bool timestampRuns)
    {
        _clock += duration;
        if (timestampRuns)
            _timestamp += duration;
    }

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        Sleep(dueTime, timestampRuns: true);
        callback(state);
        return new FinishedTimer();
    }

    private sealed class FinishedTimer : ITimer
    {
        public bool Change(TimeSpan dueTime, TimeSpan period) => false;
        public void Dispose() { }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
