namespace Synclet.Sync.Placeholders;

/// <summary>
/// Pinned files whose background download failed (by item id, so a rename does not lose them): each is asked for again
/// after <see cref="FirstDelay"/>, doubling up to <see cref="MaxDelay"/>, until it succeeds or is no longer wanted
/// (unpinned, gone). <see cref="RetryNow"/> asks for all of them at once, e.g. when the server can be reached again.
/// Thread-safe; the callbacks run without a lock held.
/// </summary>
public sealed class DownloadRetries : IDisposable
{
    public static readonly TimeSpan FirstDelay = TimeSpan.FromSeconds(30);
    public static readonly TimeSpan MaxDelay = TimeSpan.FromMinutes(10);

    private sealed class Entry
    {
        public TimeSpan Delay = FirstDelay;
        /// <summary>When it is asked for again; null while the download is under way.</summary>
        public DateTimeOffset? Due;
    }

    private readonly Func<string, bool> _request;
    private readonly TimeProvider _time;
    private readonly object _lock = new();
    private readonly Dictionary<string, Entry> _failed = new(StringComparer.Ordinal);
    private readonly ITimer _timer;
    private bool _disposed;

    /// <param name="request">Queues the download of an item; false when it is no longer wanted (then it is forgotten).</param>
    public DownloadRetries(Func<string, bool> request, TimeProvider? time = null)
    {
        _request = request;
        _time = time ?? TimeProvider.System;
        _timer = _time.CreateTimer(_ => Request(all: false), null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
    }

    /// <summary>The download of <paramref name="itemId"/> failed. True the first time (until it succeeds): tell the user.</summary>
    public bool Failed(string itemId)
    {
        lock (_lock)
        {
            if (_disposed) return false;
            var first = !_failed.TryGetValue(itemId, out var entry);
            if (first) _failed[itemId] = entry = new Entry();
            else if (entry!.Due is null) entry.Delay = entry.Delay * 2 < MaxDelay ? entry.Delay * 2 : MaxDelay;
            entry!.Due = _time.GetUtcNow() + entry.Delay;
            Arm();
            return first;
        }
    }

    /// <summary>The content of <paramref name="itemId"/> is here. True when a failure was reported before.</summary>
    public bool Succeeded(string itemId)
    {
        lock (_lock) return _failed.Remove(itemId);
    }

    public void RetryNow() => Request(all: true);

    private void Request(bool all)
    {
        List<string> due;
        lock (_lock)
        {
            if (_disposed) return;
            var now = _time.GetUtcNow();
            due = [.. _failed.Where(f => all || f.Value.Due <= now).Select(f => f.Key)];
            foreach (var id in due) _failed[id].Due = null;
            Arm();
        }
        foreach (var id in due)
            if (!_request(id)) Succeeded(id);
    }

    private void Arm()
    {
        if (_failed.Values.Min(f => f.Due) is not { } next) return;
        var wait = next - _time.GetUtcNow();
        _timer.Change(wait > TimeSpan.Zero ? wait : TimeSpan.Zero, Timeout.InfiniteTimeSpan);
    }

    public void Dispose()
    {
        lock (_lock)
        {
            _disposed = true;
            _failed.Clear();
        }
        _timer.Dispose();
    }
}
