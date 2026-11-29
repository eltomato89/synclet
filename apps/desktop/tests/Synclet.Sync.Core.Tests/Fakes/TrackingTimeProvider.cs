using Microsoft.Extensions.Time.Testing;

namespace Synclet.Sync.Core.Tests.Fakes;

/// <summary>
/// A <see cref="FakeTimeProvider"/> that records its timers, so a test can wait until the code under test has
/// armed a timer before advancing the clock (a timer created after <c>Advance</c> never fires).
/// </summary>
public sealed class TrackingTimeProvider(DateTimeOffset start) : TimeProvider
{
    private readonly FakeTimeProvider _fake = new(start);
    private readonly List<Tracked> _timers = [];
    private readonly object _gate = new();
    private TaskCompletionSource _created = NewSignal();
    private int _serial;
    private int _lastWaited;

    private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    public void Advance(TimeSpan by) => _fake.Advance(by);

    public override DateTimeOffset GetUtcNow() => _fake.GetUtcNow();
    public override long GetTimestamp() => _fake.GetTimestamp();
    public override long TimestampFrequency => _fake.TimestampFrequency;
    public override TimeZoneInfo LocalTimeZone => _fake.LocalTimeZone;

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        Tracked tracked;
        lock (_gate) tracked = new Tracked(++_serial, dueTime);
        tracked.Inner = _fake.CreateTimer(s =>
        {
            tracked.Fired = true;
            callback(s);
        }, state, dueTime, period);
        // Visible to waiters only once the inner timer exists, so Advance after a wait always reaches it.
        TaskCompletionSource signal;
        lock (_gate)
        {
            _timers.Add(tracked);
            signal = _created;
            _created = NewSignal();
        }
        signal.TrySetResult();
        return tracked;
    }

    /// <summary>
    /// Completes when a live (not disposed, not fired) timer with this due time exists that was created after the
    /// timer the previous call returned. Call it before <see cref="Advance"/>.
    /// </summary>
    public async Task WaitForTimerAsync(TimeSpan dueTime, CancellationToken ct = default)
    {
        using var guard = CancellationTokenSource.CreateLinkedTokenSource(ct);
        guard.CancelAfter(TimeSpan.FromSeconds(10));
        while (true)
        {
            Task signal;
            lock (_gate)
            {
                var hit = _timers.FirstOrDefault(t => t.Serial > _lastWaited && t.Due == dueTime && t is { Fired: false, Disposed: false });
                if (hit != null)
                {
                    _lastWaited = hit.Serial;
                    return;
                }
                signal = _created.Task;
            }
            try
            {
                await signal.WaitAsync(guard.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                throw new TimeoutException($"No timer with due time {dueTime} was armed.");
            }
        }
    }

    private sealed class Tracked(int serial, TimeSpan due) : ITimer
    {
        public int Serial { get; } = serial;
        public TimeSpan Due { get; } = due;
        public volatile bool Fired;
        public volatile bool Disposed;
        public ITimer? Inner;

        public bool Change(TimeSpan dueTime, TimeSpan period) => Inner!.Change(dueTime, period);

        public void Dispose()
        {
            Disposed = true;
            Inner?.Dispose();
        }

        public ValueTask DisposeAsync()
        {
            Disposed = true;
            return Inner?.DisposeAsync() ?? ValueTask.CompletedTask;
        }
    }
}
