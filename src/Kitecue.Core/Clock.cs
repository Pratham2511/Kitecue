using System.Diagnostics;

namespace Kitecue.Core;

public interface IClock
{
    DateTimeOffset UtcNow { get; }
    TimeSpan MonotonicNow { get; }
    Task DelayAsync(TimeSpan delay, CancellationToken cancellationToken = default);
}

public sealed class SystemClock : IClock
{
    private static readonly long StartTimestamp = Stopwatch.GetTimestamp();

    public DateTimeOffset UtcNow => DateTimeOffset.UtcNow;

    public TimeSpan MonotonicNow => Stopwatch.GetElapsedTime(StartTimestamp);

    public Task DelayAsync(TimeSpan delay, CancellationToken cancellationToken = default)
        => Task.Delay(delay, cancellationToken);
}

public sealed class FakeClock : IClock
{
    private readonly object _gate = new();
    private DateTimeOffset _utcNow;
    private TimeSpan _monotonicNow;

    public FakeClock(DateTimeOffset? startUtc = null)
    {
        _utcNow = startUtc ?? new DateTimeOffset(2026, 12, 21, 12, 0, 0, TimeSpan.Zero);
        _monotonicNow = TimeSpan.Zero;
    }

    public DateTimeOffset UtcNow
    {
        get { lock (_gate) return _utcNow; }
    }

    public TimeSpan MonotonicNow
    {
        get { lock (_gate) return _monotonicNow; }
    }

    public void Advance(TimeSpan delta)
    {
        if (delta < TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(delta));
        lock (_gate)
        {
            _utcNow += delta;
            _monotonicNow += delta;
        }
    }

    public Task DelayAsync(TimeSpan delay, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Advance(delay);
        return Task.CompletedTask;
    }
}
