namespace FastTranslation.Server.Tests;

/// <summary>只推进一条预连接的单次取消计时器，其他收发和超时仍使用真实时间。</summary>
internal sealed class PreparationClock : TimeProvider
{
    private long _ticks;
    private Deadline? _timer;

    public override long TimestampFrequency => TimeSpan.TicksPerSecond;

    public override long GetTimestamp() => Interlocked.Read(ref _ticks);

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        var result = new Deadline(this, callback, state);
        result.Change(dueTime, period);
        if (Interlocked.CompareExchange(ref _timer, result, null) is not null)
            throw new InvalidOperationException("测试预期只有一条预连接");
        return result;
    }

    internal void Advance(TimeSpan delta)
    {
        var now = Interlocked.Add(ref _ticks, delta.Ticks);
        Volatile.Read(ref _timer)?.FireIfDue(now);
    }

    private sealed class Deadline(PreparationClock clock, TimerCallback callback, object? state) : ITimer
    {
        private long _due;

        public bool Change(TimeSpan dueTime, TimeSpan period)
        {
            if (period != Timeout.InfiniteTimeSpan) throw new NotSupportedException();
            Interlocked.Exchange(ref _due, dueTime == Timeout.InfiniteTimeSpan
                ? long.MaxValue : clock.GetTimestamp() + dueTime.Ticks);
            return true;
        }

        internal void FireIfDue(long now)
        {
            var due = Interlocked.Read(ref _due);
            if (now >= due && Interlocked.CompareExchange(ref _due, long.MaxValue, due) == due)
                callback(state);
        }

        public void Dispose() => Interlocked.Exchange(ref _due, long.MaxValue);

        public ValueTask DisposeAsync()
        {
            Dispose();
            return ValueTask.CompletedTask;
        }
    }
}
